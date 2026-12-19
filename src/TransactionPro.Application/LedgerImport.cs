using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public enum LedgerImportEntity { JournalEntry, Deposit, Transfer, Expense, CreditCardCredit }
[JsonConverter(typeof(JsonStringEnumConverter<ExpensePaymentType>))]
public enum ExpensePaymentType { Cash, Check, CreditCard }

public sealed record PurchaseFunding(string PaymentAccountId, ExpensePaymentType PaymentType, bool Credit, string VendorId);
public enum JournalPosting { Debit, Credit }

public sealed record LedgerLine(int SourceRow, string AccountId, decimal Amount, JournalPosting? PostingType,
    string Description, ContactEntity? EntityType, string EntityId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DepositSourceLink? LinkedTxn = null);

public sealed record PreparedLedgerDocument(string RefNumber, DateOnly Date, string DepositToAccountId,
    string PrivateNote, LedgerLine[] Lines, decimal Total, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TransferToAccountId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PurchaseFunding? Purchase = null);

public sealed record LedgerImportPreview(Guid JobId, int PreviewVersion, string Entity, string[] SheetNames,
    string[] Headers, IReadOnlyList<PreparedLedgerDocument> Documents);

public interface ILedgerImportGateway
{
    Task<string> GetCountryAsync(string realmId, CancellationToken ct);
    Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct);
    Task<IReadOnlyDictionary<string, CatalogAccount>> ReadLedgerAccountsAsync(string realmId, string[] ids, CancellationToken ct);
    Task<IReadOnlySet<string>> ReadActiveLedgerContactsAsync(string realmId, ContactEntity entity, string[] ids, CancellationToken ct);
    Task<IReadOnlyDictionary<DepositSourceLink, DepositSourceState>> ReadDepositSourcesAsync(string realmId,
        IReadOnlySet<DepositSourceLink> links, CancellationToken ct);
    Task<IReadOnlySet<string>> FindLedgerReferencesAsync(string realmId, LedgerImportEntity entity,
        IReadOnlyList<PreparedLedgerDocument> documents, CancellationToken ct);
    Task<string> CreateLedgerDocumentAsync(string realmId, LedgerImportEntity entity, PreparedLedgerDocument document,
        bool useGlobalTax, CancellationToken ct);
}

public interface ILedgerPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SaveLedgerPreviewAsync(string operatorId, string realmId, LedgerImportEntity entity,
        string fileName, string fileSha256, IReadOnlyList<PreparedLedgerDocument> documents, CancellationToken ct);
}

public sealed class PreviewLedgerImports(ITabularReader reader, ILedgerImportGateway qbo, ILedgerPreviewStore store)
{
    public const int MaxBytes = 10 * 1024 * 1024;
    public const int MaxRows = 100;
    private const int NoteLimit = 4000;

    public async Task<LedgerImportPreview> ExecuteAsync(string operatorId, string realmId, LedgerImportEntity entity,
        string fileName, Stream file, string? sheetName, CancellationToken ct, string? mappingJson = null)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var hash = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        buffer.Position = 0;
        var tabular = reader.Read(buffer, fileName, sheetName, MaxRows);
        if (mappingJson is not null)
            tabular = ImportScheduleMapping.Apply(entity.ToString(), tabular, mappingJson);
        if (tabular.Rows.Count == 0) throw new InvalidDataException("The file contains no transaction lines.");

        var headers = tabular.Headers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var linked = entity == LedgerImportEntity.Deposit && (headers.Contains("LinkedTxnType") || headers.Contains("LinkedTxnId"));
        var (supported, required) = linked ? LinkedDeposits.MappingSchema() : MappingSchema(entity);
        if (!headers.IsSupersetOf(required) || !headers.IsSubsetOf(supported))
            throw new InvalidDataException($"Use {string.Join(", ", required)} and optionally {string.Join(", ", supported.Except(required))}. Remove other columns.");

