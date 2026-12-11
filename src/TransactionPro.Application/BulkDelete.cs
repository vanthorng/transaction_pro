namespace TransactionPro.Application;

public enum DeleteEntity { Invoice, Bill }

public sealed record DeleteTransaction(string Id, string SyncToken, string? DocumentNumber,
    DateOnly? Date, string? Payee, decimal? Total, decimal? Balance, string? Currency, bool HasLinks);

public sealed record DeleteRow(string Id, string? DocumentNumber, DateOnly? Date, string? Payee,
    decimal? Total, decimal? Balance, string? Currency, string Status, string? Code);

public sealed record DeleteCandidate(DeleteRow Row, string? SyncToken);

public interface IBulkDeleteGateway
{
    Task<IReadOnlyList<DeleteTransaction>> ReadAsync(string realmId, DeleteEntity entity, string[] ids, CancellationToken ct);
    Task DeleteAsync(string realmId, DeleteEntity entity, string id, string syncToken, CancellationToken ct);
}

public static class BulkDelete
{
    public const int Limit = 25;
    public const string ConfirmationPhrase = "DELETE";

    public static bool TryValidateIds(string[]? ids) => ids is { Length: > 0 and <= Limit } &&
        ids.All(id => id is { Length: > 0 and <= 32 } && id.All(char.IsAsciiDigit)) &&
        ids.Distinct(StringComparer.Ordinal).Count() == ids.Length;

    public static DeleteCandidate Preview(string id, DeleteTransaction? transaction)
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
