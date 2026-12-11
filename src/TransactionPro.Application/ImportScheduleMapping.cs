using System.Text.Json;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public static class ImportScheduleMapping
{
    public const int MaxRows = 5_000;
    public const int MaxDocuments = 500;
    public const int MaxBytes = 10 * 1024 * 1024;

    public static Dictionary<string, string> Parse(string entity, string json)
    {
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
        var required = entity == "Bill" ? new[] { "RefNumber", "Vendor", "TxnDate" } : ["RefNumber", "Customer", "TxnDate", "LineItem"];
        var supported = entity == "Bill" ? PreviewBills.SupportedFields : InvoiceMap.SupportedFields;
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (target, source) in fields)
        {
            if (!supported.Contains(target) || string.IsNullOrWhiteSpace(source) || !result.TryAdd(target, source.Trim()))
                throw new InvalidDataException($"Invalid or duplicate mapping for {target}");
        }
        if (required.Any(x => !result.ContainsKey(x)))
            throw new InvalidDataException($"Mapping must include {string.Join(", ", required)}");
        if (result.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Count)
            throw new InvalidDataException("One source column cannot map to multiple fields");
        return result;
    }

    public static void ValidateDocument(TabularDocument document, IReadOnlyDictionary<string, string> fields)
    {
        var sources = fields.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sources.Except(document.Headers, StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidDataException("The file is missing one or more mapped columns");
        if (document.Rows.Count == 0) throw new InvalidDataException("The file contains no rows");
        foreach (var header in document.Headers.Where(x => !sources.Contains(x)))
            if (document.Rows.Any(row => row.Get(header).Length > 0))
                throw new InvalidDataException($"Scheduled imports require a mapping for populated column '{header}'");
        if (document.Rows.Select(x => x.Get(fields["RefNumber"])).Distinct(StringComparer.OrdinalIgnoreCase).Count() > MaxDocuments)
            throw new InvalidDataException($"A scheduled file can contain up to {MaxDocuments} documents");
    }
}
