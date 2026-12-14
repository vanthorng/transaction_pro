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
