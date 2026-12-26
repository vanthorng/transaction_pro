using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public enum PaymentImportEntity { Payment, BillPayment }

[JsonConverter(typeof(JsonStringEnumConverter<BillPaymentPayType>))]
public enum BillPaymentPayType { Check, CreditCard }

public sealed record PaymentTarget(string PayeeId, string SyncToken, decimal? Balance, string? PayableAccountId);

public sealed record VendorCreditTarget(string VendorId, string SyncToken, decimal? Balance, string? PayableAccountId, DateOnly? Date);
public sealed record VendorCreditApplication(string Id, decimal Amount, VendorCreditTarget? Target = null);

public sealed record CreditMemoTarget(string CustomerId, string SyncToken, decimal? RemainingCredit, DateOnly? Date);
public sealed record CreditMemoApplication(string Id, decimal Amount, CreditMemoTarget? Target = null);

public sealed record PaymentAllocation(string DocumentId, decimal Amount, PaymentTarget? Target, int SourceRow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VendorCreditApplication? Credit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CreditMemoApplication? CreditMemo = null);

public sealed record PreparedPayment(string RefNumber, string DocumentId, string PayeeId, string AccountId, DateOnly Date,
    decimal Amount, string PrivateNote, PaymentTarget? Target, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PaymentAllocation[]? Allocations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VendorCreditApplication? Credit = null,
    BillPaymentPayType PayType = BillPaymentPayType.Check)
{
    public bool HasVendorCredits() => Credit is not null || Allocations?.Any(line => line.Credit is not null) == true;

    public IEnumerable<VendorCreditApplication> GetCredits() =>
        GetAllocations().Select(line => line.Credit).OfType<VendorCreditApplication>();

    public string? GetPayableAccountId() => GetAllocations()[0].Target?.PayableAccountId;

    public decimal GetFundedAmount() => Amount - GetCredits().Sum(credit => credit.Amount);

    public bool HasCreditMemos() => Allocations?.Any(line => line.CreditMemo is not null) == true;

    public IEnumerable<CreditMemoApplication> GetCreditMemos() =>
        GetAllocations().Select(line => line.CreditMemo).OfType<CreditMemoApplication>();

    public decimal GetReceivedAmount() => Amount - GetCreditMemos().Sum(credit => credit.Amount);

    public decimal GetCheckAmount() => GetFundedAmount();

    public IReadOnlyList<PaymentAllocation> GetAllocations() =>
        Allocations ?? [new(DocumentId, Amount, Target, SourceRows.FirstOrDefault(), Credit)];
}

public sealed record PaymentPreviewAllocation(string InvoiceId, decimal Amount, decimal? OpenBalance, int SourceRow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CreditMemoId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? CreditAmount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? AvailableCredit = null);

public sealed record BillPaymentPreviewAllocation(string BillId, decimal Amount, decimal? OpenBalance, int SourceRow,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VendorCreditId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? CreditAmount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? AvailableCredit);

public sealed record PaymentPreviewRow(string RefNumber, string? DocumentId, string PayeeId, string AccountId,
    DateOnly Date, decimal Amount, string PrivateNote, decimal? OpenBalance, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PaymentPreviewAllocation[]? Allocations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VendorCreditId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? CreditAmount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? CheckAmount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? AvailableCredit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PayType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? FundedAmount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BillPaymentPreviewAllocation[]? BillAllocations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ReceivedAmount = null);

public sealed record PaymentImportPreview(Guid JobId, int PreviewVersion, string Entity, string[] SheetNames, string[] Headers,
    IReadOnlyList<PaymentPreviewRow> Documents);

