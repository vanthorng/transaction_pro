using TransactionPro.Domain;

namespace TransactionPro.Application;

public sealed record TabularDocument(string[] SheetNames, string[] Headers, IReadOnlyList<SourceRow> Rows);

public sealed record InvoiceMap(IReadOnlyDictionary<string, string> Fields)
{
    public static IReadOnlySet<string> SupportedFields { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "RefNumber", "Customer", "TxnDate", "AmountsInclTax", "LineItem", "LineDesc", "LineQty", "LineUnitPrice", "LineAmount", "LineTaxCode", "LineTaxable"
    };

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
        return new(SupportedFields.Where(x => document.Headers.Contains(x, StringComparer.OrdinalIgnoreCase)).ToDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase));
    }
}


