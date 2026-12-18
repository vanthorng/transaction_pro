using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public enum SalesDocumentEntity { SalesReceipt, CreditMemo, Estimate, RefundReceipt }

public sealed record PreparedSalesDocument(string RefNumber, string CustomerId, DateOnly Date, Region Region,
    IReadOnlyList<PreparedLine> Lines, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues, string AmountsInclTax,
    string? DepositAccountId, string PrivateNote, DateOnly? ExpirationDate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PaymentRefNumber = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RefundAccountName = null)
{
    public PreparedInvoice SalesLines() => new(RefNumber, CustomerId, Date, Region, Lines, SourceRows, Issues, AmountsInclTax);
}

public sealed record SalesImportPreferences(bool CustomNumbersEnabled, bool? AutoApplyCredit, bool MulticurrencyEnabled = false)
{
    public (string Code, string Message)? BlockReason(SalesDocumentEntity entity)
    {
        if (MulticurrencyEnabled)
            return ("MULTICURRENCY_UNSUPPORTED", "This importer supports single-currency companies.");
        if (!CustomNumbersEnabled)
            return ("CUSTOM_NUMBERS_REQUIRED", "Enable custom transaction numbers in QuickBooks to preserve RefNumber and prevent duplicates.");
        if (entity == SalesDocumentEntity.CreditMemo && AutoApplyCredit != false)
            return ("CREDIT_AUTO_APPLY", "QuickBooks must report that Automatically apply credits is turned off before importing credit memos.");
        return null;
    }
}

public interface ISalesDocumentGateway
{
    Task<SalesImportPreferences> ReadSalesImportPreferencesAsync(string realmId, CancellationToken ct);
    Task<string?> FindSalesDocumentIdAsync(string realmId, SalesDocumentEntity entity, string refNumber, CancellationToken ct);
    Task<string?> FindDepositAccountIdAsync(string realmId, string account, CancellationToken ct);
    Task<string> CreateSalesDocumentAsync(string realmId, SalesDocumentEntity entity, PreparedSalesDocument document, CancellationToken ct);
}

public interface ISalesDocumentPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SaveSalesPreviewAsync(string operatorId, string realmId, Region region,
        SalesDocumentEntity entity, string fileName, string fileSha256, IReadOnlyList<PreparedSalesDocument> documents, CancellationToken ct);
}

public sealed record SalesDocumentPreview(Guid JobId, int PreviewVersion, string Entity, string[] SheetNames, string[] Headers,
    IReadOnlyList<PreparedSalesDocument> Documents);

