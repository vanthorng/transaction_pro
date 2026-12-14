using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public class IntuitInvoiceFactoryTests
{
    [Fact]
    public void AmountOnlyLineDoesNotInventUnitPriceOrQuantity()
    {
        var prepared = new PreparedInvoice("A", "customer-1", new DateOnly(2026,12,1), Region.US,
            [new PreparedLine("item-1", "Service", 0, 0, 25, "NON", 2)], [2], []);
        var invoice = IntuitInvoiceFactory.Build(prepared);
        var line = Assert.Single(invoice.Line);
        var detail = Assert.IsType<SalesItemLineDetail>(line.AnyIntuitObject);
        Assert.Equal(25m, line.Amount);
        Assert.False(detail.QtySpecified);
        Assert.Null(detail.AnyIntuitObject);
        Assert.Equal("NON", detail.TaxCodeRef.Value);
    }
}


