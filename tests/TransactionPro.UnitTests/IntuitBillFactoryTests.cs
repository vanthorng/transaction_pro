using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitBillFactoryTests
{
    [Fact]
    public void BuildsVendorBillWithItemExpenseTermAndRegionalTax()
    {
        var bill = IntuitBillFactory.Build(new PreparedBill("B-7", "Acme", "vendor-id",
            new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30), "payable-id", "term-id", "Note",
            Region.NonUS, "TaxInclusive",
            [new("expense-id", false, "Expenses", 12m, null, null, "tax-id", 2),
             new("item-id", true, "Parts", 15m, 2m, 7.5m, "tax-id", 3)], [2, 3], []));

        Assert.Equal("B-7", bill.DocNumber);
        Assert.Equal("vendor-id", bill.VendorRef.Value);
        Assert.Equal("payable-id", bill.APAccountRef.Value);
        Assert.Equal("term-id", bill.SalesTermRef.Value);
        Assert.True(bill.DueDateSpecified);
        Assert.Equal(new DateTime(2026, 11, 30), bill.DueDate);
        Assert.True(bill.GlobalTaxCalculationSpecified);
        Assert.Equal(GlobalTaxCalculationEnum.TaxInclusive, bill.GlobalTaxCalculation);
        Assert.Equal(LineDetailTypeEnum.AccountBasedExpenseLineDetail, bill.Line[0].DetailType);
        var expense = Assert.IsType<AccountBasedExpenseLineDetail>(bill.Line[0].AnyIntuitObject);
        Assert.Equal("expense-id", expense.AccountRef.Value);
        Assert.Equal("tax-id", expense.TaxCodeRef.Value);
        Assert.Equal(LineDetailTypeEnum.ItemBasedExpenseLineDetail, bill.Line[1].DetailType);
        var item = Assert.IsType<ItemBasedExpenseLineDetail>(bill.Line[1].AnyIntuitObject);
        Assert.Equal("item-id", item.ItemRef.Value);
        Assert.Equal(2m, item.Qty);
        Assert.Equal(7.5m, Assert.IsType<decimal>(item.AnyIntuitObject));
        Assert.Equal(15m, bill.Line[1].Amount);
    }
}
