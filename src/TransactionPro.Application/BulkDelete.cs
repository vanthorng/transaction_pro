using System.Text.Json.Serialization;

namespace TransactionPro.Application;

public enum BulkEntity { Invoice = 0, Bill = 1, Customer = 2, Vendor = 3, Item = 4, Account = 5 }
public enum BulkOperation { Delete, Deactivate, Reactivate, Update }

public sealed record DeleteTransaction(string Id, string SyncToken, string? DocumentNumber,
    DateOnly? Date, string? Payee, decimal? Total, decimal? Balance, string? Currency, bool HasLinks);

public sealed record BulkRow(string Id, string? DocumentNumber, DateOnly? Date, string? Payee,
    decimal? Total, decimal? Balance, string? Currency, string Status, string? Code)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? SourceRow { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public BulkUpdateChanges? Changes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Active { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Type { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public decimal? QuantityOnHand { get; init; }
}

public sealed record BulkCandidate(BulkRow Row, string? SyncToken);

public interface IBulkDeleteGateway
{
    Task<IReadOnlyList<DeleteTransaction>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct);
    Task DeleteAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct);
}

public static class BulkAction
{
    public const int Limit = 25;

    public static bool IsDelete(BulkEntity entity) => entity is BulkEntity.Invoice or BulkEntity.Bill;

    public static bool TryValidateIds(string[]? ids) => ids is { Length: > 0 and <= Limit } &&
        ids.All(id => id is { Length: > 0 and <= 32 } && id.All(char.IsAsciiDigit)) &&
        ids.Distinct(StringComparer.Ordinal).Count() == ids.Length;
}

public static class BulkDelete
{
    public const string ConfirmationPhrase = "DELETE";

    public static BulkCandidate Preview(string id, DeleteTransaction? transaction)
    {
        var issue = EligibilityIssue(transaction);
        return new(new(id, transaction?.DocumentNumber, transaction?.Date, transaction?.Payee, transaction?.Total,
            transaction?.Balance, transaction?.Currency, issue is null ? "Eligible" : "Blocked", issue), transaction?.SyncToken);
    }

    public static string? EligibilityIssue(DeleteTransaction? transaction)
    {
        if (transaction is null) return "not_found";
        if (transaction.HasLinks) return "linked_transaction";
        if (string.IsNullOrEmpty(transaction.SyncToken) || transaction.Total is null || transaction.Balance is null)
            return "incomplete_transaction";
        return transaction.Balance != transaction.Total ? "applied_payment_or_credit" : null;
    }
}
