using System.Text.Json;
using TransactionPro.Application;

namespace TransactionPro.UnitTests;

public sealed class AdditionalScheduleMappingTests
{
    [Theory]
    [InlineData("RefundReceipt", true, ImportScheduleMapping.MaxRows, "PaymentRefNumber")]
    [InlineData("VendorCredit", true, ImportScheduleMapping.MaxRows, "ExpenseAmount")]
    [InlineData("Transfer", false, PreviewLedgerImports.MaxRows, "ToAccountId")]
    public void ValidatesEachEntityMappingAndUsesTheImmediateImportRowLimit(
        string entity, bool requiresRegion, int rowLimit, string requiredField)
    {
        var template = ImportSamples.All.First(sample => sample.Entity == entity);
        var fields = template.Headers.ToDictionary(header => header, header => "Source " + header);

        Assert.Equal(entity, ImportScheduleMapping.NormalizeEntity(entity.ToLowerInvariant()));
        Assert.Equal(requiresRegion, ImportScheduleMapping.RequiresRegion(entity));
        Assert.Equal(rowLimit, ImportScheduleMapping.RowLimit(entity));
        Assert.Equal(fields, ImportScheduleMapping.Parse(entity, JsonSerializer.Serialize(fields)));

        Assert.True(fields.Remove(requiredField));
        Assert.Throws<InvalidDataException>(() => ImportScheduleMapping.Parse(entity, JsonSerializer.Serialize(fields)));
    }

    [Theory]
    [InlineData("LineAmount")]
    [InlineData("LineQty,LineUnitPrice")]
    [InlineData("ExpenseAccount,ExpenseAmount")]
    public void VendorCreditRequiresAnAccountOrItemAndItsAmountFields(string amountFields)
    {
        var fields = new Dictionary<string, string>
        {
            ["RefNumber"] = "Credit", ["Vendor"] = "Supplier", ["TxnDate"] = "Date"
        };
        foreach (var field in amountFields.Split(','))
            fields.Add(field, field);
        if (!fields.ContainsKey("ExpenseAccount"))
            fields.Add("LineItem", "Product");

        Assert.Equal(fields, ImportScheduleMapping.Parse("VendorCredit", JsonSerializer.Serialize(fields)));
    }
}
