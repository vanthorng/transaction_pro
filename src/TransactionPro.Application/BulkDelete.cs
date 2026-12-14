using System.Text.Json.Serialization;

namespace TransactionPro.Application;

public enum BulkEntity { Invoice = 0, Bill = 1, Customer = 2, Vendor = 3, Item = 4, Account = 5, SalesReceipt = 6, CreditMemo = 7, Estimate = 8, PurchaseOrder = 9, Payment = 10, BillPayment = 11 }
public enum BulkOperation { Delete, Deactivate, Reactivate, Update }

public sealed record PaymentApplication(string DocumentId, decimal Amount);

public sealed record DeleteTransaction(string Id, string SyncToken, string? DocumentNumber,
    DateOnly? Date, string? Payee, decimal? Total, decimal? Balance, string? Currency, bool HasLinks,
    string? ProtectionCode = null, string? DepositAccountId = null, string? TransactionStatus = null, IReadOnlyList<PaymentApplication>? Applications = null);

public sealed record BulkRow(string Id, string? DocumentNumber, DateOnly? Date, string? Payee,
    decimal? Total, decimal? Balance, string? Currency, string Status, string? Code)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DepositAccountId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? TransactionStatus { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<PaymentApplication>? Applications { get; init; }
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

    public static bool IsDelete(BulkEntity entity) => entity is BulkEntity.Invoice or BulkEntity.Bill ||
        IsSalesDocument(entity) || IsOrderDocument(entity) || IsPayment(entity);

    public static bool IsPayment(BulkEntity entity) => entity is BulkEntity.Payment or BulkEntity.BillPayment;

    public static bool IsOrderDocument(BulkEntity entity) => entity is BulkEntity.Estimate or BulkEntity.PurchaseOrder;

    public static bool IsSalesDocument(BulkEntity entity) => entity is BulkEntity.SalesReceipt or BulkEntity.CreditMemo;

    public static bool TryValidateIds(string[]? ids) => ids is { Length: > 0 and <= Limit } &&
        ids.All(id => id is { Length: > 0 and <= 32 } && id.All(char.IsAsciiDigit)) &&
        ids.Distinct(StringComparer.Ordinal).Count() == ids.Length;
}

public static class BulkDelete
{
    public const string ConfirmationPhrase = "DELETE";

    public static BulkCandidate Preview(BulkEntity entity, string id, DeleteTransaction? transaction)
    {
        var issue = EligibilityIssue(entity, transaction);
        var row = new BulkRow(id, transaction?.DocumentNumber, transaction?.Date, transaction?.Payee, transaction?.Total,
            transaction?.Balance, transaction?.Currency, issue is null ? "Eligible" : "Blocked", issue)
        {
            DepositAccountId = transaction?.DepositAccountId,
            TransactionStatus = transaction?.TransactionStatus,
            Applications = transaction?.Applications
        };
        return new(row, transaction?.SyncToken);
    }

    public static string? EligibilityIssue(BulkEntity entity, DeleteTransaction? transaction)
    {
        if (transaction is null) return "not_found";
        if (transaction.HasLinks) return "linked_transaction";
        if (transaction.ProtectionCode is { } protection) return protection;
        if (string.IsNullOrEmpty(transaction.SyncToken) || transaction.Total is null)
            return "incomplete_transaction";

        if (BulkAction.IsPayment(entity))
        {
            if (transaction.Total <= 0m) return "nonpositive_payment";
            if (transaction.Applications is null) return "incomplete_payment_application";
            return null;
        }

        if (entity == BulkEntity.Estimate)
            return string.Equals(transaction.TransactionStatus, "Converted", StringComparison.OrdinalIgnoreCase)
                ? "converted_estimate" : null;
        if (entity == BulkEntity.PurchaseOrder)
            return string.Equals(transaction.TransactionStatus, "Open", StringComparison.OrdinalIgnoreCase)
                ? null : "purchase_order_not_open";

        // A sales receipt records the sale and its payment together, so a zero balance is normal.
        if (entity == BulkEntity.SalesReceipt && transaction.Balance is null or 0m) return null;

        if (transaction.Balance is null) return "incomplete_transaction";
        return transaction.Balance != transaction.Total ? "applied_payment_or_credit" : null;
    }

    public static string? Recheck(BulkEntity entity, BulkCandidate candidate, DeleteTransaction? current)
    {
        if (EligibilityIssue(entity, current) is { } issue) return issue;
        if (current!.SyncToken != candidate.SyncToken) return "changed_since_preview";
        if (BulkAction.IsPayment(entity) && (current.Total != candidate.Row.Total ||
            current.Balance != candidate.Row.Balance ||
            candidate.Row.Applications is null || !current.Applications!.SequenceEqual(candidate.Row.Applications)))
            return "changed_since_preview";
        return null;
    }
}
