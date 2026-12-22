namespace TransactionPro.Application;

public sealed record ExportSpec(string Entity, IReadOnlyList<string> Fields)
{
    private static readonly string[] PurchaseFields =
        ["Id", "DocNumber", "TxnDate", "PaymentAccountId", "PaymentType", "PayeeId", "PayeeType", "TotalAmt", "Currency", "Credit", "PrivateNote"];

    private static readonly Dictionary<string, string[]> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Invoice"] = ["Id", "DocNumber", "TxnDate", "CustomerId", "TotalAmt"],
        ["Customer"] = ["Id", "DisplayName", "PrimaryEmail", "Active"],
        ["Bill"] = ["Id", "DocNumber", "TxnDate", "DueDate", "VendorId", "TotalAmt", "Balance", "Currency"],
        ["SalesReceipt"] = ["Id", "DocNumber", "TxnDate", "CustomerId", "TotalAmt", "Currency", "DepositToAccountId"],
        ["CreditMemo"] = ["Id", "DocNumber", "TxnDate", "CustomerId", "TotalAmt", "Currency", "Balance"],
        ["Estimate"] = ["Id", "DocNumber", "TxnDate", "CustomerId", "TotalAmt", "Currency", "ExpirationDate", "TxnStatus"],
        ["PurchaseOrder"] = ["Id", "DocNumber", "TxnDate", "VendorId", "TotalAmt", "Currency", "APAccountId", "POStatus"],
        ["Payment"] = ["Id", "PaymentRefNum", "TxnDate", "CustomerId", "TotalAmt", "UnappliedAmt", "Currency",
            "DepositToAccountId", "PaymentMethodId"],
        ["BillPayment"] = ["Id", "DocNumber", "TxnDate", "VendorId", "TotalAmt", "Currency", "PayType",
            "APAccountId", "BankAccountId", "CreditCardAccountId"],
        ["JournalEntry"] = ["Id", "DocNumber", "TxnDate", "TotalAmt", "Currency"],
        ["Deposit"] = ["Id", "TxnDate", "DepositToAccountId", "TotalAmt", "Currency"],
        ["RefundReceipt"] = ["Id", "DocNumber", "TxnDate", "CustomerId", "TotalAmt", "Currency", "DepositToAccountId"],
        ["VendorCredit"] = ["Id", "DocNumber", "TxnDate", "VendorId", "TotalAmt", "Currency"],
        ["Expense"] = PurchaseFields,
        ["CreditCardCredit"] = PurchaseFields,
        ["Transfer"] = ["Id", "TxnDate", "FromAccountId", "ToAccountId", "Amount", "Currency"],
        ["TimeActivity"] = ["Id", "TxnDate", "NameOf", "WorkerId", "Hours", "Minutes", "Description", "BillableStatus", "CustomerId", "ItemId"],
        ["Vendor"] = ["Id", "DisplayName", "CompanyName", "PrimaryEmail", "Active"],
        ["Item"] = ["Id", "Name", "Sku", "Type", "UnitPrice", "IncomeAccountId", "Active"],
        ["Account"] = ["Id", "Name", "FullyQualifiedName", "AccountType", "AccountSubType", "AccountNumber", "Active"],
        ["Class"] = ["Id", "Name", "FullyQualifiedName", "ParentId", "Active"],
        ["Department"] = ["Id", "Name", "FullyQualifiedName", "ParentId", "Active"],
        ["Employee"] = ["Id", "DisplayName", "Active"],
        ["Term"] = ["Id", "Name", "Type", "DueDays", "DayOfMonthDue", "DiscountPercent", "Active"]
    };

    public static IReadOnlyDictionary<string, string[]> Supported => Allowed;
    public bool SupportsTransactionDate =>
        Allowed.TryGetValue(Entity, out var fields) && fields.Contains("TxnDate", StringComparer.Ordinal);

    public bool AcceptsDateRange(DateOnly? from, DateOnly? to) =>
        (SupportsTransactionDate || (from is null && to is null)) &&
        (from is null || to is null || from <= to);

    public static bool TryCreate(string? entity, IReadOnlyList<string>? requestedFields, out ExportSpec? spec)
    {
        spec = null;
        if (entity is null || !Allowed.TryGetValue(entity, out var fields)) return false;
        var selected = requestedFields is { Count: > 0 } ? requestedFields : fields;
        if (selected.Count > fields.Length || selected.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selected.Count) return false;
        var canonical = new List<string>(selected.Count);
        foreach (var field in selected)
        {
            var match = fields.FirstOrDefault(f => f.Equals(field, StringComparison.OrdinalIgnoreCase));
            if (match is null) return false;
            canonical.Add(match);
        }
        var canonicalEntity = Allowed.Keys.Single(key => key.Equals(entity, StringComparison.OrdinalIgnoreCase));
        spec = new ExportSpec(canonicalEntity, canonical);
        return true;
    }
}

public interface IExportGateway
{
    Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> QueryAsync(string realmId, ExportSpec spec,
        DateOnly? from, DateOnly? to, CancellationToken ct);
}
