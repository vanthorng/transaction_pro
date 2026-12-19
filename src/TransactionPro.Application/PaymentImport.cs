using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public enum PaymentImportEntity { Payment, BillPayment }

public sealed record PaymentTarget(string PayeeId, string SyncToken, decimal? Balance, string? PayableAccountId);

public sealed record PaymentAllocation(string DocumentId, decimal Amount, PaymentTarget? Target, int SourceRow);

public sealed record PreparedPayment(string RefNumber, string DocumentId, string PayeeId, string AccountId, DateOnly Date,
    decimal Amount, string PrivateNote, PaymentTarget? Target, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PaymentAllocation[]? Allocations = null)
{
    public IReadOnlyList<PaymentAllocation> GetAllocations() =>
        Allocations ?? [new(DocumentId, Amount, Target, SourceRows.FirstOrDefault())];
}

public sealed record PaymentPreviewAllocation(string InvoiceId, decimal Amount, decimal? OpenBalance, int SourceRow);

public sealed record PaymentPreviewRow(string RefNumber, string? DocumentId, string PayeeId, string AccountId,
    DateOnly Date, decimal Amount, string PrivateNote, decimal? OpenBalance, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PaymentPreviewAllocation[]? Allocations = null);

public sealed record PaymentImportPreview(Guid JobId, int PreviewVersion, string Entity, string[] SheetNames, string[] Headers,
    IReadOnlyList<PaymentPreviewRow> Documents);

public interface IPaymentImportGateway
{
    Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct);
    Task<PaymentTarget?> ReadPaymentTargetAsync(string realmId, PaymentImportEntity entity, string id, CancellationToken ct);
    Task<bool> IsPaymentAccountEligibleAsync(string realmId, PaymentImportEntity entity, string id, CancellationToken ct);
    Task<bool> PaymentReferenceExistsAsync(string realmId, PaymentImportEntity entity, string payeeId, string reference, CancellationToken ct);
    Task<string> CreateRecordedPaymentAsync(string realmId, PaymentImportEntity entity, PreparedPayment payment, CancellationToken ct);
}

public interface IPaymentPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SavePaymentPreviewAsync(string operatorId, string realmId, PaymentImportEntity entity,
        string fileName, string fileSha256, IReadOnlyList<PreparedPayment> documents, CancellationToken ct);
}

