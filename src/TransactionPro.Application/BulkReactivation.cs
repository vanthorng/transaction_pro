namespace TransactionPro.Application;

public sealed record ReactivationRecord(string Id, string SyncToken, string Name, bool? Active, string? Type = null,
    decimal? Balance = null, decimal? QuantityOnHand = null, string? Currency = null, string? ProtectionCode = null);

public interface IBulkReactivationGateway
{
    Task<IReadOnlyList<ReactivationRecord>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct);
    Task ReactivateAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct);
}

public static class BulkReactivation
{
    public const string ConfirmationPhrase = "REACTIVATE";

    public static BulkCandidate Preview(string id, ReactivationRecord? record)
    {
        var issue = EligibilityIssue(record);
        return new(new(id, null, null, null, null, record?.Balance, record?.Currency, issue is null ? "Eligible" : "Blocked", issue)
        {
            Name = record?.Name, Active = record?.Active, Type = record?.Type, QuantityOnHand = record?.QuantityOnHand
        }, record?.SyncToken);
    }

    public static string? EligibilityIssue(ReactivationRecord? record)
    {
        if (record is null) return "not_found";
        if (record.Active == true) return "already_active";
        if (record.Active is null || string.IsNullOrEmpty(record.SyncToken) || string.IsNullOrWhiteSpace(record.Name))
            return "incomplete_record";
        if (record.ProtectionCode is not null) return record.ProtectionCode;
        if (record.Type == "Inventory" && record.QuantityOnHand is null) return "quantity_unavailable";
        if (record.Type == "Inventory" && record.QuantityOnHand != 0) return "nonzero_inventory";
        return null;
    }
}