        var documents = tabular.Rows.GroupBy(row => row.Get("RefNumber"), StringComparer.OrdinalIgnoreCase)
            .Select(rows => ParseDocument(entity, rows.Key, rows.ToArray(), linked)).ToArray();
        if (linked) documents = LinkedDeposits.MarkRepeatedSources(documents);
        var candidates = documents.Where(x => x.Issues.Count == 0).ToArray();
        if (candidates.Length != 0)
        {
            var issues = await ValidateReferencesAsync(qbo, realmId, entity, candidates, ct);
            var valid = candidates.Where(x => !issues.ContainsKey(x.RefNumber)).ToArray();
            var duplicates = valid.Length == 0 ? new HashSet<string>() : await qbo.FindLedgerReferencesAsync(realmId, entity, valid, ct);
            documents = documents.Select(document =>
                issues.TryGetValue(document.RefNumber, out var errors) ? document with { Issues = errors } :
                duplicates.Contains(document.RefNumber) ? document with
                {
                    Issues = [new("DUPLICATE_REFERENCE", "This transaction reference already exists in QuickBooks.", document.SourceRows)]
                } : document).ToArray();
        }

        var saved = await store.SaveLedgerPreviewAsync(operatorId, realmId, entity, Path.GetFileName(fileName), hash, documents, ct);
        return new(saved.JobId, saved.PreviewVersion, entity.ToString(), tabular.SheetNames, tabular.Headers, documents);
    }

    public static (IReadOnlySet<string> Supported, string[] Required) MappingSchema(LedgerImportEntity entity)
    {
        if (entity == LedgerImportEntity.Transfer)
        {
            string[] transferFields = ["RefNumber", "TxnDate", "FromAccountId", "ToAccountId", "Amount"];
            return (new HashSet<string>(transferFields.Append("PrivateNote"), StringComparer.OrdinalIgnoreCase), transferFields);
        }
        if (IsPurchase(entity))
        {
            string[] purchaseFields = ["RefNumber", "TxnDate", "PaymentAccountId", "ExpenseAccountId", "Amount"];
            if (entity == LedgerImportEntity.Expense) purchaseFields = [.. purchaseFields, "PaymentType"];
            return (new HashSet<string>(purchaseFields.Concat(["VendorId", "PrivateNote", "Description"]),
                StringComparer.OrdinalIgnoreCase), purchaseFields);
        }
        var journal = entity == LedgerImportEntity.JournalEntry;
        string[] required = ["RefNumber", "TxnDate", "AccountId", "Amount", journal ? "PostingType" : "DepositToAccountId"];
        string[] optional = journal ? ["PrivateNote", "Description", "EntityType", "EntityId"] : ["PrivateNote", "Description"];
        return (new HashSet<string>(required.Concat(optional), StringComparer.OrdinalIgnoreCase), required);
    }

    private static PreparedLedgerDocument ParseDocument(LedgerImportEntity entity, string reference, SourceRow[] rows, bool linked)
    {
        var journal = entity == LedgerImportEntity.JournalEntry;
        var transfer = entity == LedgerImportEntity.Transfer;
        var sourceRows = rows.Select(x => x.Number).ToArray();
        var issues = new List<InvoiceIssue>();
        void Error(string code, string message) => issues.Add(new(code, message, sourceRows));
        string Header(string column)
        {
            var values = rows.Select(row => row.Get(column)).Where(value => value.Length != 0).Distinct().ToArray();
            if (values.Length > 1) Error("CONFLICTING_HEADER", $"{column} must agree across lines with the same RefNumber.");
            return values.FirstOrDefault() ?? "";
        }

        if (reference.Length is 0 or > 21 || reference.Any(char.IsControl) ||
            reference.Equals("AUTO_GENERATE", StringComparison.OrdinalIgnoreCase) || (!journal && reference.Contains(']')))
            Error("INVALID_REFERENCE", journal ? "Enter a fixed RefNumber of 1 to 21 characters."
                : "Enter a fixed RefNumber of 1 to 21 characters without a closing bracket.");
        if (!DateOnly.TryParseExact(Header("TxnDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            Error("INVALID_DATE", "TxnDate must be YYYY-MM-DD or an XLSX date cell.");
        var note = Header("PrivateNote");
        var noteLimit = journal ? NoteLimit : NoteLimit - ReferenceNotePrefix(reference).Length - 1;
        if (note.Length > noteLimit) Error("NOTE_TOO_LONG", $"PrivateNote may contain up to {noteLimit} characters.");
        PurchaseFunding? purchase = null;
        if (IsPurchase(entity))
        {
            var credit = entity == LedgerImportEntity.CreditCardCredit;
            var paymentType = credit ? ExpensePaymentType.CreditCard : Header("PaymentType").ToUpperInvariant() switch
            {
                "CASH" => (ExpensePaymentType?)ExpensePaymentType.Cash,
                "CHECK" => ExpensePaymentType.Check,
                "CREDITCARD" => ExpensePaymentType.CreditCard,
                _ => null
            };
            var paymentAccountId = Header("PaymentAccountId");
            var vendorId = Header("VendorId");
            if (paymentType is null) Error("INVALID_PAYMENT_TYPE", "PaymentType must be Cash, Check, or CreditCard.");
            if (!IsId(paymentAccountId)) Error("INVALID_PAYMENT_ACCOUNT", "Use a numeric QuickBooks payment account ID.");
            if (vendorId.Length != 0 && !IsId(vendorId)) Error("INVALID_VENDOR", "Use a numeric QuickBooks vendor ID.");
            if (paymentType is { } type) purchase = new(paymentAccountId, type, credit, vendorId);
        }
        var destination = journal || IsPurchase(entity) ? "" : Header(transfer ? "ToAccountId" : "DepositToAccountId");
        if (!journal && !IsPurchase(entity) && !IsId(destination))
            Error("INVALID_DESTINATION", "Use a numeric QuickBooks bank account ID for the destination.");
        if (transfer && rows.Length != 1)
            Error("TRANSFER_SINGLE_ROW_REQUIRED", "Each transfer must have one row and a unique RefNumber.");

        var lines = rows.Select(row => ParseLine(entity, destination, row, issues, linked)).ToArray();
        var total = lines.Sum(x => x.Amount);
        if (journal)
        {
            total = lines.Where(x => x.PostingType == JournalPosting.Debit).Sum(x => x.Amount);
            var credits = lines.Where(x => x.PostingType == JournalPosting.Credit).Sum(x => x.Amount);
            if (total <= 0 || credits != total) Error("UNBALANCED_JOURNAL", "Journal Entries require at least one debit and credit and equal totals.");
        }
        return new(reference, date, transfer ? "" : destination, note, lines, total, sourceRows, issues,
            transfer ? destination : null, purchase);
    }

    private static LedgerLine ParseLine(LedgerImportEntity entity, string destination, SourceRow row, List<InvoiceIssue> issues, bool linked)
    {
        void Error(string code, string message) => issues.Add(new(code, message, [row.Number]));
        var journal = entity == LedgerImportEntity.JournalEntry;
        var transfer = entity == LedgerImportEntity.Transfer;
        var accountId = linked ? "" : row.Get(IsPurchase(entity) ? "ExpenseAccountId" : transfer ? "FromAccountId" : "AccountId");
        var link = linked ? LinkedDeposits.ParseLink(row) : null;
        if (linked && link is null) Error("INVALID_LINKED_TRANSACTION",
            "Use Payment or SalesReceipt and its numeric QuickBooks transaction ID.");
        if (!linked && !IsId(accountId)) Error("INVALID_ACCOUNT_ID", "Use a numeric QuickBooks account ID for the source.");
        if (!journal && destination.Length != 0 && accountId == destination)
            Error(transfer ? "SAME_TRANSFER_ACCOUNT" : "SAME_DEPOSIT_ACCOUNT", "The source account must differ from the destination bank account.");

        if (!decimal.TryParse(row.Get("Amount"), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var amount) || amount <= 0 || amount > decimal.MaxValue / (MaxRows + 1) ||
            decimal.Round(amount, 2) != amount)
        {
            Error("INVALID_AMOUNT", "Amount must be positive with no more than two decimal places.");
            amount = 0;
        }

        var description = row.Get("Description");
        if (description.Length > 4000) Error("DESCRIPTION_TOO_LONG", "Description may contain up to 4000 characters.");
        if (!journal) return new(row.Number, accountId, amount, null, description, null, "", link);

        JournalPosting? posting = row.Get("PostingType").ToUpperInvariant() switch
        {
            "DEBIT" => JournalPosting.Debit,
            "CREDIT" => JournalPosting.Credit,
            _ => null
        };
        if (posting is null) Error("INVALID_POSTING_TYPE", "PostingType must be Debit or Credit.");
        var type = row.Get("EntityType");
        var contact = type.ToUpperInvariant() switch
        {
            "CUSTOMER" => (ContactEntity?)ContactEntity.Customer,
            "VENDOR" => ContactEntity.Vendor,
            _ => null
        };
        var entityId = row.Get("EntityId");
        if ((type.Length != 0 || entityId.Length != 0) && (contact is null || !IsId(entityId)))
            Error("INVALID_ENTITY", "Supply both Customer or Vendor as EntityType and a numeric QuickBooks EntityId.");
        return new(row.Number, accountId, amount, posting, description, contact, entityId);
    }

    internal static async Task<Dictionary<string, IReadOnlyList<InvoiceIssue>>> ValidateReferencesAsync(ILedgerImportGateway qbo,
        string realmId, LedgerImportEntity entity, IReadOnlyList<PreparedLedgerDocument> documents, CancellationToken ct)
    {
        if (!await qbo.IsSingleCurrencyAsync(realmId, ct))
            return documents.ToDictionary(x => x.RefNumber, x => (IReadOnlyList<InvoiceIssue>)
                [new("MULTICURRENCY_UNSUPPORTED", "This import requires a single-currency company.", x.SourceRows)]);

        var allLines = documents.SelectMany(x => x.Lines).ToArray();
        var ids = allLines.Where(x => x.LinkedTxn is null).Select(x => x.AccountId)
            .Concat(documents.Select(x => x.Purchase?.PaymentAccountId ?? x.TransferToAccountId ?? x.DepositToAccountId)
                .Where(x => x.Length > 0));
        var accounts = await qbo.ReadLedgerAccountsAsync(realmId, ids.Distinct().ToArray(), ct);
        var contacts = new Dictionary<ContactEntity, IReadOnlySet<string>>();
        foreach (var type in allLines.Where(x => x.EntityType is not null).GroupBy(x => x.EntityType!.Value))
            contacts[type.Key] = await qbo.ReadActiveLedgerContactsAsync(realmId, type.Key, type.Select(x => x.EntityId).Distinct().ToArray(), ct);

        var vendorIds = documents.Select(x => x.Purchase?.VendorId)
            .OfType<string>().Where(id => id.Length > 0).Distinct().ToArray();
        var vendors = vendorIds.Length == 0 ? null
            : await qbo.ReadActiveLedgerContactsAsync(realmId, ContactEntity.Vendor, vendorIds, ct);
        var links = allLines.Select(x => x.LinkedTxn).OfType<DepositSourceLink>().ToHashSet();
        var sources = links.Count == 0 ? null : await qbo.ReadDepositSourcesAsync(realmId, links, ct);
        var results = new Dictionary<string, IReadOnlyList<InvoiceIssue>>();
        foreach (var document in documents)
        {
            var issues = new List<InvoiceIssue>();
            if (IsPurchase(entity))
            {
                var purchase = document.Purchase;
                var requiredAccountType = purchase?.PaymentType == ExpensePaymentType.CreditCard ? "CreditCard" : "Bank";
                if (purchase is null || purchase.Credit != (entity == LedgerImportEntity.CreditCardCredit) ||
                    (purchase.Credit && purchase.PaymentType != ExpensePaymentType.CreditCard) ||
                    accounts.GetValueOrDefault(purchase.PaymentAccountId)?.Type != requiredAccountType)
                    issues.Add(new("INVALID_PAYMENT_ACCOUNT", $"The payment account must be an active {requiredAccountType} account for this payment type.", document.SourceRows));
                if (purchase is { VendorId.Length: > 0 } && vendors?.Contains(purchase.VendorId) != true)
                    issues.Add(new("INVALID_VENDOR", "The vendor must exist and be active.", document.SourceRows));
            }
            if (entity == LedgerImportEntity.Deposit &&
                (!accounts.TryGetValue(document.DepositToAccountId, out var destination) || destination.Type != "Bank"))
                issues.Add(new("INVALID_DESTINATION", "The deposit destination must be an active bank account.", document.SourceRows));
            if (entity == LedgerImportEntity.Transfer &&
                (document.TransferToAccountId is not { } toAccount || accounts.GetValueOrDefault(toAccount)?.Type != "Bank"))
                issues.Add(new("INVALID_DESTINATION", "The transfer destination must be an active bank account.", document.SourceRows));
            foreach (var line in document.Lines)
            {
                var issue = line.LinkedTxn is { } link
                    ? LinkedDeposits.ValidateLine(line, document.Date, sources?.GetValueOrDefault(link))
                    : ValidateLineReference(entity, line, accounts.GetValueOrDefault(line.AccountId), contacts);
                if (issue is not null) issues.Add(issue);
            }
            if (issues.Count > 0) results.Add(document.RefNumber, issues);
        }
        return results;
    }

    private static InvoiceIssue? ValidateLineReference(LedgerImportEntity entity, LedgerLine line, CatalogAccount? account,
        Dictionary<ContactEntity, IReadOnlySet<string>> contacts)
    {
        if (account is null) return new("INVALID_ACCOUNT", "The account must exist and be active.", [line.SourceRow]);
        if (entity == LedgerImportEntity.Transfer && account.Type != "Bank")
            return new("INVALID_TRANSFER_SOURCE", "The transfer source must be an active bank account.", [line.SourceRow]);
        if (IsPurchase(entity) && account.Type is not ("Expense" or "OtherExpense" or "CostOfGoodsSold"))
            return new("INVALID_EXPENSE_ACCOUNT", "Use an active expense, other expense, or cost of goods sold account.", [line.SourceRow]);
        var required = account.Type switch
        {
            "AccountsReceivable" => (ContactEntity?)ContactEntity.Customer,
            "AccountsPayable" => ContactEntity.Vendor,
            _ => null
        };
        if (entity == LedgerImportEntity.Deposit && (account.SubType == "UndepositedFunds" || required is not null))
            return new("UNSUPPORTED_DEPOSIT_ACCOUNT", "Direct deposits cannot use Undeposited Funds, A/R, or A/P as a source account.", [line.SourceRow]);
        if (required is not null && line.EntityType != required)
            return new("ENTITY_REQUIRED", $"This account requires an active {required}.", [line.SourceRow]);
        if (line.EntityType is { } type && !contacts[type].Contains(line.EntityId))
            return new("INVALID_ENTITY", $"The {type} must exist and be active.", [line.SourceRow]);
        return null;
    }

    public static bool IsPurchase(LedgerImportEntity entity) =>
        entity is LedgerImportEntity.Expense or LedgerImportEntity.CreditCardCredit;

    public static string ReferenceNotePrefix(string reference) => $"[Ref {reference}]";
    private static bool IsId(string value) => value.Length is > 0 and <= 32 && value.All(char.IsAsciiDigit);
}