public sealed class PreviewPaymentImports(ITabularReader reader, IPaymentImportGateway qbo, IPaymentPreviewStore store)
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public const int MaxRows = 100;

    internal static (IReadOnlySet<string> Supported, string[] Required) MappingSchema(PaymentImportEntity entity)
    {
        var (documentField, payeeField) = TargetFields(entity);
        string[] required = ["RefNumber", documentField, payeeField, "AccountId", "TxnDate", "Amount"];
        return (required.Append("PrivateNote").ToHashSet(StringComparer.OrdinalIgnoreCase), required);
    }

    private static (string Document, string Payee) TargetFields(PaymentImportEntity entity) =>
        entity == PaymentImportEntity.Payment ? ("InvoiceId", "CustomerId") : ("BillId", "VendorId");

    public async Task<PaymentImportPreview> ExecuteAsync(string operatorId, string realmId, PaymentImportEntity entity,
        string fileName, Stream file, string? sheetName, CancellationToken ct, string? mappingJson = null)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var hash = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        buffer.Position = 0;
        var tabular = reader.Read(buffer, fileName, sheetName, MaxRows);
        if (mappingJson is not null)
            tabular = ImportScheduleMapping.Apply(entity.ToString(), tabular, mappingJson);
        if (tabular.Rows.Count == 0) throw new InvalidDataException("The file contains no payment rows.");

        var receipt = entity == PaymentImportEntity.Payment;
        var (documentField, payeeField) = TargetFields(entity);
        var (supported, required) = MappingSchema(entity);
        var headers = tabular.Headers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!headers.IsSupersetOf(required) || !headers.IsSubsetOf(supported))
            throw new InvalidDataException($"Use {string.Join(", ", required)} and optional PrivateNote. Remove other columns.");

        var references = tabular.Rows.ToLookup(row => row.Get("RefNumber"), StringComparer.OrdinalIgnoreCase);
        var targets = tabular.Rows.ToLookup(row => row.Get(documentField), StringComparer.Ordinal);
        var singleCurrency = await qbo.IsSingleCurrencyAsync(realmId, ct);
        var accounts = new Dictionary<string, bool>(StringComparer.Ordinal);
        var documents = new List<PreparedPayment>();
        foreach (var referenceGroup in references)
        {
            var rows = referenceGroup.Select(row => row.Number).ToArray();
            var reference = referenceGroup.Key;
            var issues = new List<InvoiceIssue>();
            void Issue(string code, string message) => issues.Add(new(code, message, rows));
            string Header(string column)
            {
                if (!receipt) return referenceGroup.First().Get(column);
                var values = referenceGroup.Select(row => row.Get(column)).Where(value => value.Length != 0)
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (values.Length > 1) Issue("CONFLICTING_HEADER", $"{column} must agree across rows with the same RefNumber.");
                return values.FirstOrDefault() ?? "";
            }

            var payeeId = Header(payeeField);
            var accountId = Header("AccountId");
            var note = Header("PrivateNote");
            if (!receipt && rows.Length != 1) Issue("DUPLICATE_REFERENCE", "Use one row for each payment reference.");
            if (reference.Length is 0 or > 21 || reference.Any(char.IsControl) ||
                reference.Equals("AUTO_GENERATE", StringComparison.OrdinalIgnoreCase))
                Issue("INVALID_REFERENCE", "Use a fixed reference of 1 to 21 characters.");
            if (!IsId(payeeId) || !IsId(accountId))
                Issue("INVALID_ID", $"{payeeField} and AccountId must be numeric QuickBooks IDs.");
            if (!DateOnly.TryParseExact(Header("TxnDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                Issue("INVALID_DATE", "TxnDate must be YYYY-MM-DD or an XLSX date cell.");

            if (note.Length > 4000) Issue("NOTE_TOO_LONG", "PrivateNote may contain up to 4000 characters.");
            if (!singleCurrency) Issue("MULTICURRENCY_UNSUPPORTED", "Payment imports require a single-currency company.");
            var sharedFieldsValid = issues.Count == 0;
            var grouped = receipt && rows.Length > 1;
            var paymentRows = receipt ? referenceGroup : referenceGroup.Take(1);
            var allocations = paymentRows.Select(row =>
            {
                var documentId = row.Get(documentField);
                if (!IsId(documentId))
                    issues.Add(new("INVALID_ID", $"{documentField} must be a numeric QuickBooks ID.", [row.Number]));
                else if (targets[documentId].Skip(1).Any())
                    issues.Add(new("DUPLICATE_TARGET", "Include each invoice or bill only once per file.", [row.Number]));
                const NumberStyles amountStyle = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign;
                if (!decimal.TryParse(row.Get("Amount"), amountStyle, CultureInfo.InvariantCulture, out var amount) ||
                    amount <= 0 || (grouped && amount > decimal.MaxValue / (MaxRows + 1)) || decimal.Round(amount, 2) != amount)
                {
                    issues.Add(new("INVALID_AMOUNT", "Amount must be positive with no more than two decimal places.", [row.Number]));
                    if (grouped) amount = 0;
                }
                return new PaymentAllocation(documentId, amount, null, row.Number);
            }).ToArray();
            if (grouped ? sharedFieldsValid : issues.Count == 0)
            {
                for (var index = 0; index < allocations.Length; index++)
                {
                    var allocation = allocations[index];
                    if (issues.Any(issue => issue.Rows.Contains(allocation.SourceRow))) continue;
                    var target = await qbo.ReadPaymentTargetAsync(realmId, entity, allocation.DocumentId, ct);
                    allocations[index] = allocation with { Target = target };
                    (string Code, string Message)? problem = target switch
                    {
                        null => ("DOCUMENT_NOT_FOUND", $"The {documentField} was not found."),
                        { } when target.PayeeId != payeeId => ("PAYEE_MISMATCH", $"The document does not belong to {payeeField}."),
                        { } when string.IsNullOrEmpty(target.SyncToken) || target.Balance is null ||
                            (!receipt && string.IsNullOrEmpty(target.PayableAccountId)) =>
                            ("INCOMPLETE_DOCUMENT", "QuickBooks did not return the document version, balance, or required A/P account."),
                        { } when target.Balance < allocation.Amount => ("AMOUNT_EXCEEDS_BALANCE", "Amount exceeds the open balance."),
                        _ => null
                    };
                    if (problem is { } issue) issues.Add(new(issue.Code, issue.Message, [allocation.SourceRow]));
                }

                if (!accounts.TryGetValue(accountId, out var allowed))
                {
                    allowed = await qbo.IsPaymentAccountEligibleAsync(realmId, entity, accountId, ct);
                    accounts.Add(accountId, allowed);
                }
                if (!allowed) Issue("INVALID_ACCOUNT", receipt
                    ? "Choose an active bank or Undeposited Funds account." : "Choose an active bank account.");
                if (issues.Count == 0 && await qbo.PaymentReferenceExistsAsync(realmId, entity, payeeId, reference, ct))
                    Issue("DUPLICATE_PAYMENT", "The reference already exists in QuickBooks.");
            }

            var single = allocations.Length == 1 ? allocations[0] : null;
            documents.Add(new(reference, single?.DocumentId ?? "", payeeId, accountId, date, allocations.Sum(x => x.Amount),
                note, single?.Target, rows, issues, receipt ? allocations : null));
        }
        var saved = await store.SavePaymentPreviewAsync(operatorId, realmId, entity, Path.GetFileName(fileName), hash, documents, ct);
        return new(saved.JobId, saved.PreviewVersion, entity.ToString(), tabular.SheetNames, tabular.Headers,
            documents.Select(payment => new PaymentPreviewRow(payment.RefNumber,
                payment.Allocations is { Length: > 1 } ? null : payment.DocumentId, payment.PayeeId,
                payment.AccountId, payment.Date, payment.Amount, payment.PrivateNote, payment.Target?.Balance,
                payment.SourceRows, payment.Issues, payment.Allocations?.Select(line => new PaymentPreviewAllocation(
                    line.DocumentId, line.Amount, line.Target?.Balance, line.SourceRow)).ToArray())).ToArray());
    }

    private static bool IsId(string value) => value.Length is > 0 and <= 32 && value[0] != '0' && value.All(char.IsAsciiDigit);
}
