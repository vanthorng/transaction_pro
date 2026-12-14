using System.Text;

namespace TransactionPro.Application;

public static class ExportCsv
{
    public static string Write(IReadOnlyList<string> columns, IEnumerable<IReadOnlyDictionary<string, string>> rows)
    {
        static string Cell(string? value, bool protectFormula)
        {
            value ??= "";
            if (protectFormula && value.TrimStart(' ', '\t', '\r').FirstOrDefault() is '=' or '+' or '-' or '@')
                value = "'" + value;
            return value.IndexOfAny([',', '"', '\r', '\n']) >= 0
                ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
        }

        var output = new StringBuilder();
        output.AppendJoin(',', columns.Select(column => Cell(column, false))).Append("\r\n");
        foreach (var row in rows)
            output.AppendJoin(',', columns.Select(column => Cell(row.GetValueOrDefault(column), column != "TotalAmt"))).Append("\r\n");
        return output.ToString();
    }
}
