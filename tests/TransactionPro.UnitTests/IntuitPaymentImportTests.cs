using System.Text.Json;
using Intuit.Ipp.Data;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitPaymentImportTests
{
    [Theory]
    [InlineData(40, 60)]
    [InlineData(100, 0)]
    public void VendorCreditUsesPositiveLinkedLinesAndNetCheckAmount(int creditAmount, int checkAmount)
    {
        var payment = new PreparedPayment("CHK-21", "21", "31", "41", new DateOnly(2026, 12, 14), 100m,
            "", new("31", "0", 100m, "51"), [2], [], Credit: new("61", creditAmount));
        var result = Assert.IsType<BillPayment>(IntuitQboGateway.BuildRecordedPayment(PaymentImportEntity.BillPayment, payment));
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(result));
        var data = json.RootElement;
        Assert.Equal(checkAmount, data.GetProperty("TotalAmt").GetDecimal());
        Assert.Equal("NotSet", data.GetProperty("CheckPayment").GetProperty("PrintStatus").GetString());
        Assert.Equal(new[] { 100m, (decimal)creditAmount }, data.GetProperty("Line").EnumerateArray()
            .Select(line => line.GetProperty("Amount").GetDecimal()));
        Assert.Equal("VendorCredit", data.GetProperty("Line")[1].GetProperty("LinkedTxn")[0].GetProperty("TxnType").GetString());
        Assert.Equal("61", data.GetProperty("Line")[1].GetProperty("LinkedTxn")[0].GetProperty("TxnId").GetString());
        Assert.True(IntuitQboGateway.MatchesBillPayment(result, payment));
        Assert.True(IntuitQboGateway.MatchesPaymentAllocations(result.Line, PaymentImportEntity.BillPayment, payment));
        result.APAccountRef = new ReferenceType { Value = "99" };
        Assert.False(IntuitQboGateway.MatchesBillPayment(result, payment));
        result.APAccountRef = null;
        Assert.True(IntuitQboGateway.MatchesBillPayment(result, payment));
        if (checkAmount == 0)
        {
            result.DocNumber = null;
            result.AnyIntuitObject = new BillPaymentCheck();
            Assert.True(IntuitQboGateway.MatchesBillPayment(result, payment));
            result.AnyIntuitObject = null;
            Assert.True(IntuitQboGateway.MatchesBillPayment(result, payment));
            result.AnyIntuitObject = new BillPaymentCreditCard { CCAccountRef = new ReferenceType { Value = "99" } };
            Assert.False(IntuitQboGateway.MatchesBillPayment(result, payment));
        }
        result.Line[1].LinkedTxn[0].TxnId = "62";
        Assert.False(IntuitQboGateway.MatchesPaymentAllocations(result.Line, PaymentImportEntity.BillPayment, payment));
    }

    [Fact]
    public void GroupedPaymentSerializesAndConfirmsEachInvoiceApplication()
    {
        var date = new DateOnly(2026, 12, 14);
        var payment = new PreparedPayment("REC-12", "", "31", "41", date, 45.50m, "", null, [2, 3], [],
            [new("21", 25.50m, new("31", "0", 100m, null), 2),
             new("22", 20m, new("31", "2", 40m, null), 3)]);
        var request = Assert.IsType<Payment>(IntuitQboGateway.BuildRecordedPayment(PaymentImportEntity.Payment, payment));
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(request));
        Assert.Equal(45.50m, json.RootElement.GetProperty("TotalAmt").GetDecimal());
        Assert.False(json.RootElement.GetProperty("ProcessPayment").GetBoolean());
        var lines = json.RootElement.GetProperty("Line").EnumerateArray().ToArray();
        Assert.Equal(new[] { 25.50m, 20m }, lines.Select(line => line.GetProperty("Amount").GetDecimal()));
        Assert.Equal(new[] { "21", "22" }, lines.Select(line => line.GetProperty("LinkedTxn")[0].GetProperty("TxnId").GetString()));
        Assert.All(lines, line => Assert.Equal("Invoice", line.GetProperty("LinkedTxn")[0].GetProperty("TxnType").GetString()));

        Array.Reverse(request.Line);
        Assert.True(IntuitQboGateway.MatchesPaymentAllocations(request.Line, PaymentImportEntity.Payment, payment));
        request.Line[0].Amount = 25.50m;
        request.Line[1].Amount = 20m;
        Assert.False(IntuitQboGateway.MatchesPaymentAllocations(request.Line, PaymentImportEntity.Payment, payment));
    }

    [Theory]
    [InlineData(PaymentImportEntity.Payment, "Invoice")]
    [InlineData(PaymentImportEntity.BillPayment, "Bill")]
    public void SerializesRecordedPaymentWithExactlyOneApplication(PaymentImportEntity entity, string target)
    {
        var payment = new PreparedPayment("REC-12", "21", "31", "41", new DateOnly(2026, 12, 14), 25.50m,
            "Recorded previously", new("31", "0", 100m, "51"), [2], []);
        // Old preview payloads omitted allocations for both transaction types.
        var snapshot = JsonSerializer.Serialize(payment);
        Assert.DoesNotContain("Allocations", snapshot);
        var request = IntuitQboGateway.BuildRecordedPayment(entity, JsonSerializer.Deserialize<PreparedPayment>(snapshot)!);
        Assert.Equal(entity.ToString(), request.GetType().Name);
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(request));
        var data = json.RootElement;
        Assert.Equal("2026-12-14", data.GetProperty("TxnDate").GetString());
        Assert.Equal(25.50m, data.GetProperty("TotalAmt").GetDecimal());
        var line = Assert.Single(data.GetProperty("Line").EnumerateArray());
        Assert.Equal(25.50m, line.GetProperty("Amount").GetDecimal());
        var link = Assert.Single(line.GetProperty("LinkedTxn").EnumerateArray());
        Assert.Equal("21", link.GetProperty("TxnId").GetString());
        Assert.Equal(target, link.GetProperty("TxnType").GetString());
        Assert.False(data.TryGetProperty("CreditCardPayment", out _));
        if (request is Payment)
        {
            Assert.False(data.GetProperty("ProcessPayment").GetBoolean());
            Assert.Equal("REC-12", data.GetProperty("PaymentRefNum").GetString());
            Assert.Equal("31", data.GetProperty("CustomerRef").GetProperty("value").GetString());
            Assert.Equal("41", data.GetProperty("DepositToAccountRef").GetProperty("value").GetString());
        }
        else
        {
            Assert.Equal("REC-12", data.GetProperty("DocNumber").GetString());
            Assert.Equal("Check", data.GetProperty("PayType").GetString());
            Assert.Equal("31", data.GetProperty("VendorRef").GetProperty("value").GetString());
            Assert.Equal("51", data.GetProperty("APAccountRef").GetProperty("value").GetString());
            var check = data.GetProperty("CheckPayment");
            Assert.Equal("41", check.GetProperty("BankAccountRef").GetProperty("value").GetString());
            Assert.Equal("NotSet", check.GetProperty("PrintStatus").GetString());
        }
    }
}
