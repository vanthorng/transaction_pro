namespace TransactionPro.Application;

public sealed record DeactivationRecord(string Id, string SyncToken, string Name, bool? Active, string? Type = null,
    decimal? Balance = null, decimal? QuantityOnHand = null, string? Currency = null,
    bool BalanceRequired = false, string? ProtectionCode = null);

public interface IBulkDeactivationGateway
{
    Task<IReadOnlyList<DeactivationRecord>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct);
    Task DeactivateAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct);
}

public static class BulkDeactivation
{
    public const string ConfirmationPhrase = "DEACTIVATE";

    public static BulkCandidate Preview(string id, DeactivationRecord? record)
    {
        var issue = EligibilityIssue(record);
        return new(new(id, null, null, null, null, record?.Balance, record?.Currency, issue is null ? "Eligible" : "Blocked", issue)
        {
            Name = record?.Name, Active = record?.Active, Type = record?.Type, QuantityOnHand = record?.QuantityOnHand
        }, record?.SyncToken);
    }

    public static string? EligibilityIssue(DeactivationRecord? record)
    {
        if (record is null) return "not_found";
        if (record.Active == false) return "already_inactive";
        if (record.Active is null || string.IsNullOrEmpty(record.SyncToken) || string.IsNullOrWhiteSpace(record.Name))
            return "incomplete_record";
        if (record.ProtectionCode is not null) return record.ProtectionCode;
        if (record.BalanceRequired && record.Balance is null) return "balance_unavailable";
        if (record.Balance is not (null or 0m)) return "nonzero_balance";
        if (record.Type == "Inventory" && record.QuantityOnHand is null) return "quantity_unavailable";
        if (record.QuantityOnHand is not (null or 0m)) return "nonzero_inventory";
        return null;
    }
}
