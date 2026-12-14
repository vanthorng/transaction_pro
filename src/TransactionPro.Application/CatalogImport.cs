using System.Globalization;
using System.Security.Cryptography;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public enum CatalogEntity { Item, Account }
public sealed record CatalogIdentity(string Name, string? AccountNumber = null);
public sealed record CatalogAccount(string Id, string Name, string FullName, string Type, string? SubType);
public sealed record ItemImportData(string Type, string Sku, string SalesDescription, string PurchaseDescription,
    decimal? UnitPrice, decimal? PurchaseCost, bool? Taxable, string? IncomeAccountId, string? ExpenseAccountId,
    string? AssetAccountId, decimal? QuantityOnHand, DateOnly? InventoryStartDate);
public sealed record AccountImportData(string Type, string? SubType, string Number, string Description);
public sealed record PreparedCatalogEntry(string Name, bool Active, ItemImportData? Item, AccountImportData? Account,
    int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues)
{
    public CatalogIdentity Identity => new(Name, Account?.Number);
}

public interface ICatalogGateway
{
    string? NormalizeAccountSubtype(string value);
    Task<IReadOnlyList<CatalogIdentity>> FindExistingAsync(string realmId, CatalogEntity entity,
        IReadOnlyList<CatalogIdentity> candidates, CancellationToken ct);
    Task<IReadOnlyList<CatalogAccount>> GetActiveAccountsAsync(string realmId, CancellationToken ct);
    Task<bool> InventoryEnabledAsync(string realmId, CancellationToken ct);
    Task<string> CreateCatalogEntryAsync(string realmId, CatalogEntity entity, PreparedCatalogEntry entry, CancellationToken ct);
}

public interface ICatalogPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SaveCatalogPreviewAsync(string operatorId, string realmId, CatalogEntity entity,
        string fileName, string fileSha256, IReadOnlyList<PreparedCatalogEntry> entries, CancellationToken ct);
}

public sealed record CatalogPreviewResult(Guid JobId, int PreviewVersion, string Entity, string[] SheetNames, string[] Headers,
    string[] IgnoredHeaders, IReadOnlyList<PreparedCatalogEntry> Entries);

