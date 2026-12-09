using TransactionPro.Domain;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using ClosedXML.Excel;
using Microsoft.VisualBasic.FileIO;

namespace TransactionPro.Core;

public sealed record TabularDocument(string[] SheetNames, string[] Headers, IReadOnlyList<SourceRow> Rows);

public static class TabularReader
{
    public static TabularDocument Read(Stream input, string fileName, string? sheetName, int maxRows = 50_000)
    {
        if (Path.GetExtension(fileName).Equals(".csv", StringComparison.OrdinalIgnoreCase)) return ReadCsv(input, maxRows);
        if (!Path.GetExtension(fileName).Equals(".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only CSV and XLSX are supported");
        using var bounded = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (bounded.Length + read > 10 * 1024 * 1024) throw new InvalidDataException("Workbook exceeds 10 MB compressed limit");
            bounded.Write(buffer, 0, read);
        }
        bounded.Position = 0;
        using (var zip = new ZipArchive(bounded, ZipArchiveMode.Read, leaveOpen: true))
        {
            if (zip.Entries.Count > 500 || zip.Entries.Sum(x => x.Length) > 32L * 1024 * 1024)
                throw new InvalidDataException("Workbook expanded content exceeds safety limit");
        }
        bounded.Position = 0;
        using var workbook = new XLWorkbook(bounded);
        var names = workbook.Worksheets.Select(s => s.Name).ToArray();
        if (names.Length == 0) throw new InvalidDataException("Workbook has no worksheets");
        if (sheetName is null && names.Length != 1) throw new InvalidDataException("Choose a worksheet");
        var sheet = workbook.Worksheets.FirstOrDefault(s => string.Equals(s.Name, sheetName ?? names[0], StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Worksheet not found");
        var lastRow = sheet.LastRowUsed()?.RowNumber() ?? 0;
        var lastColumn = sheet.Row(1).LastCellUsed()?.Address.ColumnNumber ?? 0;
        if (lastRow < 1 || lastColumn < 1) throw new InvalidDataException("Worksheet has no header row");
        if (lastRow - 1 > maxRows) throw new InvalidDataException("Too many rows");
        if (lastColumn > 256 || (long)lastRow * lastColumn > 2_000_000) throw new InvalidDataException("Worksheet cell budget exceeded");
        var headers = Enumerable.Range(1, lastColumn).Select(c => sheet.Cell(1, c).CachedValue.ToString().Trim()).ToArray();
        CheckHeaders(headers);
        var rows = new List<SourceRow>();
        for (var r = 2; r <= lastRow; r++)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var c = 1; c <= headers.Length; c++) values[headers[c - 1]] = ReadCell(sheet.Cell(r, c));
            if (values.Values.Any(v => v.Length > 0)) rows.Add(new(r, values));
        }
        return new(names, headers, rows);
    }

    private static string ReadCell(IXLCell cell)
    {
        if (!cell.HasFormula && cell.DataType == XLDataType.DateTime)
            return cell.GetDateTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return cell.CachedValue.ToString().Trim();
    }

    private static TabularDocument ReadCsv(Stream input, int maxRows)
    {
        using var csv = new TextFieldParser(input, new UTF8Encoding(false), true);
        csv.SetDelimiters(",");
        csv.HasFieldsEnclosedInQuotes = true;
        if (csv.EndOfData) throw new InvalidDataException("CSV has no header row");
        var headers = csv.ReadFields() ?? [];
        CheckHeaders(headers);
        var rows = new List<SourceRow>();
        var rowNumber = 1;
        while (!csv.EndOfData)
        {
            rowNumber++;
            if (rows.Count >= maxRows) throw new InvalidDataException("Too many rows");
            var fields = csv.ReadFields() ?? [];
            if (fields.Length != headers.Length) throw new InvalidDataException($"CSV row {rowNumber} has the wrong number of columns");
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < headers.Length; i++) values[headers[i]] = fields[i].Trim();
            if (values.Values.Any(v => v.Length > 0)) rows.Add(new(rowNumber, values));
        }
        return new([], headers, rows);
    }

    private static void CheckHeaders(string[] headers)
    {
        if (headers.Length == 0 || headers.Any(string.IsNullOrWhiteSpace) || headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Length)
            throw new InvalidDataException("Headers must be nonempty and unique");
    }
}

public sealed record InvoiceMap(IReadOnlyDictionary<string, string> Fields)
{
    public IReadOnlyList<SourceRow> Apply(TabularDocument document)
    {
        foreach (var field in new[] { "RefNumber", "Customer", "TxnDate", "LineItem" })
            if (!Fields.TryGetValue(field, out var source) || !document.Headers.Contains(source, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"Missing mapping for {field}");
        if (Fields.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Fields.Count)
            throw new InvalidDataException("One source column cannot map to multiple fields");
        return document.Rows.Select(row => new SourceRow(row.Number, Fields.ToDictionary(kv => kv.Key, kv => row.Get(kv.Value), StringComparer.OrdinalIgnoreCase))).ToArray();
    }

    public static InvoiceMap FromMatchingHeaders(TabularDocument document)
    {
        var known = new[] { "RefNumber", "Customer", "TxnDate", "AmountsInclTax", "LineItem", "LineDesc", "LineQty", "LineUnitPrice", "LineAmount", "LineTaxCode", "LineTaxable" };
        return new(known.Where(x => document.Headers.Contains(x, StringComparer.OrdinalIgnoreCase)).ToDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase));
    }
}

