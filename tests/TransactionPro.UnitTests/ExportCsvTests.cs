using TransactionPro.Application;

namespace TransactionPro.UnitTests;

public sealed class ExportCsvTests
{
    [Fact]
    public void SelectedColumnsAreEscapedAndOrdered()
    {
        var rows = new[] { new Dictionary<string, string> { ["Id"] = "1", ["DisplayName"] = "Acme, \"West\"" } };
        var csv = ExportCsv.Write(["DisplayName", "Id"], rows);
        Assert.Equal("DisplayName,Id\r\n\"Acme, \"\"West\"\"\",1\r\n", csv);
    }

    [Fact]
    public void SpreadsheetFormulaLikeTextIsRenderedAsLiteral()
    {
        var rows = new[] { new Dictionary<string, string> { ["DisplayName"] = "=HYPERLINK(\"https://example.com\")" } };
        var csv = ExportCsv.Write(["DisplayName"], rows);
        Assert.StartsWith("DisplayName\r\n\"'=HYPERLINK", csv);
    }
}
