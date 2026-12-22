using TransactionPro.Application;

namespace TransactionPro.UnitTests;

public sealed class ExportSpecTests
{
    [Theory]
    [InlineData("bill", "Bill", "VendorId", true)]
    [InlineData("salesreceipt", "SalesReceipt", "DepositToAccountId", true)]
    [InlineData("creditmemo", "CreditMemo", "Balance", true)]
    [InlineData("estimate", "Estimate", "ExpirationDate", true)]
    [InlineData("purchaseorder", "PurchaseOrder", "POStatus", true)]
    [InlineData("payment", "Payment", "PaymentRefNum", true)]
    [InlineData("billpayment", "BillPayment", "BankAccountId", true)]
    [InlineData("journalentry", "JournalEntry", "DocNumber", true)]
    [InlineData("deposit", "Deposit", "DepositToAccountId", true)]
    [InlineData("refundreceipt", "RefundReceipt", "DepositToAccountId", true)]
    [InlineData("vendorcredit", "VendorCredit", "VendorId", true)]
    [InlineData("transfer", "Transfer", "FromAccountId", true)]
    [InlineData("timeactivity", "TimeActivity", "WorkerId", true)]
    [InlineData("class", "Class", "Name", false)]
    [InlineData("department", "Department", "Name", false)]
    [InlineData("employee", "Employee", "DisplayName", false)]
    [InlineData("term", "Term", "DueDays", false)]
    [InlineData("vendor", "Vendor", "PrimaryEmail", false)]
    [InlineData("item", "Item", "IncomeAccountId", false)]
    [InlineData("account", "Account", "AccountType", false)]
    public void EntitiesExposeCanonicalFieldsAndDateFilteringSupport(string input, string entity, string field, bool dateFilter)
    {
        Assert.True(ExportSpec.TryCreate(input, [field.ToLowerInvariant()], out var spec));
        Assert.Equal(entity, spec!.Entity);
        Assert.Equal([field], spec.Fields);
        Assert.Equal(dateFilter, spec.AcceptsDateRange(new DateOnly(2026, 1, 1), null));
        Assert.True(spec.AcceptsDateRange(null, null));
        var day = new DateOnly(2026, 1, 1);
        Assert.Equal(dateFilter, spec.AcceptsDateRange(null, day));
        Assert.Equal(dateFilter, spec.AcceptsDateRange(day, day));
        Assert.False(spec.AcceptsDateRange(day.AddDays(1), day));
    }

    [Fact]
    public void UnsupportedEntityOrFieldIsRejected()
    {
        Assert.False(ExportSpec.TryCreate("BankStatement", ["Id"], out _));
        Assert.False(ExportSpec.TryCreate("Employee", ["SSN"], out _));
        Assert.False(ExportSpec.TryCreate("Deposit", ["DocNumber"], out _));
        Assert.False(ExportSpec.TryCreate("Payment", ["ProcessPayment"], out _));
        Assert.False(ExportSpec.TryCreate("BillPayment", ["CreditCardPayment"], out _));
        Assert.False(ExportSpec.TryCreate("Invoice", ["PasswordHash"], out _));
        Assert.False(ExportSpec.TryCreate("CreditMemo", ["DepositToAccountId"], out _));
        Assert.False(ExportSpec.TryCreate("SalesReceipt", ["CreditCardPayment"], out _));
        Assert.False(ExportSpec.TryCreate("Estimate", ["APAccountId"], out _));
        Assert.False(ExportSpec.TryCreate("PurchaseOrder", ["ExpirationDate"], out _));
        Assert.True(ExportSpec.TryCreate("Invoice", ["Id", "DocNumber"], out var spec));
        Assert.Equal(["Id", "DocNumber"], spec!.Fields);
    }
}
