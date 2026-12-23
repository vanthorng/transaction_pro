using ClosedXML.Excel;
using TransactionPro.Application;

namespace TransactionPro.Infrastructure;

public static class ImportSampleWorkbook
{
    public static byte[] Write(ImportSample sample)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.AddWorksheet(sample.Entity[..Math.Min(31, sample.Entity.Length)]);
        for (var column = 0; column < sample.Headers.Length; column++)
        {
            if (sample.Headers[column] == "ParentId")
                sheet.Column(column + 1).Style.NumberFormat.Format = "@";
            sheet.Cell(1, column + 1).Value = sample.Headers[column];
        }

        for (var row = 0; row < sample.Rows.Length; row++)
        {
            for (var column = 0; column < sample.Headers.Length; column++)
                sheet.Cell(row + 2, column + 1).Value = sample.Rows[row][column];
        }

        sheet.Range(1, 1, 1, sample.Headers.Length).Style.Font.Bold = true;
        sheet.SheetView.FreezeRows(1);
        sheet.Columns(1, sample.Headers.Length).AdjustToContents();

        using var output = new MemoryStream();
        workbook.SaveAs(output);
        return output.ToArray();
    }
}
