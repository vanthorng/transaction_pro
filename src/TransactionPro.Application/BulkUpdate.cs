using System.Globalization;
using System.Net.Mail;
using System.Text.Json.Serialization;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public sealed record UpdateRecord(string Id, string SyncToken, string? DocumentNumber = null, DateOnly? TransactionDate = null,
    string? Payee = null, DateOnly? DueDate = null, string? PrivateNote = null)
{
    public string? CustomerMemo { get; init; }
    public DateOnly? ExpirationDate { get; init; }
    public string? Name { get; init; }
    public bool? Active { get; init; }
    public string? Type { get; init; }
    public string? PrimaryEmail { get; init; }
    public string? PhoneNumber { get; init; }
    public string? Sku { get; init; }
    public string? SalesDescription { get; init; }
    public string? Description { get; init; }
    public string? ProtectionCode { get; init; }
}

public sealed record UpdateField<T>(T Before, T After);
public sealed record BulkUpdateChanges(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UpdateField<DateOnly?>? DueDate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] UpdateField<string?>? PrivateNote = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UpdateField<DateOnly?>? ExpirationDate { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UpdateField<string?>? CustomerMemo { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UpdateField<string?>? PrimaryEmail { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UpdateField<string?>? PhoneNumber { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UpdateField<string?>? Sku { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UpdateField<string?>? SalesDescription { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public UpdateField<string?>? Description { get; init; }
}

public interface IBulkUpdateGateway
{
    Task<IReadOnlyList<UpdateRecord>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct);
    Task UpdateAsync(string realmId, BulkEntity entity, string id, string syncToken, BulkUpdateChanges changes, CancellationToken ct);
}

public static class BulkUpdate
{
    public const string ConfirmationPhrase = "UPDATE";
    public const int MaxBytes = 10 * 1024 * 1024;
    private static readonly BulkUpdateChanges EmptyChanges = new();

    public static string[] ReadIds(TabularDocument document, BulkEntity entity)
    {
        string[] fields = entity switch
        {
            BulkEntity.Invoice or BulkEntity.Bill => ["DueDate", "PrivateNote"],
            BulkEntity.SalesReceipt or BulkEntity.CreditMemo or BulkEntity.RefundReceipt => ["PrivateNote", "CustomerMemo"],
            BulkEntity.Estimate => ["PrivateNote", "CustomerMemo", "ExpirationDate"],
            BulkEntity.PurchaseOrder or BulkEntity.Payment or BulkEntity.BillPayment or BulkEntity.VendorCredit or BulkEntity.Transfer => ["PrivateNote"],
            BulkEntity.Customer or BulkEntity.Vendor => ["PrimaryEmail", "PhoneNumber"],
            BulkEntity.Item => ["SKU", "SalesDescription"],
            BulkEntity.Account => ["Description"],
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
        var headers = document.Headers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!headers.IsSubsetOf(fields.Append("Id")) || !headers.Contains("Id") || headers.Count < 2)
            throw new InvalidDataException($"For {entity}, use Id and at least one supported update column ({string.Join(", ", fields)}). Remove other columns.");

        var ids = document.Rows.Select(row => row.Get("Id")).ToArray();
        if (!BulkAction.TryValidateIds(ids))
            throw new InvalidDataException("Provide 1 to 25 rows with unique numeric QuickBooks IDs.");
        return ids;
    }

    public static BulkCandidate Preview(SourceRow source, BulkEntity entity, UpdateRecord? current)
    {
        var issue = EligibilityIssue(entity, current);
        BulkUpdateChanges? changes = null;
        if (issue is null)
        {
            (changes, issue) = entity switch
            {
                BulkEntity.Invoice or BulkEntity.Bill => PreviewTransaction(source, current!),
                BulkEntity.SalesReceipt or BulkEntity.CreditMemo or BulkEntity.RefundReceipt => PreviewSalesDocument(source, current!),
                BulkEntity.Estimate => PreviewEstimate(source, current!),
                BulkEntity.PurchaseOrder or BulkEntity.Payment or BulkEntity.BillPayment or BulkEntity.VendorCredit => PreviewPrivateNote(source, current!),
                BulkEntity.Transfer => PreviewTransfer(source, current!),
                BulkEntity.Customer or BulkEntity.Vendor => PreviewContact(source, current!),
                BulkEntity.Item => PreviewItem(source, current!),
                BulkEntity.Account => PreviewAccount(source, current!),
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            };
            if (changes == EmptyChanges)
            {
                changes = null;
                issue = "no_changes";
            }
        }

        var row = new BulkRow(source.Get("Id"), current?.DocumentNumber, current?.TransactionDate, current?.Payee,
            null, null, null, issue is null ? "Eligible" : "Blocked", issue)
        {
            SourceRow = source.Number,
            Name = current?.Name,
            Type = current?.Type,
            Active = current?.Active,
            Changes = changes
        };
        return new(row, changes is null ? null : current!.SyncToken);
    }

    public static string? EligibilityIssue(BulkEntity entity, UpdateRecord? current)
    {
        if (current is null) return "not_found";
        if (string.IsNullOrEmpty(current.SyncToken))
            return BulkAction.IsDelete(entity) ? "incomplete_transaction" : "incomplete_record";
        return current.ProtectionCode;
    }