public sealed class PreviewSalesDocuments(ITabularReader reader, IQboGateway qbo, ISalesDocumentGateway gateway,
    ISalesDocumentPreviewStore store)
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public const int MaxRows = 5_000;
    public const int MaxDocuments = 500;
    internal static readonly string[] RequiredFields = ["RefNumber", "Customer", "TxnDate", "LineItem"];
    private static readonly IReadOnlySet<string> CreditMemoFields =
        new HashSet<string>(InvoiceMap.SupportedFields.Append("PrivateNote"), StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlySet<string> SalesReceiptFields =
        new HashSet<string>(CreditMemoFields.Append("DepositToAccount"), StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlySet<string> RefundReceiptFields =
        new HashSet<string>(SalesReceiptFields.Append("PaymentRefNumber"), StringComparer.OrdinalIgnoreCase);
    internal static readonly string[] RequiredRefundFields = [.. RequiredFields, "DepositToAccount", "PaymentRefNumber"];

    private static readonly IReadOnlySet<string> EstimateFields =
        new HashSet<string>(CreditMemoFields.Append("ExpirationDate"), StringComparer.OrdinalIgnoreCase);

    internal static IReadOnlySet<string> SupportedFields(SalesDocumentEntity entity) => entity switch
    {
        SalesDocumentEntity.SalesReceipt => SalesReceiptFields,
        SalesDocumentEntity.CreditMemo => CreditMemoFields,
        SalesDocumentEntity.Estimate => EstimateFields,
        SalesDocumentEntity.RefundReceipt => RefundReceiptFields,
        _ => throw new ArgumentOutOfRangeException(nameof(entity))
    };

    public async Task<SalesDocumentPreview> ExecuteAsync(string operatorId, string realmId, Region region,
        SalesDocumentEntity entity, string fileName, Stream file, string? sheetName, CancellationToken ct, string? mappingJson = null)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var hash = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        buffer.Position = 0;
        var tabular = reader.Read(buffer, fileName, sheetName, MaxRows);
        if (mappingJson is not null)
            tabular = ImportScheduleMapping.Apply(entity.ToString(), tabular, mappingJson);
        ValidateLayout(tabular, entity);
        var rowsByRef = tabular.Rows.ToLookup(row => row.Get("RefNumber"), StringComparer.OrdinalIgnoreCase);
        if (rowsByRef.Count > MaxDocuments) throw new InvalidDataException($"Upload up to {MaxDocuments} documents per file.");

        IReadOnlyList<InvoiceCandidate> candidates;
        try { candidates = InvoiceNormalizer.Normalize(rowsByRef.SelectMany(FillSharedHeaders), region); }
        catch (OverflowException) { throw new InvalidDataException("A line quantity or price is too large."); }

        var country = (await qbo.GetCountryAsync(realmId, ct))?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(country)) throw new InvalidDataException("Could not determine the QuickBooks company country.");
        if (country == "USA") country = "US";
        var preferences = await gateway.ReadSalesImportPreferencesAsync(realmId, ct);
        var depositAccounts = new Dictionary<string, (string? Id, string? Code)>(StringComparer.OrdinalIgnoreCase);
        var documents = new List<PreparedSalesDocument>();
        foreach (var candidate in candidates)
        {
            var rows = rowsByRef[candidate.RefNumber];
            var issues = candidate.Issues.ToList();
            var note = Header(rows, "PrivateNote", candidate, issues);
            var depositAccount = Header(rows, "DepositToAccount", candidate, issues);
            var refund = entity == SalesDocumentEntity.RefundReceipt;
            var paymentReference = refund ? Header(rows, "PaymentRefNumber", candidate, issues) : null;
            if (refund && depositAccount.Length == 0)
                issues.Add(new("DEPOSIT_ACCOUNT_REQUIRED", "Name the account used to fund the recorded refund.", candidate.SourceRows));
            if (paymentReference is not null && (paymentReference.Length is 0 or > 100 || paymentReference.Any(char.IsControl)))
                issues.Add(new("PAYMENT_REFERENCE_INVALID", "Supply a payment reference of 1 to 100 characters.", candidate.SourceRows));
            DateOnly? expirationDate = null;
            if (entity == SalesDocumentEntity.Estimate)
            {
                var expiration = Header(rows, "ExpirationDate", candidate, issues);
                if (expiration.Length > 0)
                {
                    if (!DateOnly.TryParseExact(expiration, ["yyyy-MM-dd", "M/d/yyyy"], CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var parsed) || parsed < candidate.Date)
                        issues.Add(new("EXPIRATION_DATE_INVALID", "ExpirationDate must be a valid date on or after TxnDate.", candidate.SourceRows));
                    else
                        expirationDate = parsed;
                }
            }
            if (preferences.BlockReason(entity) is { } restriction)
                issues.Add(new(restriction.Code, restriction.Message, candidate.SourceRows));
            if (candidate.RefNumber.Length > 21 || candidate.RefNumber.Any(char.IsControl) ||
                candidate.RefNumber.Equals("AUTO_GENERATE", StringComparison.OrdinalIgnoreCase))
                issues.Add(new("REF_INVALID", "Use a fixed RefNumber of at most 21 characters.", candidate.SourceRows));
            if (region == Region.NonUS && candidate.AmountsInclTax.Length == 0 && candidate.Lines.Any(line => line.TaxCode.Length > 0))
                issues.Add(new("TAX_MODE_REQUIRED", "Set AmountsInclTax when using LineTaxCode.", candidate.SourceRows));
            if (note.Length > 4000) issues.Add(new("PRIVATE_NOTE_TOO_LONG", "PrivateNote exceeds 4000 characters.", candidate.SourceRows));
            if (!candidate.Lines.Any(line => line.Amount > 0))
                issues.Add(new("POSITIVE_TOTAL_REQUIRED", "Include at least one positive line amount. Credit memos also use positive amounts.", candidate.SourceRows));
            foreach (var row in rows)
            {
                if (row.Get("LineQty").Length > 0 &&
                    (!decimal.TryParse(row.Get("LineQty"), NumberStyles.Number,
                        CultureInfo.InvariantCulture, out var qty) || qty <= 0 ||
                     !decimal.TryParse(row.Get("LineUnitPrice"), NumberStyles.Number,
                        CultureInfo.InvariantCulture, out var rate) || rate < 0))
                    issues.Add(new("LINE_QUANTITY_OR_PRICE_INVALID", "Use a positive quantity and a nonnegative unit price.", [row.Number]));
            }

            string? accountId = null;
            if (depositAccount.Length > 0 && !issues.Any(x => x.Severity == IssueSeverity.Error))
            {
                if (!depositAccounts.TryGetValue(depositAccount, out var account))
                {
                    try
                    {
                        var id = await gateway.FindDepositAccountIdAsync(realmId, depositAccount, ct);
                        account = (id, id is null ? "DEPOSIT_ACCOUNT_INVALID" : null);
                    }
                    catch (AmbiguousReferenceException) { account = (null, "DEPOSIT_ACCOUNT_AMBIGUOUS"); }
                    depositAccounts.Add(depositAccount, account);
                }
                accountId = account.Id;
                if (account.Code is { } code)
                    issues.Add(new(code, "Use a unique active Bank or Other Current Asset account name.", candidate.SourceRows));
            }

            PreparedInvoice prepared;
            if (issues.Any(x => x.Severity == IssueSeverity.Error))
            {
                prepared = new(candidate.RefNumber, "", candidate.Date, region, [], candidate.SourceRows, issues, candidate.AmountsInclTax);
            }
            else
            {
                prepared = await InvoicePreflight.CheckAsync(realmId, candidate with { Issues = issues }, qbo, country,
                    entity.ToString(), (realm, reference, token) => gateway.FindSalesDocumentIdAsync(realm, entity, reference, token), ct);
            }
            documents.Add(new(prepared.RefNumber, prepared.CustomerId, prepared.Date, prepared.Region, prepared.Lines,
                prepared.SourceRows, prepared.Issues, prepared.AmountsInclTax, accountId, note, expirationDate,
                paymentReference, refund ? depositAccount : null));
        }

        var saved = await store.SaveSalesPreviewAsync(operatorId, realmId, region, entity, Path.GetFileName(fileName), hash, documents, ct);
        return new(saved.JobId, saved.PreviewVersion, entity.ToString(), tabular.SheetNames, tabular.Headers, documents);
    }

    private static IEnumerable<SourceRow> FillSharedHeaders(IGrouping<string, SourceRow> rows)
    {
        var fields = new[] { "Customer", "TxnDate", "AmountsInclTax" };
        var defaults = fields.ToDictionary(field => field,
            field => rows.Select(row => row.Get(field)).FirstOrDefault(value => value.Length > 0) ?? "");
        foreach (var row in rows)
        {
            var values = new Dictionary<string, string>(row.Values, StringComparer.OrdinalIgnoreCase);
            foreach (var field in fields)
                if (row.Get(field).Length == 0) values[field] = defaults[field];
            yield return row with { Values = values };
        }
    }

    private static string Header(IEnumerable<SourceRow> rows, string field, InvoiceCandidate candidate, List<InvoiceIssue> issues)
    {
        var values = rows.Select(row => row.Get(field)).Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (values.Length > 1)
            issues.Add(new("HEADER_CONFLICT", $"{field} differs within RefNumber {candidate.RefNumber}.", candidate.SourceRows));
        return values.FirstOrDefault() ?? "";
    }

    private static void ValidateLayout(TabularDocument document, SalesDocumentEntity entity)
    {
        if (document.Rows.Count == 0) throw new InvalidDataException("The file contains no data rows.");
        var headers = document.Headers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var required in entity == SalesDocumentEntity.RefundReceipt ? RequiredRefundFields : RequiredFields)
            if (!headers.Contains(required)) throw new InvalidDataException($"Missing required column {required}.");
        var supported = SupportedFields(entity);
        var unsupported = headers.Where(name => !supported.Contains(name))
            .Where(name => document.Rows.Any(row => row.Get(name).Length > 0)).ToArray();
        if (unsupported.Length > 0)
            throw new InvalidDataException($"Remove unsupported populated columns: {string.Join(", ", unsupported)}.");
    }
}
