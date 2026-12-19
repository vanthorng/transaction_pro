using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public sealed record PreparedBill(string RefNumber, string Vendor, string VendorId, DateOnly Date, DateOnly? DueDate,
    string? PayableAccountId, string? TermId, string Memo, Region Region, string TaxMode,
    IReadOnlyList<PreparedBillLine> Lines, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues);

public sealed record PreparedBillLine(string ReferenceId, bool IsItem, string Description, decimal Amount,
    decimal? Quantity, decimal? UnitPrice, string? TaxCodeId, int SourceRow);

public enum BillReference { Vendor, PayableAccount, ExpenseAccount, Item, Term, TaxCode }
public enum PurchaseDocumentEntity { Bill, PurchaseOrder, VendorCredit }

public interface IBillGateway
{
    Task<string> GetCountryAsync(string realmId, CancellationToken ct);
    Task<string?> ResolveAsync(string realmId, BillReference type, string name, CancellationToken ct);
    Task<string?> FindBillIdAsync(string realmId, string vendorId, string refNumber, CancellationToken ct);
    Task<string> CreateBillAsync(string realmId, PreparedBill bill, CancellationToken ct);
}

public interface IBillPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SaveBillPreviewAsync(string operatorId, string realmId, Region region,
        string fileName, string fileSha256, IReadOnlyList<PreparedBill> bills, CancellationToken ct);
}

public sealed record PurchaseOrderPreferences(bool Enabled, bool CustomNumbersEnabled, bool MulticurrencyEnabled)
{
    public (string Code, string Message)? BlockReason() => (Enabled, CustomNumbersEnabled, MulticurrencyEnabled) switch
    {
        (false, _, _) => ("PURCHASE_ORDERS_DISABLED", "Enable purchase orders in QuickBooks."),
        (_, false, _) => ("CUSTOM_NUMBERS_REQUIRED", "Enable custom purchase transaction numbers in QuickBooks to preserve RefNumber."),
        (_, _, true) => ("MULTICURRENCY_UNSUPPORTED", "This importer supports single-currency companies."),
        _ => null
    };
}

public interface IPurchaseOrderGateway
{
    Task<PurchaseOrderPreferences> ReadPurchaseOrderPreferencesAsync(string realmId, CancellationToken ct);
    Task<string?> FindPurchaseOrderIdAsync(string realmId, string refNumber, CancellationToken ct);
    Task<string> CreatePurchaseOrderAsync(string realmId, PreparedBill purchaseOrder, CancellationToken ct);
}

public interface IPurchaseOrderPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SavePurchaseOrderPreviewAsync(string operatorId, string realmId, Region region,
        string fileName, string fileSha256, IReadOnlyList<PreparedBill> purchaseOrders, CancellationToken ct);
}

public interface IVendorCreditGateway
{
    Task<bool> CanImportVendorCreditsAsync(string realmId, CancellationToken ct);
    Task<string?> FindVendorCreditIdAsync(string realmId, string refNumber, CancellationToken ct);
    Task<string> CreateVendorCreditAsync(string realmId, PreparedBill credit, CancellationToken ct);
}

public interface IVendorCreditPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SaveVendorCreditPreviewAsync(string operatorId, string realmId, Region region,
        string fileName, string fileSha256, IReadOnlyList<PreparedBill> credits, CancellationToken ct);
}

public sealed record BillPreviewResult(Guid JobId, int PreviewVersion, string[] SheetNames, string[] Headers,
    string[] IgnoredHeaders, IReadOnlyList<PreparedBill> Bills);

