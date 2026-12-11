using TransactionPro.Infrastructure;
using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.UnitTests;

public class SuppliedWorkbookTests
{
    [Theory]
    [InlineData("US")]
    [InlineData("Non-US")]
    public void SuppliedInvoiceSheetCanBeMappedAndGrouped(string region)
    {
        var path = $@"C:\Users\ThaiVanthorng\Downloads\Transaction_Pro_Importer_Online_Sample_Import_Files_-_{region}_Version.xlsx";
        if (!File.Exists(path)) return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var document = new TabularReader().Read(stream, path, "Invoices");
        var map = InvoiceMap.FromMatchingHeaders(document);
        var invoices = InvoiceNormalizer.Normalize(map.Apply(document), region == "US" ? Region.US : Region.NonUS);
        Assert.NotEmpty(invoices);
        Assert.Contains(invoices, x => x.Lines.Count > 1);
        Assert.All(invoices, x => Assert.Empty(x.Issues));
    }
}


