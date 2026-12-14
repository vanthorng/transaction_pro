using System.Text.Json;
using Intuit.Ipp.Data;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitPaymentImportTests
{
    [Theory]
    [InlineData(PaymentImportEntity.Payment, "Invoice")]
    [InlineData(PaymentImportEntity.BillPayment, "Bill")]
    public void SerializesRecordedPaymentWithExactlyOneApplication(PaymentImportEntity entity, string target)
    {
        var payment = new PreparedPayment("REC-12", "21", "31", "41", new DateOnly(2026, 12, 14), 25.50m,
            "Recorded previously", new("31", "0", 100m, "51"), [2], []);
        var request = IntuitQboGateway.BuildRecordedPayment(entity, payment);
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
