using Intuit.Ipp.Data;
using TransactionPro.Application;

namespace TransactionPro.Infrastructure;

public static class IntuitContactFactory
{
    public static Customer BuildCustomer(ContactDetails contact) => new()
    {
        DisplayName = contact.DisplayName,
        CompanyName = Optional(contact.CompanyName),
        Title = Optional(contact.Title),
        GivenName = Optional(contact.FirstName),
        MiddleName = Optional(contact.MiddleName),
        FamilyName = Optional(contact.LastName),
        Suffix = Optional(contact.Suffix),
        PrintOnCheckName = Optional(contact.PrintOnCheckName),
        PrimaryEmailAddr = Email(contact.Email),
        PrimaryPhone = Phone(contact.Phone),
        Mobile = Phone(contact.Mobile),
        Fax = Phone(contact.Fax),
        AlternatePhone = Phone(contact.OtherPhone),
        WebAddr = Web(contact.Website),
        BillAddr = Address(contact.BillingAddress),
        ShipAddr = Address(contact.ShippingAddress),
        Notes = Optional(contact.Notes),
        Active = contact.Active,
        ActiveSpecified = true
    };

    public static Vendor BuildVendor(ContactDetails contact) => new()
    {
        DisplayName = contact.DisplayName,
        CompanyName = Optional(contact.CompanyName),
        Title = Optional(contact.Title),
        GivenName = Optional(contact.FirstName),
        MiddleName = Optional(contact.MiddleName),
        FamilyName = Optional(contact.LastName),
        Suffix = Optional(contact.Suffix),
        PrintOnCheckName = Optional(contact.PrintOnCheckName),
        PrimaryEmailAddr = Email(contact.Email),
        PrimaryPhone = Phone(contact.Phone),
        Mobile = Phone(contact.Mobile),
        Fax = Phone(contact.Fax),
        AlternatePhone = Phone(contact.OtherPhone),
        WebAddr = Web(contact.Website),
        BillAddr = Address(contact.BillingAddress),
        Active = contact.Active,
        ActiveSpecified = true
    };

    private static string? Optional(string value) => value.Length == 0 ? null : value;
    private static EmailAddress? Email(string value) => value.Length == 0 ? null : new() { Address = value };
    private static TelephoneNumber? Phone(string value) => value.Length == 0 ? null : new() { FreeFormNumber = value };
    private static WebSiteAddress? Web(string value) => value.Length == 0 ? null : new() { URI = value };
    private static PhysicalAddress? Address(ContactAddress? address) => address is null ? null : new()
    {
        Line1 = Optional(address.Line1), Line2 = Optional(address.Line2), Line3 = Optional(address.Line3),
        Line4 = Optional(address.Line4), City = Optional(address.City),
        CountrySubDivisionCode = Optional(address.State), PostalCode = Optional(address.PostalCode), Country = Optional(address.Country)
    };
}