    private static (BulkUpdateChanges?, string?) PreviewTransaction(SourceRow source, UpdateRecord current)
    {
        var due = source.Get("DueDate");
        UpdateField<DateOnly?>? dueChange = null;
        if (due.Length > 0)
        {
            if (!DateOnly.TryParseExact(due, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return (null, "invalid_due_date");
            if (current.DueDate != parsed) dueChange = new(current.DueDate, parsed);
        }

        var note = source.Get("PrivateNote");
        if (note.Length > 4000) return (null, "private_note_too_long");
        return (new(dueChange, Change(current.PrivateNote, note)), null);
    }

    private static (BulkUpdateChanges?, string?) PreviewSalesDocument(SourceRow source, UpdateRecord current)
    {
        var note = source.Get("PrivateNote");
        if (note.Length > 4000) return (null, "private_note_too_long");
        var memo = source.Get("CustomerMemo");
        if (memo.Length > 1000) return (null, "customer_memo_too_long");
        return (new BulkUpdateChanges(PrivateNote: Change(current.PrivateNote, note))
        {
            CustomerMemo = Change(current.CustomerMemo, memo)
        }, null);
    }

    private static (BulkUpdateChanges?, string?) PreviewEstimate(SourceRow source, UpdateRecord current)
    {
        var (changes, issue) = PreviewSalesDocument(source, current);
        if (issue is not null) return (null, issue);

        var expiration = source.Get("ExpirationDate");
        if (expiration.Length == 0) return (changes, null);
        if (!DateOnly.TryParseExact(expiration, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            current.TransactionDate is { } transactionDate && date < transactionDate)
            return (null, "invalid_expiration_date");
        if (current.TransactionDate is null) return (null, "incomplete_transaction");
        if (date == current.ExpirationDate) return (changes, null);
        return (changes! with { ExpirationDate = new(current.ExpirationDate, date) }, null);
    }

    private static (BulkUpdateChanges?, string?) PreviewPrivateNote(SourceRow source, UpdateRecord current)
    {
        var note = source.Get("PrivateNote");
        if (note.Length > 4000) return (null, "private_note_too_long");
        return (new BulkUpdateChanges(PrivateNote: Change(current.PrivateNote, note)), null);
    }

    private static (BulkUpdateChanges?, string?) PreviewTransfer(SourceRow source, UpdateRecord current)
    {
        var note = source.Get("PrivateNote");
        if (note.Length == 0) return (EmptyChanges, null);

        var existingPrefix = TransferReferencePrefix(current.PrivateNote);
        var suppliedPrefix = TransferReferencePrefix(note);
        if (suppliedPrefix is not null && suppliedPrefix != existingPrefix)
            return (null, "transfer_reference_change");
        if (existingPrefix is not null && suppliedPrefix is null)
            note = existingPrefix + " " + note;
        if (note.Length > 4000) return (null, "private_note_too_long");
        return (new BulkUpdateChanges(PrivateNote: Change(current.PrivateNote, note)), null);
    }

    private static string? TransferReferencePrefix(string? note)
    {
        const int referenceStart = 5; // "[Ref "
        if (note is null || !note.StartsWith("[Ref ", StringComparison.OrdinalIgnoreCase)) return null;
        var end = note.IndexOf(']', referenceStart);
        return end > referenceStart && end <= referenceStart + 21 && (end == note.Length - 1 || note[end + 1] == ' ')
            ? note[..(end + 1)] : null;
    }

    private static (BulkUpdateChanges?, string?) PreviewContact(SourceRow source, UpdateRecord current)
    {
        var email = source.Get("PrimaryEmail");
        if (email.Length > 0 && (email.Length > 100 || !MailAddress.TryCreate(email, out var address) ||
                address.Address != email || !address.Host.Contains('.')))
            return (null, "invalid_primary_email");
        var phone = source.Get("PhoneNumber");
        if (phone.Length > 0 && (phone.Length > 21 || !phone.Any(char.IsAsciiDigit) || phone.Any(char.IsControl)))
            return (null, "invalid_phone_number");

        return (new BulkUpdateChanges { PrimaryEmail = Change(current.PrimaryEmail, email), PhoneNumber = Change(current.PhoneNumber, phone) }, null);
    }

    private static (BulkUpdateChanges?, string?) PreviewItem(SourceRow source, UpdateRecord current)
    {
        var sku = source.Get("SKU");
        if (sku.Length > 100 || sku.Any(char.IsControl)) return (null, "invalid_sku");
        var description = source.Get("SalesDescription");
        if (description.Length > 4000) return (null, "sales_description_too_long");
        return (new BulkUpdateChanges { Sku = Change(current.Sku, sku), SalesDescription = Change(current.SalesDescription, description) }, null);
    }

    private static (BulkUpdateChanges?, string?) PreviewAccount(SourceRow source, UpdateRecord current)
    {
        var description = source.Get("Description");
        if (description.Length > 100) return (null, "description_too_long");
        return (new BulkUpdateChanges { Description = Change(current.Description, description) }, null);
    }

    private static UpdateField<string?>? Change(string? before, string after) =>
        after.Length > 0 && before != after ? new(before, after) : null;
}
