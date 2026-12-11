using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitCatalogFactoryTests
{
    [Fact]
    public void InventoryItemMapsOpeningFieldsAndExplicitZeroAmounts()
    {
        var entry = new PreparedCatalogEntry("Parts", true,
            new("Inventory", "A1", "Sell", "Buy", 0m, 4m, false, "sales", "cost", "asset", 0m, new DateOnly(2026, 11, 1)),
            null, [2], []);
        var item = IntuitCatalogFactory.BuildItem(entry);
        Assert.Equal(ItemTypeEnum.Inventory, item.Type);
        Assert.True(item.TrackQtyOnHand);
        Assert.True(item.QtyOnHandSpecified);
        Assert.Equal(0m, item.QtyOnHand);
        Assert.Equal("asset", item.AssetAccountRef.Value);
        Assert.Equal("sales", item.IncomeAccountRef.Value);
        Assert.Equal("cost", item.ExpenseAccountRef.Value);
        Assert.True(item.InvStartDateSpecified);
        Assert.Equal(new DateTime(2026, 11, 1), item.InvStartDate);
        Assert.True(item.UnitPriceSpecified);
        Assert.True(item.TaxableSpecified);
        Assert.False(item.Taxable);

        var service = IntuitCatalogFactory.BuildItem(entry with
        {
            Item = entry.Item! with { Type = "Service", AssetAccountId = null, QuantityOnHand = null, InventoryStartDate = null }
        });
        Assert.False(service.TrackQtyOnHandSpecified);
        Assert.False(service.QtyOnHandSpecified);
        Assert.False(service.InvStartDateSpecified);
    }

    [Fact]
    public void AccountUsesQboTypeAndPreservesLeadingZeros()
    {
        var gateway = new IntuitQboGateway(null!, null!);
        Assert.Equal("Checking", gateway.NormalizeAccountSubtype("checking"));
        Assert.Equal("SalesOfProductIncome", gateway.NormalizeAccountSubtype("Sales of Product Income"));
        Assert.Null(gateway.NormalizeAccountSubtype("invalid"));
        var entry = new PreparedCatalogEntry("Operating", true, null,
            new("Bank", "Checking", "0020", "Operating account"), [2], []);
        var account = IntuitCatalogFactory.BuildAccount(entry);
        Assert.Equal(AccountTypeEnum.Bank, account.AccountType);
        Assert.True(account.AccountTypeSpecified);
        Assert.Equal("Checking", account.AccountSubType);
        Assert.Equal("0020", account.AcctNum);
    }
}
