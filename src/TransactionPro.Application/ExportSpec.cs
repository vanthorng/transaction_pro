namespace TransactionPro.Application;

public sealed record ExportSpec(string Entity, IReadOnlyList<string> Fields)
{
    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Invoice"] = ["Id", "DocNumber", "TxnDate", "CustomerId", "TotalAmt"],
        ["Customer"] = ["Id", "DisplayName", "PrimaryEmail", "Active"]
    };

    public static IReadOnlyDictionary<string, string[]> Supported => Allowed;

    public static bool TryCreate(string? entity, IReadOnlyList<string>? requestedFields, out ExportSpec? spec)
    {
        spec = null;
        if (entity is null || !Allowed.TryGetValue(entity, out var fields)) return false;
        var selected = requestedFields is { Count: > 0 } ? requestedFields : fields;
        if (selected.Count > fields.Length || selected.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count) return false;
        var canonical = new List<string>(selected.Count);
        foreach (var field in selected)
        {
            var match = fields.FirstOrDefault(f => f.Equals(field, StringComparison.OrdinalIgnoreCase));
            if (match is null) return false;
            canonical.Add(match);
        }
        spec = new ExportSpec(entity.Equals("Invoice", StringComparison.OrdinalIgnoreCase) ? "Invoice" : "Customer", canonical);
        return true;
    }
}

public interface IExportGateway
{
    Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> QueryAsync(string realmId, ExportSpec spec,
        DateOnly? from, DateOnly? to, CancellationToken ct);
}
