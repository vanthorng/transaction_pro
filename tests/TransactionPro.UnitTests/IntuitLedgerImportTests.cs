using System.Text.Json;
using Intuit.Ipp.Data;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitLedgerImportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SendsBalancedJournalLinesAndRequiredCustomer(bool nonUs)
    {
        var document = new PreparedLedgerDocument("JE-42", new DateOnly(2026, 12, 14), "", "Correction",
            [new(2, "11", 12.75m, JournalPosting.Debit, "Receivable", ContactEntity.Customer, "7"),
             new(3, "15", 12.75m, JournalPosting.Credit, "Offset", null, "")], 12.75m, [2, 3], []);
        var request = Assert.IsType<JournalEntry>(IntuitQboGateway.BuildLedgerDocument(LedgerImportEntity.JournalEntry, document, nonUs));
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(request));
        var body = json.RootElement;
        Assert.Equal("JE-42", body.GetProperty("DocNumber").GetString());
        Assert.Equal("2026-12-14", body.GetProperty("TxnDate").GetString());
        Assert.Equal(nonUs, body.TryGetProperty("GlobalTaxCalculation", out var tax));
        if (nonUs) Assert.Equal("TaxExcluded", tax.GetString());
        var lines = body.GetProperty("Line");
        Assert.Equal(12.75m, lines[0].GetProperty("Amount").GetDecimal());
        Assert.Equal(12.75m, lines[1].GetProperty("Amount").GetDecimal());
        var debit = lines[0].GetProperty("JournalEntryLineDetail");
        Assert.Equal("Debit", debit.GetProperty("PostingType").GetString());
        Assert.Equal("11", debit.GetProperty("AccountRef").GetProperty("value").GetString());
        Assert.Equal("Customer", debit.GetProperty("Entity").GetProperty("Type").GetString());
        Assert.Equal("7", debit.GetProperty("Entity").GetProperty("EntityRef").GetProperty("value").GetString());
        Assert.Equal("Credit", lines[1].GetProperty("JournalEntryLineDetail").GetProperty("PostingType").GetString());
    }

    [Theory]
    [InlineData(LedgerImportEntity.Expense, ExpensePaymentType.Cash, false, false)]
    [InlineData(LedgerImportEntity.Expense, ExpensePaymentType.Check, false, false)]
    [InlineData(LedgerImportEntity.Expense, ExpensePaymentType.CreditCard, false, true)]
    [InlineData(LedgerImportEntity.CreditCardCredit, ExpensePaymentType.CreditCard, true, true)]
    public void SerializesPurchaseAndConfirmsAmountAndDirection(LedgerImportEntity entity,
        ExpensePaymentType paymentType, bool credit, bool nonUs)
    {
        var document = new PreparedLedgerDocument("PUR-42", new DateOnly(2026, 12, 14), "", "Office",
            [new(2, "15", 20m, null, "Paper", null, ""), new(3, "18", 5.50m, null, "Pens", null, "")],
            25.50m, [2, 3], [], Purchase: new("42", paymentType, credit, "201"));
        var request = Assert.IsType<Purchase>(IntuitQboGateway.BuildLedgerDocument(entity, document, nonUs));
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(request));
        var body = json.RootElement;
        Assert.Equal(paymentType == ExpensePaymentType.CreditCard, body.TryGetProperty("Credit", out var creditProperty));
        if (paymentType == ExpensePaymentType.CreditCard) Assert.Equal(credit, creditProperty.GetBoolean());
        Assert.Equal(paymentType.ToString(), body.GetProperty("PaymentType").GetString());
        Assert.Equal("42", body.GetProperty("AccountRef").GetProperty("value").GetString());
        Assert.Equal("201", body.GetProperty("EntityRef").GetProperty("value").GetString());
        Assert.Equal("Vendor", body.GetProperty("EntityRef").GetProperty("type").GetString());
        Assert.Equal("[Ref PUR-42] Office", body.GetProperty("PrivateNote").GetString());
        Assert.Equal(nonUs, body.TryGetProperty("GlobalTaxCalculation", out var tax));
        if (nonUs) Assert.Equal("NotApplicable", tax.GetString());
        var lines = body.GetProperty("Line");
        Assert.Equal(20m, lines[0].GetProperty("Amount").GetDecimal());
        Assert.Equal("18", lines[1].GetProperty("AccountBasedExpenseLineDetail").GetProperty("AccountRef").GetProperty("value").GetString());
        Assert.False(body.TryGetProperty("LinkedTxn", out _));
        Assert.False(body.TryGetProperty("TotalAmt", out _));

        request.TotalAmt = 25.50m;
        request.TotalAmtSpecified = true;
        Assert.True(IntuitQboGateway.MatchesLedgerDocument(request, document));
        Assert.True(IntuitQboGateway.IsPurchaseDirection(request, credit));
        Assert.False(IntuitQboGateway.IsPurchaseDirection(request, !credit));
        var row = IntuitExportGateway.PurchaseRow(request);
        Assert.Equal("25.50", row["TotalAmt"]);
        Assert.Equal(credit.ToString(), row["Credit"]);
        Assert.Equal("42", row["PaymentAccountId"]);
        Assert.Equal("201", row["PayeeId"]);

        request.EntityRef.type = "Customer";
        Assert.False(IntuitQboGateway.MatchesLedgerDocument(request, document));
        request.EntityRef.type = "Vendor";
        request.CreditSpecified = true;
        request.Credit = !credit;
        Assert.False(IntuitQboGateway.MatchesLedgerDocument(request, document));
        request.Credit = credit;
        request.TotalAmt++;
        Assert.False(IntuitQboGateway.MatchesLedgerDocument(request, document));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LinkedDepositUsesWholeTransactionLinksAndConfirmsEverySource(bool nonUs)
    {
        var date = new DateOnly(2026, 12, 14);
        var document = new PreparedLedgerDocument("BANK-1", date, "1", "",
            [new(2, "", 25.50m, null, "", null, "", new(DepositSourceType.Payment, "71")),
             new(3, "", 10m, null, "", null, "", new(DepositSourceType.SalesReceipt, "71"))],
            35.50m, [2, 3], []);
        var request = Assert.IsType<Deposit>(IntuitQboGateway.BuildLedgerDocument(LedgerImportEntity.Deposit, document, nonUs));
        using var posted = JsonDocument.Parse(new JsonObjectSerializer().Serialize(request));
        Assert.Equal("1", posted.RootElement.GetProperty("DepositToAccountRef").GetProperty("value").GetString());
        Assert.Equal(nonUs, posted.RootElement.TryGetProperty("GlobalTaxCalculation", out var tax));
        if (nonUs) Assert.Equal("NotApplicable", tax.GetString());
        var postedLines = posted.RootElement.GetProperty("Line");
        Assert.All(postedLines.EnumerateArray(), line =>
        {
            Assert.False(line.TryGetProperty("Amount", out _));
            Assert.False(line.TryGetProperty("DetailType", out _));
            Assert.False(line.TryGetProperty("DepositLineDetail", out _));
            Assert.Equal("0", line.GetProperty("LinkedTxn")[0].GetProperty("TxnLineId").GetString());
        });
        Assert.Equal("Payment", postedLines[0].GetProperty("LinkedTxn")[0].GetProperty("TxnType").GetString());
        Assert.Equal("SalesReceipt", postedLines[1].GetProperty("LinkedTxn")[0].GetProperty("TxnType").GetString());
        Assert.False(IntuitQboGateway.MatchesLedgerDocument(request, document));

        request.TotalAmt = 35.50m;
        request.TotalAmtSpecified = true;
        request.Line[0].Amount = 25.50m;
        request.Line[1].Amount = 10m;
        foreach (var line in request.Line) line.AmountSpecified = true;
        Array.Reverse(request.Line);
        Assert.True(IntuitQboGateway.MatchesLedgerDocument(request, document));
        request.Line[0].LinkedTxn[0].TxnId = "72";
        Assert.False(IntuitQboGateway.MatchesLedgerDocument(request, document));
    }

    [Fact]
    public void SendsDirectDepositWithBankDestinationAndNoPaymentLinks()
    {
        var document = new PreparedLedgerDocument("DP-42", new DateOnly(2026, 12, 14), "1", "Cash received",
            [new(2, "15", 20.00m, null, "Cash", null, "")], 20.00m, [2], []);
        var request = Assert.IsType<Deposit>(IntuitQboGateway.BuildLedgerDocument(LedgerImportEntity.Deposit, document, false));
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(request));
        var body = json.RootElement;
        Assert.Equal("1", body.GetProperty("DepositToAccountRef").GetProperty("value").GetString());
        Assert.Equal("[Ref DP-42] Cash received", body.GetProperty("PrivateNote").GetString());
        Assert.False(body.TryGetProperty("DocNumber", out _));
        var line = Assert.Single(body.GetProperty("Line").EnumerateArray());
        Assert.Equal(20.00m, line.GetProperty("Amount").GetDecimal());
        Assert.Equal("15", line.GetProperty("DepositLineDetail").GetProperty("AccountRef").GetProperty("value").GetString());
        Assert.False(line.TryGetProperty("LinkedTxn", out _));
    }
}
