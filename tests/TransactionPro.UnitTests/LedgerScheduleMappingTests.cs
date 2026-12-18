using System.Text.Json;
using TransactionPro.Application;

namespace TransactionPro.UnitTests;

public sealed class LedgerScheduleMappingTests
{
    [Theory]
    [InlineData("journalentry", "JournalEntry", "PostingType")]
    [InlineData("deposit", "Deposit", "DepositToAccountId")]
    public void LedgerSchedulesRequireTheirOwnFieldsAndUseThePreviewRowLimit(
        string entityInput, string entity, string requiredField)
    {
        Assert.Equal(entity, ImportScheduleMapping.NormalizeEntity(entityInput));
        Assert.False(ImportScheduleMapping.RequiresRegion(entity));
        Assert.Equal(PreviewLedgerImports.MaxRows, ImportScheduleMapping.RowLimit(entity));

        var mapping = new Dictionary<string, string>
        {
            ["RefNumber"] = "Number", ["TxnDate"] = "Date", ["AccountId"] = "Account",
            ["Amount"] = "Line amount", ["Description"] = "Description"
        };
        Assert.Throws<InvalidDataException>(() => ImportScheduleMapping.Parse(entity, JsonSerializer.Serialize(mapping)));
        mapping.Add(requiredField, "Ledger field");
        Assert.Equal(mapping, ImportScheduleMapping.Parse(entity, JsonSerializer.Serialize(mapping)));
    }
}
