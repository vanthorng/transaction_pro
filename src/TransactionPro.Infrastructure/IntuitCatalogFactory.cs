using Intuit.Ipp.Data;
using TransactionPro.Application;

namespace TransactionPro.Infrastructure;

public static class IntuitCatalogFactory
{
    public static Account BuildAccount(PreparedCatalogEntry entry)
    {
        var account = entry.Account ?? throw new ArgumentException("Account details are required", nameof(entry));
        return new Account
        {
            Name = entry.Name,
            AccountType = Enum.Parse<AccountTypeEnum>(account.Type, ignoreCase: true),
            AccountTypeSpecified = true,
            AccountSubType = account.SubType,
            AcctNum = Optional(account.Number),
            Description = Optional(account.Description),
            Active = entry.Active,
            ActiveSpecified = true
        };
    }

    public static Item BuildItem(PreparedCatalogEntry entry)
    {
        var item = entry.Item ?? throw new ArgumentException("Item details are required", nameof(entry));
        var inventory = item.Type == "Inventory";
        return new Item
        {
            Name = entry.Name,
            Type = Enum.Parse<ItemTypeEnum>(item.Type),
            TypeSpecified = true,
            Sku = Optional(item.Sku),
            Active = entry.Active,
            ActiveSpecified = true,
            Description = Optional(item.SalesDescription),
            PurchaseDesc = Optional(item.PurchaseDescription),
            UnitPrice = item.UnitPrice ?? 0,
            UnitPriceSpecified = item.UnitPrice is not null,
            PurchaseCost = item.PurchaseCost ?? 0,
            PurchaseCostSpecified = item.PurchaseCost is not null,
            Taxable = item.Taxable ?? false,
            TaxableSpecified = item.Taxable is not null,
            IncomeAccountRef = Ref(item.IncomeAccountId),
            ExpenseAccountRef = Ref(item.ExpenseAccountId),
            AssetAccountRef = Ref(item.AssetAccountId),
            TrackQtyOnHand = inventory,
            TrackQtyOnHandSpecified = inventory,
            QtyOnHand = item.QuantityOnHand ?? 0,
            QtyOnHandSpecified = inventory && item.QuantityOnHand is not null,
            InvStartDate = item.InventoryStartDate?.ToDateTime(TimeOnly.MinValue) ?? default,
            InvStartDateSpecified = inventory && item.InventoryStartDate is not null
        };
    }

    private static string? Optional(string value) => value.Length == 0 ? null : value;
    private static ReferenceType? Ref(string? id) => string.IsNullOrEmpty(id) ? null : new() { Value = id };
}
