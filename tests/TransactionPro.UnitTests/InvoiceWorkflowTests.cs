using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.UnitTests;

public class InvoiceWorkflowTests
{
    [Fact]
    public void RepeatedReferenceBecomesOneInvoiceWithTwoLines()
    {
        var rows = new[]
        {
            new SourceRow(2, new Dictionary<string,string> { ["RefNumber"]="INV-1", ["Customer"]="Acme", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="2", ["LineRate"]="15" }),
            new SourceRow(3, new Dictionary<string,string> { ["RefNumber"]="INV-1", ["Customer"]="Acme", ["TxnDate"]="2026-12-01", ["LineItem"]="Product", ["LineQty"]="1", ["LineRate"]="20" })
        };

        var result = InvoiceNormalizer.Normalize(rows, Region.US);

        Assert.Single(result);
        Assert.Equal(2, result[0].Lines.Count);
        Assert.Equal(new[] { 2, 3 }, result[0].SourceRows);
        Assert.Empty(result[0].Issues);
    }

    [Fact]
    public void ConflictingCustomerBlocksGroupedInvoice()
    {
        var rows = new[] {
            new SourceRow(2, new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="One", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="1", ["LineUnitPrice"]="10" }),
            new SourceRow(3, new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="Two", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="1", ["LineUnitPrice"]="10" })
        };
        var invoice = Assert.Single(InvoiceNormalizer.Normalize(rows, Region.US));
        Assert.Contains(invoice.Issues, i => i.Code == "HEADER_CONFLICT" && i.Rows.SequenceEqual(new[] { 2, 3 }));
    }

    [Fact]
    public void SampleUnitPriceColumnSetsLineAmount()
    {
        var row = new SourceRow(2, new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="One", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="2", ["LineUnitPrice"]="12.50" });
        var invoice = Assert.Single(InvoiceNormalizer.Normalize([row], Region.US));
        Assert.Empty(invoice.Issues);
        Assert.Equal(25m, Assert.Single(invoice.Lines).Amount);
    }

    [Fact]
    public void ConflictingLineAmountBlocksInvoice()
    {
        var row = new SourceRow(2, new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="One", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="2", ["LineUnitPrice"]="10", ["LineAmount"]="15" });
        var invoice = Assert.Single(InvoiceNormalizer.Normalize([row], Region.US));
        Assert.Contains(invoice.Issues, i => i.Code == "LINE_AMOUNT_MISMATCH" && i.Rows.SequenceEqual(new[] { 2 }));
    }

    [Fact]
    public void InvalidProvidedQuantityBlocksInvoiceEvenWithAmount()
    {
        var row = new SourceRow(2, new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="One", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="two", ["LineAmount"]="20" });
        var invoice = Assert.Single(InvoiceNormalizer.Normalize([row], Region.US));
        Assert.Contains(invoice.Issues, i => i.Code == "LINE_NUMBER_INVALID");
    }

    [Theory]
    [InlineData("")]
    [InlineData("20")]
    public void QuantityWithoutUnitPriceBlocksInvoice(string amount)
    {
        var row = new SourceRow(2, new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="One", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="2", ["LineAmount"] = amount });
        var invoice = Assert.Single(InvoiceNormalizer.Normalize([row], Region.US));
        Assert.Contains(invoice.Issues, i => i.Code == "LINE_PAIR_REQUIRED");
    }

    [Theory]
    [InlineData(Region.US, "LineTaxCode", "GST")]
    [InlineData(Region.NonUS, "LineTaxable", "TAX")]
    public void WrongRegionTaxFieldBlocksInvoice(Region region, string column, string value)
    {
        var fields = new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="One", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="1", ["LineUnitPrice"]="10", [column]=value };
        var invoice = Assert.Single(InvoiceNormalizer.Normalize([new SourceRow(2, fields)], region));
        Assert.Contains(invoice.Issues, i => i.Code == "REGION_TAX_MISMATCH" && i.Rows.SequenceEqual(new[] { 2 }));
    }
}