public sealed class PreviewCatalog(ITabularReader reader, ICatalogPreviewStore store, ICatalogGateway gateway)
{
    private static readonly HashSet<string> ItemFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "Type", "SKU", "UnitPrice", "PurchaseCost", "SalesDescription", "PurchaseDescription", "Taxable",
        "IncomeAccount", "ExpenseAccount", "InvAssetAccount", "QtyOnHand", "InvStartDate", "Active"
    };
    private static readonly HashSet<string> AccountFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name", "AccountType", "AccountSubType", "AccountNumber", "Description", "Active"
    };
    private static readonly string[] AccountTypes =
    [
        "Bank", "AccountsReceivable", "OtherCurrentAsset", "FixedAsset", "OtherAsset", "AccountsPayable",
        "CreditCard", "OtherCurrentLiability", "LongTermLiability", "Equity", "Income",
        "CostofGoodsSold", "Expense", "OtherIncome", "OtherExpense"
    ];
    private static readonly HashSet<string> UnsupportedAccountingFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "Currency", "CurrencyRef", "DefaultTaxCode", "TaxCodeRef", "ParentRef", "ParentAccount", "ParentItem", "SubAccount", "SubItem",
        "OpeningBalance", "Balance", "CurrentBalance", "ReorderPoint", "Class", "PrefVendor", "SalesTaxCode",
        "PurchaseTaxCode", "TaxClassification", "InitialCost", "InventoryValue"
    };
    private static readonly HashSet<string> NonDiscardableFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "ParentRef", "ParentAccount", "ParentItem", "SubAccount", "SubItem", "OpeningBalance", "Balance", "CurrentBalance",
        "InitialCost", "InventoryValue"
    };

    public static IReadOnlySet<string> SupportedFields(CatalogEntity entity) => entity == CatalogEntity.Item ? ItemFields : AccountFields;

    public async Task<CatalogPreviewResult> ExecuteAsync(string operatorId, string realmId, CatalogEntity entity, string fileName,
        Stream file, string? sheetName, bool ignoreUnsupportedFields, CancellationToken ct, string? scheduledMappingJson = null)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var hash = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        buffer.Position = 0;
        var document = reader.Read(buffer, fileName, sheetName, maxRows: ImportScheduleMapping.MaxListRows);
        if (scheduledMappingJson is not null) document = ImportScheduleMapping.Apply(entity.ToString(), document, scheduledMappingJson);
        var typeColumn = entity == CatalogEntity.Item ? "Type" : "AccountType";
        if (new[] { "Name", typeColumn }.Except(document.Headers, StringComparer.OrdinalIgnoreCase).Any())
            throw new InvalidDataException($"Include the Name and {typeColumn} columns");
        if (document.Rows.Count == 0) throw new InvalidDataException("The file contains no rows");
        var supported = SupportedFields(entity);
        var ignored = document.Headers.Where(x => !supported.Contains(x)).ToArray();

        // Look up account references once per file. Approval still depends on the online duplicate check.
        var accounts = entity == CatalogEntity.Item
            ? await gateway.GetActiveAccountsAsync(realmId, ct) : [];
        var inventoryEnabled = entity == CatalogEntity.Item &&
            document.Rows.Any(x => Normalize(x.Get("Type")) == "INVENTORY") &&
            await gateway.InventoryEnabledAsync(realmId, ct);

        var parsed = document.Rows.Select(row => Parse(row, entity, accounts, inventoryEnabled, ignored, ignoreUnsupportedFields)).ToArray();
        var numberDuplicates = parsed.Where(x => x.Account?.Number is { Length: > 0 })
            .GroupBy(x => x.Account!.Number, StringComparer.OrdinalIgnoreCase)
            .Where(x => x.Count() > 1).ToDictionary(x => x.Key, x => x.SelectMany(y => y.SourceRows).ToArray(), StringComparer.OrdinalIgnoreCase);
        var entries = parsed.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var first = group.First();
            var sourceRows = group.SelectMany(x => x.SourceRows).ToArray();
            var issues = group.SelectMany(x => x.Issues).ToList();
            if (sourceRows.Length > 1 && first.Name.Length > 0)
                issues.Add(new("DUPLICATE_NAME_IN_FILE", "Name appears more than once in this file", sourceRows));
            if (first.Account?.Number is { Length: > 0 } number && numberDuplicates.TryGetValue(number, out var duplicates))
                issues.Add(new("DUPLICATE_ACCOUNT_NUMBER_IN_FILE", "Account number appears more than once in this file", duplicates));
            return first with { SourceRows = sourceRows, Issues = issues };
        }).ToList();

        var valid = entries.Where(x => !x.Issues.Any(i => i.Severity == IssueSeverity.Error)).Select(x => x.Identity).ToArray();
        if (valid.Length > 0)
        {
            var existing = await gateway.FindExistingAsync(realmId, entity, valid, ct);
            var names = existing.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var numbers = existing.Select(x => x.AccountNumber).Where(x => !string.IsNullOrEmpty(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var issues = entry.Issues.ToList();
                if (names.Contains(entry.Name))
                    issues.Add(new("DUPLICATE_NAME_IN_QBO", "This name is already used in QBO", entry.SourceRows));
                if (entry.Account?.Number is { Length: > 0 } number && numbers.Contains(number))
                    issues.Add(new("DUPLICATE_ACCOUNT_NUMBER_IN_QBO", "This account number is already used in QBO", entry.SourceRows));
                entries[i] = entry with { Issues = issues };
            }
        }

        var saved = await store.SaveCatalogPreviewAsync(operatorId, realmId, entity, Path.GetFileName(fileName), hash, entries, ct);
        return new(saved.JobId, saved.PreviewVersion, entity.ToString(), document.SheetNames, document.Headers, ignored, entries);
    }

    private PreparedCatalogEntry Parse(SourceRow row, CatalogEntity entity, IReadOnlyList<CatalogAccount> accounts,
        bool inventoryEnabled, string[] ignored, bool ignoreUnsupportedFields)
    {
        var source = new[] { row.Number };
        var issues = new List<InvoiceIssue>();
        string Get(string field) => row.Get(field);
        void Error(string code, string message) => issues.Add(new(code, message, source));
        var name = Get("Name");
        if (name.Length is 0 or > 100 || name.Any(c => c is ':' or '"' || char.IsControl(c)))
            Error("NAME_INVALID", "Name must be 1 to 100 characters, without colons, double quotes, or control characters");
        var active = Boolean("Active") ?? true;
        foreach (var field in ignored.Where(field => Get(field).Length > 0))
        {
            var accounting = UnsupportedAccountingFields.Contains(field);
            // Hierarchy and opening balances must never be dropped from an import.
            var mandatory = NonDiscardableFields.Contains(field);
            issues.Add(new(accounting ? "UNSUPPORTED_ACCOUNTING_FIELD" : "IGNORED_COLUMN", $"{entity} import does not map {field}", source,
                accounting && (mandatory || !ignoreUnsupportedFields) ? IssueSeverity.Error : IssueSeverity.Warning));
        }
        if (entity == CatalogEntity.Account)
        {
            var accountType = AccountTypes.FirstOrDefault(x => Normalize(x) == Normalize(Get("AccountType")));
            if (accountType is null) Error("ACCOUNT_TYPE_INVALID", "Choose a supported posting AccountType");
            var rawSubtype = Get("AccountSubType");
            var subtype = rawSubtype.Length == 0 ? null : gateway.NormalizeAccountSubtype(rawSubtype);
            if (rawSubtype.Length > 0 && subtype is null) Error("ACCOUNT_SUBTYPE_INVALID", "AccountSubType is not recognized");
            var number = Get("AccountNumber");
            if (number.Length > 20 || number.Any(c => c == ':' || char.IsControl(c)))
                Error("ACCOUNT_NUMBER_INVALID", "AccountNumber must fit within 20 characters and cannot contain a colon or control characters");
            return new(name, active, null, new(accountType ?? "", subtype, number, Get("Description")), source, issues);
        }

        var type = Normalize(Get("Type")) switch { "SERVICE" => "Service", "NONINVENTORY" => "NonInventory", "INVENTORY" => "Inventory", _ => "" };
        if (type.Length == 0) Error("ITEM_TYPE_INVALID", "Type must be Service, NonInventory, or Inventory");
        var inventory = type == "Inventory";
        var price = Number("UnitPrice");
        var cost = Number("PurchaseCost");
        var quantity = Number("QtyOnHand");
        DateOnly? inventoryDate = null;
        var dateText = Get("InvStartDate");
        if (dateText.Length > 0)
        {
            if (DateOnly.TryParseExact(dateText, ["yyyy-MM-dd", "M/d/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                inventoryDate = date;
            else Error("INVENTORY_DATE_INVALID", "InvStartDate must be a valid ISO or US date");
        }
        if (inventory)
        {
            if (!inventoryEnabled) Error("INVENTORY_DISABLED", "Enable inventory tracking in the QBO company before importing inventory");
            if (quantity is null || inventoryDate is null || Get("InvAssetAccount").Length == 0)
                Error("INVENTORY_FIELDS_REQUIRED", "Inventory requires QtyOnHand, InvStartDate and InvAssetAccount");
            if (quantity > 0 && cost is null)
                Error("INVENTORY_COST_REQUIRED", "Supply PurchaseCost when the opening quantity is above zero");
        }
        else if (Get("QtyOnHand").Length > 0 || dateText.Length > 0 || Get("InvAssetAccount").Length > 0)
            Error("INVENTORY_FIELDS_NOT_ALLOWED", "Inventory opening fields are only supported for Inventory items");

        var income = Resolve("IncomeAccount", true, account => inventory
            ? account.Type == "Income" && account.SubType == "SalesOfProductIncome"
            : account.Type is "Income" or "OtherIncome");
        var expense = Resolve("ExpenseAccount", inventory || cost is not null || Get("PurchaseDescription").Length > 0, account =>
            inventory ? account.Type == "CostofGoodsSold" : account.Type is "CostofGoodsSold" or "Expense" or "OtherExpense");
        var asset = inventory ? Resolve("InvAssetAccount", false, account =>
            account.Type == "OtherCurrentAsset" && account.SubType == "Inventory") : null;
        return new(name, active, new(type, Get("SKU"), Get("SalesDescription"), Get("PurchaseDescription"), price, cost,
            Boolean("Taxable"), income, expense, asset, quantity, inventoryDate), null, source, issues);

        bool? Boolean(string field) => Get(field).ToUpperInvariant() switch
        {
            "" => null,
            "TRUE" or "Y" or "YES" or "1" => true,
            "FALSE" or "N" or "NO" or "0" => false,
            _ => InvalidBoolean(field)
        };

        bool? InvalidBoolean(string field)
        {
            Error("BOOLEAN_INVALID", $"{field} must be true/false or Y/N");
            return null;
        }

        decimal? Number(string field)
        {
            var text = Get(field);
            if (text.Length == 0) return null;
            if (decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) return value;
            Error("NUMBER_INVALID", $"{field} must be a nonnegative decimal");
            return null;
        }

        string? Resolve(string field, bool required, Func<CatalogAccount, bool> allowed)
        {
            var text = Get(field);
            if (text.Length == 0)
            {
                if (required) Error("ACCOUNT_REFERENCE_REQUIRED", $"{field} is required");
                return null;
            }
            var found = accounts.Where(x => text.Equals(text.Contains(':') ? x.FullName : x.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (found.Length == 1 && allowed(found[0])) return found[0].Id;
            Error("ACCOUNT_REFERENCE_INVALID", $"{field} must match one active QBO account of the required type");
            return null;
        }
    }

    private static string Normalize(string value) =>
        string.Concat(value.Where(character => !char.IsWhiteSpace(character) && character != '-')).ToUpperInvariant();
}
