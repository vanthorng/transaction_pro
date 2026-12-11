using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitContactFactoryTests
{
    [Fact]
    public void MapsContactFieldsAndAddressesToIntuitEntities()
    {
        var details = new ContactDetails("Acme", "Acme Inc", "", "An", "", "Lee", "", "Acme Payee",
            "an@example.test", "0123456", "", "", "0123457", "https://example.test", "Customer note", false,
            new("Billing street", "", "", "", "Phnom Penh", "", "12000", "KH"),
            new("Shipping street", "", "", "", "Phnom Penh", "", "12000", "KH"));

        var customer = IntuitContactFactory.BuildCustomer(details);
        Assert.Equal("Acme", customer.DisplayName);
        Assert.Equal("an@example.test", customer.PrimaryEmailAddr.Address);
        Assert.Equal("Billing street", customer.BillAddr.Line1);
        Assert.Equal("Shipping street", customer.ShipAddr.Line1);
        Assert.Equal("Customer note", customer.Notes);
        Assert.True(customer.ActiveSpecified);
        Assert.False(customer.Active);

        var vendor = IntuitContactFactory.BuildVendor(details);
        Assert.Equal("Acme Payee", vendor.PrintOnCheckName);
        Assert.Equal("Acme Inc", vendor.CompanyName);
        Assert.Equal("0123457", vendor.AlternatePhone.FreeFormNumber);
        Assert.Equal("KH", vendor.BillAddr.Country);
        Assert.Null(vendor.Mobile);
    }
}
