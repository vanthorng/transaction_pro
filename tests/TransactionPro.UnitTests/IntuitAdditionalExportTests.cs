using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitAdditionalExportTests
{
    [Fact]
    public void JournalAndDepositRowsExposeDocumentFieldsAndDistinguishMissingTotalsFromZero()
    {
        var journal = IntuitExportGateway.JournalRow(new JournalEntry
        {
            Id = "10", DocNumber = "J-1", TxnDate = new DateTime(2026, 12, 14), TxnDateSpecified = true,
            TotalAmt = 0, TotalAmtSpecified = true, CurrencyRef = new ReferenceType { Value = "USD" }
        });
        var deposit = IntuitExportGateway.DepositRow(new Deposit
        {
            Id = "11", DocNumber = "internal",
            DepositToAccountRef = new ReferenceType { Value = "40" }
        });
        Assert.Equal(ExportSpec.Supported["JournalEntry"], journal.Keys);
        Assert.Equal(new[] { "10", "J-1", "2026-12-14", "0", "USD" }, journal.Values);
        Assert.Equal(ExportSpec.Supported["Deposit"], deposit.Keys);
        Assert.Equal(new[] { "11", "", "40", "", "" }, deposit.Values);
    }

    [Fact]
    public void TransfersKeepSourceAndDestinationDistinct()
    {
        var transfer = IntuitExportGateway.TransferRow(new Transfer
        {
            Id = "12", FromAccountRef = new ReferenceType { Value = "40" },
            ToAccountRef = new ReferenceType { Value = "41" }, Amount = 125.50m, AmountSpecified = true
        });
        Assert.Equal(ExportSpec.Supported["Transfer"], transfer.Keys);
        Assert.Equal(new[] { "12", "", "40", "41", "125.50", "" }, transfer.Values);
    }

    [Theory]
    [InlineData(ItemsChoiceType.DueDays, 0, "0", "")]
    [InlineData(ItemsChoiceType.DayOfMonthDue, 15, "", "15")]
    public void TermsMapTheSuppliedDayWithoutInventingTheOther(
        ItemsChoiceType choice, int suppliedDay, string dueDays, string monthDay)
    {
        var term = IntuitExportGateway.TermRow(new Term
        {
            Id = "8", Name = "Terms", ItemsElementName = [choice], AnyIntuitObjects = [suppliedDay],
            Active = false, ActiveSpecified = true
        });
        Assert.Equal(ExportSpec.Supported["Term"], term.Keys);
        Assert.Equal(dueDays, term["DueDays"]);
        Assert.Equal(monthDay, term["DayOfMonthDue"]);
        Assert.Equal("False", term["Active"]);
        Assert.Empty(term["DiscountPercent"]);
    }
}
