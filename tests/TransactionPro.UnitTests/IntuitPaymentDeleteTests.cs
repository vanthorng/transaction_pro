using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitPaymentDeleteTests
{
    [Fact]
    public void PaymentShowsInvoiceApplicationsAndBlocksProcessingOrOtherLinks()
    {
        var row = new Payment
        {
            Id = "2", SyncToken = "0", PaymentRefNum = "RECEIPT",
            TotalAmt = 100m, TotalAmtSpecified = true, UnappliedAmt = 25m, UnappliedAmtSpecified = true,
            Line = [Application("Invoice", "102", 50m), Application("Invoice", "101", 25m)]
        };
        var mapped = IntuitQboGateway.MapPaymentForDelete(row);
        var preview = BulkDelete.Preview(BulkEntity.Payment, "2", mapped);
        Assert.Equal("Eligible", preview.Row.Status);
        Assert.Equal(25m, preview.Row.Balance);
        Assert.Equal([new PaymentApplication("101", 25m), new PaymentApplication("102", 50m)], preview.Row.Applications);
        Assert.Equal("RECEIPT", preview.Row.DocumentNumber);

        row.ProcessPayment = true;
        Assert.Equal("processed_payment", BulkDelete.EligibilityIssue(BulkEntity.Payment, IntuitQboGateway.MapPaymentForDelete(row)));
        row.ProcessPayment = false;
        row.LinkedTxn = [new LinkedTxn { TxnId = "404", TxnType = "Deposit" }];
        Assert.Equal("unsupported_payment_links", BulkDelete.EligibilityIssue(BulkEntity.Payment, IntuitQboGateway.MapPaymentForDelete(row)));
    }

    [Fact]
    public void BillPaymentAllowsCheckApplicationsAndBlocksOtherTypesOrUnverifiedAmounts()
    {
        var row = new BillPayment
        {
            Id = "2", SyncToken = "0", TotalAmt = 50m, TotalAmtSpecified = true,
            PayType = BillPaymentTypeEnum.Check, PayTypeSpecified = true,
            AnyIntuitObject = new BillPaymentCheck { BankAccountRef = new ReferenceType { Value = "5" } },
            Line = [Application("Bill", "32", 50m)]
        };
        var mapped = IntuitQboGateway.MapBillPaymentForDelete(row);
        Assert.Null(BulkDelete.EligibilityIssue(BulkEntity.BillPayment, mapped));
        Assert.Equal(new PaymentApplication("32", 50m), Assert.Single(mapped.Applications!));
        row.Line = [Application("VendorCredit", "32", 50m)];
        Assert.Equal("unsupported_payment_links", BulkDelete.EligibilityIssue(BulkEntity.BillPayment,
            IntuitQboGateway.MapBillPaymentForDelete(row)));
        row.Line = [Application("Bill", "32", 25m)];
        Assert.Equal("unsupported_payment_links", BulkDelete.EligibilityIssue(BulkEntity.BillPayment,
            IntuitQboGateway.MapBillPaymentForDelete(row)));
        row.PayType = BillPaymentTypeEnum.CreditCard;
        Assert.Equal("unsupported_bill_payment_method", BulkDelete.EligibilityIssue(BulkEntity.BillPayment,
            IntuitQboGateway.MapBillPaymentForDelete(row)));
    }

    private static Line Application(string type, string id, decimal amount) => new()
    {
        Amount = amount, AmountSpecified = true,
        LinkedTxn = [new LinkedTxn { TxnId = id, TxnType = type }]
    };
}
