using TransactionPro.Application;

namespace TransactionPro.UnitTests;

public sealed class ExportSpecTests
{
    [Theory]
    [InlineData("bill", "Bill", "VendorId", true)]
    [InlineData("vendor", "Vendor", "PrimaryEmail", false)]
    [InlineData("item", "Item", "IncomeAccountId", false)]
    [InlineData("account", "Account", "AccountType", false)]
    public void PayablesAndReferenceEntitiesExposeCanonicalFields(string input, string entity, string field, bool dateFilter)
    {
        Assert.True(ExportSpec.TryCreate(input, [field.ToLowerInvariant()], out var spec));
        Assert.Equal(entity, spec!.Entity);
        Assert.Equal([field], spec.Fields);
        Assert.Equal(dateFilter, spec.AcceptsDateRange(new DateOnly(2026, 1, 1), null));
        Assert.True(spec.AcceptsDateRange(null, null));
    }

    [Fact]
    public void UnsupportedEntityOrFieldIsRejected()
    {
        Assert.False(ExportSpec.TryCreate("Payment", ["Id"], out _));
        Assert.False(ExportSpec.TryCreate("Invoice", ["PasswordHash"], out _));
        Assert.True(ExportSpec.TryCreate("Invoice", ["Id", "DocNumber"], out var spec));
        Assert.Equal(["Id", "DocNumber"], spec!.Fields);
    }
}
