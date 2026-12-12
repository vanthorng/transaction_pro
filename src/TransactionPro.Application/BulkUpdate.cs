using System.Globalization;
using System.Text.Json.Serialization;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public sealed record UpdateTransaction(string Id, string SyncToken, string? DocumentNumber, DateOnly? TransactionDate,
    string? Payee, DateOnly? DueDate, string? PrivateNote);
public sealed record UpdateField<T>(T Before, T After);
public sealed record BulkUpdateChanges(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UpdateField<DateOnly?>? DueDate,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UpdateField<string?>? PrivateNote);

public interface IBulkUpdateGateway
{
    Task<IReadOnlyList<UpdateTransaction>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct);
    Task UpdateAsync(string realmId, BulkEntity entity, string id, string syncToken, BulkUpdateChanges changes, CancellationToken ct);
}

public static class BulkUpdate
{
    public const string ConfirmationPhrase = "UPDATE";
    public const int MaxBytes = 10 * 1024 * 1024;
    private static readonly HashSet<string> Columns = new(["Id", "DueDate", "PrivateNote"], StringComparer.OrdinalIgnoreCase);

    public static string[] ReadIds(TabularDocument document)
    {
        var headers = document.Headers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!headers.IsSubsetOf(Columns) || !headers.Contains("Id") || headers.Count < 2)
            throw new InvalidDataException("Use the Id column and at least one of DueDate or PrivateNote. Remove other columns.");

        var ids = document.Rows.Select(row => row.Get("Id")).ToArray();
        if (!BulkAction.TryValidateIds(ids))
            throw new InvalidDataException("Provide 1 to 25 rows with unique numeric QuickBooks IDs.");
        return ids;
    }

    public static BulkCandidate Preview(SourceRow source, UpdateTransaction? current)
    {
        var issue = EligibilityIssue(current);
        BulkUpdateChanges? changes = null;
        if (issue is null)
        {
            var note = source.Get("PrivateNote");
            var due = source.Get("DueDate");
            DateOnly? dueDate = null;
            if (due.Length > 0)
            {
                if (!DateOnly.TryParseExact(due, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    issue = "invalid_due_date";
                else
                    dueDate = parsed;
            }
            if (issue is null && note.Length > 4000) issue = "private_note_too_long";

            if (issue is null)
            {
                var dueChange = dueDate is not null && current!.DueDate != dueDate
                    ? new UpdateField<DateOnly?>(current.DueDate, dueDate) : null;
                var noteChange = note.Length > 0 && current!.PrivateNote != note
                    ? new UpdateField<string?>(current.PrivateNote, note) : null;
                if (dueChange is null && noteChange is null) issue = "no_changes";
                else changes = new(dueChange, noteChange);
            }
        }

        var row = new BulkRow(source.Get("Id"), current?.DocumentNumber, current?.TransactionDate, current?.Payee,
            null, null, null, issue is null ? "Eligible" : "Blocked", issue)
        {
            SourceRow = source.Number,
            Changes = changes
        };
        return new(row, changes is null ? null : current!.SyncToken);
    }

    public static string? EligibilityIssue(UpdateTransaction? current) =>
        current is null ? "not_found" : string.IsNullOrEmpty(current.SyncToken) ? "incomplete_transaction" : null;
}
