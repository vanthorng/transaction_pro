using TransactionPro.Infrastructure;
using ClosedXML.Excel;
using System.IO.Compression;
using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.UnitTests;

public class TabularReaderTests
{
    [Fact]
    public void ReadsSelectedWorksheetAndPreservesRowNumbers()
    {
        using var book = new XLWorkbook();
        book.AddWorksheet("Other").Cell(1, 1).Value = "Ignore";
        var sheet = book.AddWorksheet("Invoices");
        sheet.Cell(1, 1).Value = "RefNumber";
        sheet.Cell(1, 2).Value = "Customer";
        sheet.Cell(2, 1).Value = "A";
        sheet.Cell(2, 2).Value = "Acme";
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;

        var doc = new TabularReader().Read(stream, "sample.xlsx", "Invoices");

        Assert.Equal(new[] { "Other", "Invoices" }, doc.SheetNames);
        Assert.Equal(new[] { "RefNumber", "Customer" }, doc.Headers);
        Assert.Equal(2, Assert.Single(doc.Rows).Number);
        Assert.Equal("Acme", doc.Rows[0].Get("Customer"));
    }

    [Fact]
    public void RequiresSheetChoiceForMultiSheetWorkbook()
    {
        using var book = new XLWorkbook();
        book.AddWorksheet("A").Cell(1, 1).Value = "A";
        book.AddWorksheet("B").Cell(1, 1).Value = "B";
        using var stream = new MemoryStream();
        book.SaveAs(stream);
        stream.Position = 0;
        Assert.Throws<InvalidDataException>(() => new TabularReader().Read(stream, "sample.xlsx", null));
    }

    [Fact]
    public void MapsRenamedCsvHeaders()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("Invoice No,Buyer,When,SKU,Qty,Price\nA,Acme,2026-12-01,Service,2,12.50\n"));
        var doc = new TabularReader().Read(stream, "sample.csv", null);
        var map = new InvoiceMap(new Dictionary<string,string> { ["RefNumber"]="Invoice No", ["Customer"]="Buyer", ["TxnDate"]="When", ["LineItem"]="SKU", ["LineQty"]="Qty", ["LineUnitPrice"]="Price" });
        var mapped = map.Apply(doc);
        Assert.Equal("Service", Assert.Single(mapped).Get("LineItem"));
    }

    [Fact]
    public void RejectsExcessiveExpandedWorkbookBeforeParsing()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        using (var entry = archive.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.SmallestSize).Open())
        {
            var block = new byte[1024 * 1024];
            for (var i = 0; i < 33; i++) entry.Write(block);
        }
        stream.Position = 0;
        var error = Assert.Throws<InvalidDataException>(() => new TabularReader().Read(stream, "large.xlsx", "Invoices"));
        Assert.Contains("expanded", error.Message);
    }
}


