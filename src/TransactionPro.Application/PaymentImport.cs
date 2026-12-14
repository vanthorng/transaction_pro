using System.Globalization;
using System.Security.Cryptography;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public enum PaymentImportEntity { Payment, BillPayment }

public sealed record PaymentTarget(string PayeeId, string SyncToken, decimal? Balance, string? PayableAccountId);

public sealed record PreparedPayment(string RefNumber, string DocumentId, string PayeeId, string AccountId, DateOnly Date,
    decimal Amount, string PrivateNote, PaymentTarget? Target, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues);

public sealed record PaymentPreviewRow(string RefNumber, string DocumentId, string PayeeId, string AccountId,
    DateOnly Date, decimal Amount, string PrivateNote, decimal? OpenBalance, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues);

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
            var source = referenceGroup.First();
            var rows = referenceGroup.Select(row => row.Number).ToArray();
            var reference = referenceGroup.Key;
            var documentId = source.Get(documentField);
            var payeeId = source.Get(payeeField);
            var accountId = source.Get("AccountId");
            var note = source.Get("PrivateNote");
            var issues = new List<InvoiceIssue>();
            void Issue(string code, string message) => issues.Add(new(code, message, rows));

            if (rows.Length != 1) Issue("DUPLICATE_REFERENCE", "Use one row for each payment reference.");
            if (reference.Length is 0 or > 21 || reference.Any(char.IsControl) ||
                reference.Equals("AUTO_GENERATE", StringComparison.OrdinalIgnoreCase))
                Issue("INVALID_REFERENCE", "Use a fixed reference of 1 to 21 characters.");
            if (targets[documentId].Count() > 1) Issue("DUPLICATE_TARGET", "Include each invoice or bill only once per file.");
            if (!IsId(documentId) || !IsId(payeeId) || !IsId(accountId))
                Issue("INVALID_ID", $"{documentField}, {payeeField}, and AccountId must be numeric QuickBooks IDs.");
            if (!DateOnly.TryParseExact(source.Get("TxnDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                Issue("INVALID_DATE", "TxnDate must be YYYY-MM-DD or an XLSX date cell.");
            const NumberStyles amountStyle = NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign;
            if (!decimal.TryParse(source.Get("Amount"), amountStyle, CultureInfo.InvariantCulture, out var amount) ||
                amount <= 0 || decimal.Round(amount, 2) != amount)
                Issue("INVALID_AMOUNT", "Amount must be positive with no more than two decimal places.");
            if (note.Length > 4000) Issue("NOTE_TOO_LONG", "PrivateNote may contain up to 4000 characters.");
            if (!singleCurrency) Issue("MULTICURRENCY_UNSUPPORTED", "Payment imports require a single-currency company.");

            PaymentTarget? target = null;
            if (issues.Count == 0)
            {
                target = await qbo.ReadPaymentTargetAsync(realmId, entity, documentId, ct);
                if (target is null) Issue("DOCUMENT_NOT_FOUND", $"The {documentField} was not found.");
                else if (target.PayeeId != payeeId) Issue("PAYEE_MISMATCH", $"The document does not belong to {payeeField}.");
                else if (string.IsNullOrEmpty(target.SyncToken) || target.Balance is null ||
                    (!receipt && string.IsNullOrEmpty(target.PayableAccountId)))
                    Issue("INCOMPLETE_DOCUMENT", "QuickBooks did not return the document version, balance, or required A/P account.");
                else if (target.Balance < amount) Issue("AMOUNT_EXCEEDS_BALANCE", "Amount exceeds the open balance.");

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

            documents.Add(new(reference, documentId, payeeId, accountId, date, amount, note, target, rows, issues));
        }
        var saved = await store.SavePaymentPreviewAsync(operatorId, realmId, entity, Path.GetFileName(fileName), hash, documents, ct);
        return new(saved.JobId, saved.PreviewVersion, entity.ToString(), tabular.SheetNames, tabular.Headers,
            documents.Select(payment => new PaymentPreviewRow(payment.RefNumber, payment.DocumentId, payment.PayeeId,
                payment.AccountId, payment.Date, payment.Amount, payment.PrivateNote, payment.Target?.Balance,
                payment.SourceRows, payment.Issues)).ToArray());
    }

    private static bool IsId(string value) => value.Length is > 0 and <= 32 && value[0] != '0' && value.All(char.IsAsciiDigit);
}