public interface IPaymentImportGateway
{
    Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct);
    Task<PaymentTarget?> ReadPaymentTargetAsync(string realmId, PaymentImportEntity entity, string id,
        bool requireSourcePayableAccount, CancellationToken ct);
    Task<VendorCreditTarget?> ReadVendorCreditTargetAsync(string realmId, string id, CancellationToken ct);
    Task<CreditMemoTarget?> ReadCreditMemoTargetAsync(string realmId, string id, CancellationToken ct);
    Task<bool> IsPaymentAccountEligibleAsync(string realmId, PaymentImportEntity entity, string id, BillPaymentPayType payType, CancellationToken ct);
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
        var fields = required.Append("PrivateNote");
        fields = entity == PaymentImportEntity.BillPayment
            ? fields.Concat(["VendorCreditId", "CreditAmount", "PayType"])
            : fields.Concat(["CreditMemoId", "CreditAmount"]);
        return (fields.ToHashSet(StringComparer.OrdinalIgnoreCase), required);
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
            throw new InvalidDataException($"Use {string.Join(", ", required)} and optionally {string.Join(", ", supported.Except(required))}. Remove other columns.");

        var references = tabular.Rows.ToLookup(row => row.Get("RefNumber"), StringComparer.OrdinalIgnoreCase);
        var targets = tabular.Rows.ToLookup(row => row.Get(documentField), StringComparer.Ordinal);
        var creditField = receipt ? "CreditMemoId" : "VendorCreditId";
        var credits = tabular.Rows.ToLookup(row => row.Get(creditField), StringComparer.Ordinal);
        var singleCurrency = await qbo.IsSingleCurrencyAsync(realmId, ct);
        var accounts = new Dictionary<(string AccountId, BillPaymentPayType PayType), bool>();
        var documents = new List<PreparedPayment>();
        foreach (var referenceGroup in references)
        {
            var rows = referenceGroup.Select(row => row.Number).ToArray();
            var reference = referenceGroup.Key;
            var issues = new List<InvoiceIssue>();
            void Issue(string code, string message) => issues.Add(new(code, message, rows));
            string Header(string column)
            {
                var comparer = column == "PayType" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                var values = referenceGroup.Select(row => row.Get(column)).Where(value => value.Length != 0)
                    .Distinct(comparer).ToArray();
                if (values.Length > 1) Issue("CONFLICTING_HEADER", $"{column} must agree across rows with the same RefNumber.");
                return values.FirstOrDefault() ?? "";
            }

            var payeeId = Header(payeeField);
            var accountId = Header("AccountId");
            var note = Header("PrivateNote");
            var payType = BillPaymentPayType.Check;
            if (!receipt)
            {
                var funding = Header("PayType");
                switch (funding.ToUpperInvariant())
                {
                    case "": case "CHECK": break;
                    case "CREDITCARD": payType = BillPaymentPayType.CreditCard; break;
                    default: Issue("INVALID_PAY_TYPE", "PayType must be Check or CreditCard."); break;
                }
            }
            if (reference.Length is 0 or > 21 || reference.Any(char.IsControl) ||
                reference.Equals("AUTO_GENERATE", StringComparison.OrdinalIgnoreCase))
                Issue("INVALID_REFERENCE", "Use a fixed reference of 1 to 21 characters.");
            if (!IsId(payeeId) || (!(receipt && accountId.Length == 0) && !IsId(accountId)))
                Issue("INVALID_ID", $"{payeeField} and AccountId must be numeric QuickBooks IDs.");
            if (!DateOnly.TryParseExact(Header("TxnDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                Issue("INVALID_DATE", "TxnDate must be YYYY-MM-DD or an XLSX date cell.");

            if (note.Length > 4000) Issue("NOTE_TOO_LONG", "PrivateNote may contain up to 4000 characters.");
            if (!singleCurrency) Issue("MULTICURRENCY_UNSUPPORTED", "Payment imports require a single-currency company.");
            var sharedFieldsValid = issues.Count == 0;
            var grouped = rows.Length > 1;
            var allocations = referenceGroup.Select(row =>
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
                var credit = ParseCredit(row, creditField, credits, amount, receipt, issues);
                return new PaymentAllocation(documentId, amount, null, row.Number,
                    !receipt && credit is { } vendor ? new(vendor.Id, vendor.Amount) : null,
                    receipt && credit is { } memo ? new(memo.Id, memo.Amount) : null);
            }).ToArray();
            var total = allocations.Sum(line => line.Amount);
            var memoTotal = allocations.Sum(line => line.CreditMemo?.Amount ?? 0m);
            if (receipt && accountId.Length == 0 && (memoTotal == 0m || total != memoTotal))
            {
                Issue("INVALID_ID", "AccountId is required unless Credit Memos cover the full allocation.");
                sharedFieldsValid = false;
            }
            var hasCredit = allocations.Any(line => line.Credit is not null);
            if (grouped ? sharedFieldsValid : issues.Count == 0)
            {
                string? payableAccount = null;
                for (var index = 0; index < allocations.Length; index++)
                {
                    var allocation = allocations[index];
                    if (issues.Any(issue => issue.Rows.Contains(allocation.SourceRow))) continue;
                    var target = await qbo.ReadPaymentTargetAsync(realmId, entity, allocation.DocumentId,
                        requireSourcePayableAccount: hasCredit, ct);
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
                    if (target?.PayableAccountId is { Length: > 0 } account)
                    {
                        payableAccount ??= account;
                        if (!receipt && account != payableAccount)
                            issues.Add(new("AP_ACCOUNT_MISMATCH", "All bills in a payment must use the same A/P account.", [allocation.SourceRow]));
                    }

                    if (allocation.CreditMemo is { } memo)
                    {
                        var memoTarget = await qbo.ReadCreditMemoTargetAsync(realmId, memo.Id, ct);
                        allocations[index] = allocations[index] with { CreditMemo = memo with { Target = memoTarget } };
                        if (ValidateCreditMemo(memo, memoTarget, payeeId, date) is { } invalidMemo)
                            issues.Add(new(invalidMemo.Code, invalidMemo.Message, [allocation.SourceRow]));
                    }

                    if (allocation.Credit is not { } credit) continue;
                    var creditTarget = await qbo.ReadVendorCreditTargetAsync(realmId, credit.Id, ct);
                    allocations[index] = allocations[index] with { Credit = credit with { Target = creditTarget } };
                    var creditProblem = ValidateCredit(credit, creditTarget, payeeId, target?.PayableAccountId, date);
                    if (creditProblem is { } invalidCredit)
                        issues.Add(new(invalidCredit.Code, invalidCredit.Message, [allocation.SourceRow]));
                }

                if (accountId.Length > 0)
                {
                    if (!accounts.TryGetValue((accountId, payType), out var allowed))
                    {
                        allowed = await qbo.IsPaymentAccountEligibleAsync(realmId, entity, accountId, payType, ct);
                        accounts.Add((accountId, payType), allowed);
                    }
                    if (!allowed) Issue("INVALID_ACCOUNT", receipt
                        ? "Choose an active bank or Undeposited Funds account."
                        : payType == BillPaymentPayType.CreditCard ? "Choose an active credit card account." : "Choose an active bank account.");
                }
                if (issues.Count == 0 && await qbo.PaymentReferenceExistsAsync(realmId, entity, payeeId, reference, ct))
                    Issue("DUPLICATE_PAYMENT", "The reference already exists in QuickBooks.");
            }

            var single = allocations.Length == 1 ? allocations[0] : null;
            documents.Add(new(reference, single?.DocumentId ?? "", payeeId, accountId, date, total,
                note, single?.Target, rows, issues, receipt || grouped ? allocations : null, single?.Credit, payType));
        }
        var saved = await store.SavePaymentPreviewAsync(operatorId, realmId, entity, Path.GetFileName(fileName), hash, documents, ct);
        return new(saved.JobId, saved.PreviewVersion, entity.ToString(), tabular.SheetNames, tabular.Headers,
            documents.Select(payment => new PaymentPreviewRow(payment.RefNumber,
                payment.Allocations is { Length: > 1 } ? null : payment.DocumentId, payment.PayeeId,
                payment.AccountId, payment.Date, payment.Amount, payment.PrivateNote, payment.Target?.Balance,
                payment.SourceRows, payment.Issues, receipt ? payment.GetAllocations().Select(line => new PaymentPreviewAllocation(
                    line.DocumentId, line.Amount, line.Target?.Balance, line.SourceRow, line.CreditMemo?.Id,
                    line.CreditMemo?.Amount, line.CreditMemo?.Target?.RemainingCredit)).ToArray() : null,
                payment.Credit?.Id, payment.HasCreditMemos() ? payment.GetCreditMemos().Sum(credit => credit.Amount)
                    : payment.HasVendorCredits() ? payment.GetCredits().Sum(credit => credit.Amount) : null,
                payment.HasVendorCredits() && payment.PayType == BillPaymentPayType.Check ? payment.GetFundedAmount() : null,
                payment.Credit?.Target?.Balance, receipt ? null : payment.PayType.ToString(),
                receipt ? null : payment.GetFundedAmount(),
                !receipt ? payment.Allocations?.Select(line => new BillPaymentPreviewAllocation(line.DocumentId,
                    line.Amount, line.Target?.Balance, line.SourceRow, line.Credit?.Id, line.Credit?.Amount,
                    line.Credit?.Target?.Balance)).ToArray() : null,
                receipt && payment.HasCreditMemos() ? payment.GetReceivedAmount() : null)).ToArray());
    }

    private static (string Code, string Message)? ValidateCredit(VendorCreditApplication credit, VendorCreditTarget? target,
        string vendorId, string? payableAccount, DateOnly date) => target switch
    {
        null => ("VENDOR_CREDIT_NOT_FOUND", "The Vendor Credit was not found."),
        { } when target.VendorId != vendorId =>
            ("CREDIT_VENDOR_MISMATCH", "The Vendor Credit must belong to the bill's vendor."),
        { } when string.IsNullOrEmpty(target.SyncToken) || target.Balance is null || target.Date is null =>
            ("INCOMPLETE_VENDOR_CREDIT", "QuickBooks did not return the credit version, balance, or date."),
        { } when string.IsNullOrEmpty(target.PayableAccountId) =>
            ("CREDIT_AP_ACCOUNT_MISMATCH", "QuickBooks did not identify the Vendor Credit's A/P account."),
        { } when !string.IsNullOrEmpty(payableAccount) && target.PayableAccountId != payableAccount =>
            ("CREDIT_AP_ACCOUNT_MISMATCH", "The Vendor Credit and bill must use the same A/P account."),
        { } when target.Balance < credit.Amount =>
            ("CREDIT_EXCEEDS_BALANCE", "CreditAmount exceeds the available Vendor Credit balance."),
        { } when target.Date > date => ("CREDIT_DATE_INVALID", "TxnDate must be on or after the Vendor Credit date."),
        _ => null
    };

    private static (string Code, string Message)? ValidateCreditMemo(CreditMemoApplication credit, CreditMemoTarget? target,
        string customerId, DateOnly date) => target switch
    {
        null => ("CREDIT_MEMO_NOT_FOUND", "The Credit Memo was not found."),
        { } when target.CustomerId != customerId =>
            ("CREDIT_MEMO_CUSTOMER_MISMATCH", "The Credit Memo must belong to the invoice's customer."),
        { } when string.IsNullOrEmpty(target.SyncToken) || target.RemainingCredit is null || target.Date is null =>
            ("INCOMPLETE_CREDIT_MEMO", "QuickBooks did not return the Credit Memo version, remaining credit, or date."),
        { } when target.RemainingCredit < credit.Amount =>
            ("CREDIT_MEMO_EXCEEDS_BALANCE", "CreditAmount exceeds the available Credit Memo balance."),
        { } when target.Date > date => ("CREDIT_MEMO_DATE_INVALID", "TxnDate must be on or after the Credit Memo date."),
        _ => null
    };

    private static (string Id, decimal Amount)? ParseCredit(SourceRow row, string field, ILookup<string, SourceRow> credits,
        decimal appliedAmount, bool receipt, List<InvoiceIssue> issues)
    {
        var id = row.Get(field);
        var text = row.Get("CreditAmount");
        if (id.Length == 0 && text.Length == 0) return null;

        if (!IsId(id) || !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) ||
            amount <= 0 || decimal.Round(amount, 2) != amount || amount > appliedAmount)
        {
            issues.Add(new(receipt ? "INVALID_CREDIT_MEMO" : "INVALID_VENDOR_CREDIT",
                $"Enter a numeric {field} and a positive CreditAmount no greater than Amount.", [row.Number]));
            return null;
        }
        if (credits[id].Skip(1).Any())
            issues.Add(new(receipt ? "DUPLICATE_CREDIT_MEMO" : "DUPLICATE_VENDOR_CREDIT",
                receipt ? "Include each Credit Memo only once per file." : "Include each Vendor Credit only once per file.", [row.Number]));
        return (id, amount);
    }

    private static bool IsId(string value) => value.Length is > 0 and <= 32 && value[0] != '0' && value.All(char.IsAsciiDigit);
}
