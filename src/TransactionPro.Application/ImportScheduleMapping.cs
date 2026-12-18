using System.Text.Json;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public static class ImportScheduleMapping
{
    public const int MaxRows = 5_000;
    public const int MaxDocuments = 500;
    public const int MaxListRows = 500;
    public const int MaxBytes = 10 * 1024 * 1024;
    public const string AnyRegion = "Any";

    public static string? NormalizeEntity(string? entity) => entity?.ToUpperInvariant() switch
    {
        "INVOICE" => "Invoice", "BILL" => "Bill", "CUSTOMER" => "Customer", "VENDOR" => "Vendor",
        "ITEM" => "Item", "ACCOUNT" => "Account", "SALESRECEIPT" => "SalesReceipt", "CREDITMEMO" => "CreditMemo",
        "ESTIMATE" => "Estimate", "PURCHASEORDER" => "PurchaseOrder",
        "PAYMENT" => "Payment", "BILLPAYMENT" => "BillPayment",
        "JOURNALENTRY" => "JournalEntry", "DEPOSIT" => "Deposit",
        "REFUNDRECEIPT" => "RefundReceipt", "VENDORCREDIT" => "VendorCredit", "TRANSFER" => "Transfer",
        _ => null
    };

    public static bool RequiresRegion(string entity) =>
        entity is "Invoice" or "Bill" or "SalesReceipt" or "CreditMemo" or "Estimate" or "PurchaseOrder"
            or "RefundReceipt" or "VendorCredit";

    public static int RowLimit(string entity) => entity switch
    {
        "Payment" or "BillPayment" => PreviewPaymentImports.MaxRows,
        "JournalEntry" or "Deposit" or "Transfer" => PreviewLedgerImports.MaxRows,
        _ => RequiresRegion(entity) ? MaxRows : MaxListRows
    };

    public static Dictionary<string, string> Parse(string entity, string json)
    {
        var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
        (IReadOnlySet<string> Supported, string[] Required) schema = entity switch
        {
            "Invoice" => (InvoiceMap.SupportedFields, ["RefNumber", "Customer", "TxnDate", "LineItem"]),
            "Bill" => (PreviewBills.SupportedFields, PreviewBills.RequiredBillFields),
            "PurchaseOrder" => (PreviewBills.PurchaseOrderFields, PreviewBills.RequiredPurchaseOrderFields),
            "VendorCredit" => (PreviewBills.VendorCreditFields, PreviewBills.RequiredBillFields),
            "Payment" or "BillPayment" => PreviewPaymentImports.MappingSchema(Enum.Parse<PaymentImportEntity>(entity)),
            "JournalEntry" or "Deposit" or "Transfer" => PreviewLedgerImports.MappingSchema(Enum.Parse<LedgerImportEntity>(entity)),
            "RefundReceipt" => (PreviewSalesDocuments.SupportedFields(SalesDocumentEntity.RefundReceipt),
                PreviewSalesDocuments.RequiredRefundFields),
            "SalesReceipt" or "CreditMemo" or "Estimate" => (PreviewSalesDocuments.SupportedFields(Enum.Parse<SalesDocumentEntity>(entity)),
                PreviewSalesDocuments.RequiredFields),
            "Customer" => (PreviewContacts.SupportedFields(ContactEntity.Customer), []),
            "Vendor" => (PreviewContacts.SupportedFields(ContactEntity.Vendor), []),
            "Item" => (PreviewCatalog.SupportedFields(CatalogEntity.Item), ["Name", "Type", "IncomeAccount"]),
            "Account" => (PreviewCatalog.SupportedFields(CatalogEntity.Account), ["Name", "AccountType"]),
            _ => throw new InvalidDataException("Unsupported import entity")
        };
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (target, source) in fields)
        {
            if (!schema.Supported.Contains(target) || string.IsNullOrWhiteSpace(source) || !result.TryAdd(target, source.Trim()))
                throw new InvalidDataException($"Invalid or duplicate mapping for {target}");
        }
        if (schema.Required.Any(x => !result.ContainsKey(x)))
            throw new InvalidDataException($"Mapping must include {string.Join(", ", schema.Required)}");
        var hasLineAmount = result.ContainsKey("LineAmount") ||
            (result.ContainsKey("LineQty") && result.ContainsKey("LineUnitPrice"));
        if (entity is ("SalesReceipt" or "CreditMemo" or "Estimate" or "PurchaseOrder" or "RefundReceipt") && !hasLineAmount)
            throw new InvalidDataException("Mapping must include LineAmount or both LineQty and LineUnitPrice");
        if (entity == "VendorCredit" && !(result.ContainsKey("LineItem") && hasLineAmount) &&
            !(result.ContainsKey("ExpenseAccount") && result.ContainsKey("ExpenseAmount")))
            throw new InvalidDataException("Mapping must include an item and its amount fields, or ExpenseAccount and ExpenseAmount");
        if (entity is "Customer" or "Vendor" && !PreviewContacts.NameFields.Any(result.ContainsKey))
            throw new InvalidDataException("Mapping must include a display name, company name, or person name field");
        if (result.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Count)
            throw new InvalidDataException("One source column cannot map to multiple fields");
        return result;
    }

    public static void ValidateDocument(string entity, TabularDocument document, IReadOnlyDictionary<string, string> fields)
    {
        var sources = fields.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (sources.Except(document.Headers, StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidDataException("The file is missing one or more mapped columns");
        if (document.Rows.Count == 0) throw new InvalidDataException("The file contains no rows");
        foreach (var header in document.Headers.Where(x => !sources.Contains(x)))
            if (document.Rows.Any(row => row.Get(header).Length > 0))
                throw new InvalidDataException($"Scheduled imports require a mapping for populated column '{header}'");
        if (RequiresRegion(entity) && document.Rows.Select(x => x.Get(fields["RefNumber"]))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count() > MaxDocuments)
            throw new InvalidDataException($"A scheduled file can contain up to {MaxDocuments} documents");
    }

    public static TabularDocument Apply(string entity, TabularDocument document, string mappingJson)
    {
        var fields = Parse(entity, mappingJson);
        ValidateDocument(entity, document, fields);
        var rows = document.Rows.Select(row => new SourceRow(row.Number,
            fields.ToDictionary(x => x.Key, x => row.Get(x.Value), StringComparer.OrdinalIgnoreCase))).ToArray();
        return document with { Headers = fields.Keys.ToArray(), Rows = rows };
    }
}
