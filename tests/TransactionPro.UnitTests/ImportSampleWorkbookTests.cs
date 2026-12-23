using ClosedXML.Excel;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class ImportSampleWorkbookTests
{
    [Theory]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(35)]
    public void WorksheetTitlesRespectExcelLimitWithoutChangingSampleContent(int nameLength)
    {
        var entity = new string('A', nameLength);
        var sample = new ImportSample(entity, "any", ["RefNumber", "Amount"], [["EXAMPLE", "25.00"]], "Example guidance");
        using var bytes = new MemoryStream(ImportSampleWorkbook.Write(sample));
        using var workbook = new XLWorkbook(bytes);
        var sheet = Assert.Single(workbook.Worksheets);
        Assert.Equal(entity[..Math.Min(31, nameLength)], sheet.Name);
        Assert.Equal("RefNumber", sheet.Cell(1, 1).GetString());
        Assert.Equal("EXAMPLE", sheet.Cell(2, 1).GetString());
        Assert.Equal("25.00", sheet.Cell(2, 2).GetString());
        Assert.Equal($"import-{entity}-any.xlsx", sample.FileName);
    }
}