public sealed class PreviewBills(ITabularReader reader, IBillPreviewStore store, IBillGateway qbo,
    IPurchaseOrderPreviewStore? purchaseOrderStore = null, IPurchaseOrderGateway? purchaseOrders = null,
    IVendorCreditPreviewStore? vendorCreditStore = null, IVendorCreditGateway? vendorCredits = null)
{
    public static IReadOnlySet<string> SupportedFields { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "RefNumber", "Vendor", "TxnDate", "DueDate", "APAccount", "SalesTerm", "PrivateNote", "AmountsInclTax",
        "ExpenseAccount", "ExpenseDesc", "ExpenseAmount", "ExpenseTaxCode",
        "LineItem", "LineDesc", "LineQty", "LineUnitPrice", "LineAmount", "LineTaxCode"
    };

    internal static readonly string[] RequiredBillFields = ["RefNumber", "Vendor", "TxnDate"];
    internal static readonly string[] RequiredPurchaseOrderFields = [..RequiredBillFields, "APAccount", "LineItem"];
    internal static readonly IReadOnlySet<string> VendorCreditFields = new HashSet<string>(
        SupportedFields.Where(field => field is not ("DueDate" or "SalesTerm")), StringComparer.OrdinalIgnoreCase);
    internal const string VendorCreditSettingsMessage =
        "Vendor Credit imports require a single-currency company with custom purchase transaction numbers enabled.";

    internal static readonly IReadOnlySet<string> PurchaseOrderFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "RefNumber", "Vendor", "TxnDate", "APAccount", "PrivateNote", "AmountsInclTax",
        "LineItem", "LineDesc", "LineQty", "LineUnitPrice", "LineAmount", "LineTaxCode"
    };

    private static readonly string[] UnsupportedAccountingFields =
    [
        "Currency", "ExchangeRate", "Location", "ExpenseBillableStatus", "ExpenseBillableEntity", "ExpenseClass",
        "LineBillableStatus", "LineBillableEntity", "LineClass"
    ];

    public async Task<BillPreviewResult> ExecuteAsync(string operatorId, string realmId, Region region, string fileName,
        Stream file, string? sheetName, CancellationToken ct, string? scheduledMappingJson = null,
        PurchaseDocumentEntity entity = PurchaseDocumentEntity.Bill)
    {
        var purchaseOrder = entity == PurchaseDocumentEntity.PurchaseOrder;
        var vendorCredit = entity == PurchaseDocumentEntity.VendorCredit;
        var label = purchaseOrder ? "Purchase Order" : vendorCredit ? "Vendor Credit" : "Bill";
        var gateway = purchaseOrder ? purchaseOrders ?? throw new InvalidOperationException("Purchase Order gateway is unavailable") : null;
        var creditGateway = vendorCredit ? vendorCredits ?? throw new InvalidOperationException("Vendor Credit gateway is unavailable") : null;
        using var memory = new MemoryStream();
        await file.CopyToAsync(memory, ct);
        var hash = Convert.ToHexString(SHA256.HashData(memory.ToArray()));
        memory.Position = 0;
        var document = reader.Read(memory, fileName, sheetName, maxRows: 5_000);
        var import = document;
        if (scheduledMappingJson is not null)
            import = ImportScheduleMapping.Apply(entity.ToString(), document, scheduledMappingJson);
        var requiredFields = purchaseOrder ? RequiredPurchaseOrderFields : RequiredBillFields;
        var missing = requiredFields.Except(import.Headers, StringComparer.OrdinalIgnoreCase).ToArray();
        if (missing.Length > 0) throw new InvalidDataException($"Missing {label} columns: {string.Join(", ", missing)}");
        if (document.Rows.Count == 0) throw new InvalidDataException($"The file contains no {label} rows");
        var groups = import.Rows.GroupBy(x => x.Get("RefNumber"), StringComparer.OrdinalIgnoreCase).ToArray();
        if (groups.Length > 500) throw new InvalidDataException($"A {label} preview can contain up to 500 documents");
        var country = await qbo.GetCountryAsync(realmId, ct);
        if (string.IsNullOrWhiteSpace(country)) throw new InvalidDataException("Could not determine the QBO company country");
        var us = country.Trim().ToUpperInvariant() is "US" or "USA";
        if (us != (region == Region.US))
            throw new InvalidDataException("The selected region does not match the QBO company country");

        var supported = purchaseOrder ? PurchaseOrderFields : vendorCredit ? VendorCreditFields : SupportedFields;
        var ignored = import.Headers.Where(header => !supported.Contains(header)).ToArray();
        var preferences = gateway is null ? null : await gateway.ReadPurchaseOrderPreferencesAsync(realmId, ct);
        var creditAllowed = creditGateway is null || await creditGateway.CanImportVendorCreditsAsync(realmId, ct);
        var cache = new Dictionary<(BillReference Kind, string Name), (string? Id, bool Ambiguous)>();
        var bills = new List<PreparedBill>(groups.Length);
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            var rows = group.ToArray();
            var sourceRows = rows.Select(row => row.Number).ToArray();
            var issues = new List<InvoiceIssue>();
            var lines = new List<PreparedBillLine>();
            var reference = group.Key;
            if (preferences?.BlockReason() is { } blocked)
                issues.Add(new(blocked.Code, blocked.Message, sourceRows));
            if (!creditAllowed)
                issues.Add(new("VENDOR_CREDIT_SETTINGS_UNSUPPORTED", VendorCreditSettingsMessage, sourceRows));
            if (entity != PurchaseDocumentEntity.Bill && (reference.Any(char.IsControl) || reference.Equals("AUTO_GENERATE", StringComparison.OrdinalIgnoreCase)))
                issues.Add(new("REF_INVALID", "Use a fixed RefNumber without control characters.", sourceRows));
            if (reference.Length is 0 or > 21) issues.Add(new("REF_INVALID", "RefNumber must contain 1 to 21 characters", sourceRows));
            string Header(string field)
            {
                var distinct = rows.Select(row => row.Get(field)).Where(value => value.Length > 0)
                    .Distinct(field is "TxnDate" or "DueDate" or "PrivateNote" ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase).ToArray();
                if (distinct.Length > 1) issues.Add(new("HEADER_CONFLICT", $"{field} differs within this {label}", sourceRows));
                return distinct.FirstOrDefault() ?? "";
            }

            async Task<string?> Resolve(BillReference kind, string name, int[] numbers)
            {
                if (name.Length == 0) return null;
                var key = (kind, name.ToUpperInvariant());
                if (!cache.TryGetValue(key, out var match))
                {
                    try { match = (await qbo.ResolveAsync(realmId, kind, name, ct), false); }
                    catch (AmbiguousReferenceException) { match = (null, true); }
                    cache.Add(key, match);
                }
                if (match.Id is null) issues.Add(new(match.Ambiguous ? "AMBIGUOUS_REFERENCE" : "REFERENCE_NOT_FOUND",
                    $"{kind} '{name}' does not resolve to one valid QBO record", numbers));
                return match.Id;
            }

            var vendor = Header("Vendor");
            var dateText = Header("TxnDate");
            var dueText = entity == PurchaseDocumentEntity.Bill ? Header("DueDate") : "";
            var taxMode = Header("AmountsInclTax");
            var memo = Header("PrivateNote");
            var apName = Header("APAccount");
            var termName = entity == PurchaseDocumentEntity.Bill ? Header("SalesTerm") : "";
            if (purchaseOrder && apName.Length == 0)
                issues.Add(new("AP_ACCOUNT_REQUIRED", "APAccount must name an Accounts Payable account.", sourceRows));
            if (entity != PurchaseDocumentEntity.Bill && memo.Length > 4000)
                issues.Add(new("PRIVATE_NOTE_TOO_LONG", "PrivateNote exceeds 4000 characters.", sourceRows));
            if (vendor.Length == 0) issues.Add(new("VENDOR_REQUIRED", "Vendor is required", sourceRows));
            if (!ParseDate(dateText, out var date)) issues.Add(new("DATE_INVALID", "TxnDate must be a valid ISO or US date", sourceRows));
            DateOnly? dueDate = null;
            if (dueText.Length > 0)
            {
                if (ParseDate(dueText, out var due)) dueDate = due;
                else issues.Add(new("DUE_DATE_INVALID", "DueDate must be a valid ISO or US date", sourceRows));
            }
            if (dueDate < date) issues.Add(new("DUE_DATE_INVALID", "DueDate cannot precede TxnDate", sourceRows));
            if (taxMode.Length > 0 && (us || taxMode is not ("TaxInclusive" or "TaxExcluded" or "NotApplicable")))
                issues.Add(new("TAX_MODE_INVALID", $"Use TaxInclusive, TaxExcluded or NotApplicable for Non-US {label} files only", sourceRows));

            foreach (var header in ignored)
            {
                var populated = rows.Where(row => row.Get(header).Length > 0).Select(row => row.Number).ToArray();
                if (populated.Length == 0) continue;
                var critical = entity != PurchaseDocumentEntity.Bill || UnsupportedAccountingFields.Contains(header, StringComparer.OrdinalIgnoreCase);
                issues.Add(new(critical ? "UNSUPPORTED_ACCOUNTING_FIELD" : "IGNORED_COLUMN",
                    $"{label} import does not map {header}", populated, critical ? IssueSeverity.Error : IssueSeverity.Warning));
            }

            var vendorId = await Resolve(BillReference.Vendor, vendor, sourceRows) ?? "";
            var apId = await Resolve(BillReference.PayableAccount, apName, sourceRows);
            var termId = await Resolve(BillReference.Term, termName, sourceRows);
            foreach (var row in rows)
            {
                var numbers = new[] { row.Number };
                var expense = row.Get("ExpenseAccount");
                var item = row.Get("LineItem");
                var hasExpense = !purchaseOrder && (expense.Length > 0 || row.Get("ExpenseAmount").Length > 0 ||
                    row.Get("ExpenseDesc").Length > 0 || row.Get("ExpenseTaxCode").Length > 0);
                var hasItem = item.Length > 0 || row.Get("LineAmount").Length > 0 || row.Get("LineQty").Length > 0 ||
                    row.Get("LineUnitPrice").Length > 0 || row.Get("LineDesc").Length > 0 || row.Get("LineTaxCode").Length > 0;
                if (!hasExpense && !hasItem)
                    issues.Add(new("LINE_REQUIRED", purchaseOrder ? "Every purchase order row must contain an item line." : $"Every {label} row must contain an expense or item line.", numbers));
                if (hasExpense)
                    await AddLine(false, expense, row.Get("ExpenseDesc"), row.Get("ExpenseAmount"), "", "", row.Get("ExpenseTaxCode"), numbers);
                if (hasItem)
                    await AddLine(true, item, row.Get("LineDesc"), row.Get("LineAmount"), row.Get("LineQty"), row.Get("LineUnitPrice"), row.Get("LineTaxCode"), numbers);
            }

            async Task AddLine(bool isItem, string name, string description, string amountText, string qtyText, string rateText,
                string taxCode, int[] numbers)
            {
                var valid = TryMoney(amountText, qtyText, rateText, out var amount, out var qty, out var rate);
                if (name.Length == 0 || !valid)
                {
                    issues.Add(new("LINE_INVALID", "Use an item or expense account with a positive amount or a consistent quantity and unit price", numbers));
                    return;
                }
                if (taxCode.Length > 0 && (us || taxMode == "NotApplicable"))
                    issues.Add(new("TAX_CODE_INVALID", $"Line tax codes require a Non-US taxable {label}", numbers));
                var id = await Resolve(isItem ? BillReference.Item : BillReference.ExpenseAccount, name, numbers);
                var taxId = await Resolve(BillReference.TaxCode, taxCode, numbers);
                if (id is not null) lines.Add(new(id, isItem, description, amount, qty, rate, taxId, numbers[0]));
            }

            if (lines.Count == 0) issues.Add(new(purchaseOrder ? "PURCHASE_ORDER_HAS_NO_LINES" : vendorCredit ? "VENDOR_CREDIT_HAS_NO_LINES" : "BILL_HAS_NO_LINES",
                $"This {label} has no valid lines", sourceRows));
            if (!issues.Any(x => x.Severity == IssueSeverity.Error))
            {
                var existing = entity switch
                {
                    PurchaseDocumentEntity.PurchaseOrder => await gateway!.FindPurchaseOrderIdAsync(realmId, reference, ct),
                    PurchaseDocumentEntity.VendorCredit => await creditGateway!.FindVendorCreditIdAsync(realmId, reference, ct),
                    _ => await qbo.FindBillIdAsync(realmId, vendorId, reference, ct)
                };
                if (existing is not null)
                    issues.Add(entity switch
                    {
                        PurchaseDocumentEntity.PurchaseOrder => new("DUPLICATE_PURCHASE_ORDER", "This purchase order reference already exists in QBO.", sourceRows),
                        PurchaseDocumentEntity.VendorCredit => new("DUPLICATE_VENDOR_CREDIT", "This vendor credit reference already exists in QBO.", sourceRows),
                        _ => new("DUPLICATE_BILL", "This vendor already has a bill with this reference in QBO", sourceRows)
                    });
            }
            bills.Add(new(reference, vendor, vendorId, date, dueDate, apId, termId, memo, region, taxMode, lines, sourceRows, issues));
        }

        var sourceFileName = Path.GetFileName(fileName);
        var saved = entity switch
        {
            PurchaseDocumentEntity.PurchaseOrder => await (purchaseOrderStore ?? throw new InvalidOperationException("Purchase Order preview store is unavailable"))
                .SavePurchaseOrderPreviewAsync(operatorId, realmId, region, sourceFileName, hash, bills, ct),
            PurchaseDocumentEntity.VendorCredit => await (vendorCreditStore ?? throw new InvalidOperationException("Vendor Credit preview store is unavailable"))
                .SaveVendorCreditPreviewAsync(operatorId, realmId, region, sourceFileName, hash, bills, ct),
            _ => await store.SaveBillPreviewAsync(operatorId, realmId, region, sourceFileName, hash, bills, ct)
        };
        return new(saved.JobId, saved.PreviewVersion, document.SheetNames, document.Headers, ignored, bills);
    }

    private static bool ParseDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text, ["yyyy-MM-dd", "M/d/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static bool TryMoney(string amountText, string qtyText, string rateText, out decimal amount, out decimal? qty, out decimal? rate)
    {
        qty = null;
        rate = null;
        amount = 0;
        const NumberStyles style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (amountText.Length > 0 && !decimal.TryParse(amountText, style, CultureInfo.InvariantCulture, out amount)) return false;
        if (qtyText.Length == 0 && rateText.Length == 0) return amount > 0;
        if (!decimal.TryParse(qtyText, style, CultureInfo.InvariantCulture, out var q) ||
            !decimal.TryParse(rateText, style, CultureInfo.InvariantCulture, out var r) || q <= 0 || r < 0) return false;
        decimal expected;
        try { expected = Math.Round(q * r, 2, MidpointRounding.AwayFromZero); }
        catch (OverflowException) { return false; }
        if (amountText.Length > 0 && amount != expected) return false;
        qty = q;
        rate = r;
        amount = expected;
        return amount > 0;
    }
}
