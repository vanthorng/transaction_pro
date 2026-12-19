using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitAdditionalImportTests
{
    private static readonly DateOnly Date = new(2026, 12, 18);

    [Fact]
    public void RefundReceiptRecordsTheFundingAccountAndReferenceWithoutRequestingPaymentOrPrinting()
    {
        var source = new PreparedSalesDocument("RR-1", "101", Date, Region.US,
            [new("5", "Service", 1, 25.50m, 25.50m, "NON", 2)], [2], [], "", "40", "Recorded refund",
            PaymentRefNumber: "CH-10", RefundAccountName: "Checking");
        var receipt = Assert.IsType<RefundReceipt>(IntuitSalesDocumentFactory.Build(SalesDocumentEntity.RefundReceipt, source));
        Assert.Equal("RR-1", receipt.DocNumber);
        Assert.Equal("101", receipt.CustomerRef.Value);
        Assert.Equal("40", receipt.DepositToAccountRef.Value);
        Assert.Equal("CH-10", receipt.PaymentRefNum);
        Assert.False(receipt.PrintStatusSpecified);
        Assert.False(receipt.PaymentTypeSpecified);
        Assert.Null(receipt.PaymentMethodRef);
        Assert.Null(receipt.LinkedTxn);
        Assert.Equal(25.50m, Assert.Single(receipt.Line).Amount);
    }

    [Fact]
    public void VendorCreditBuildsPositiveExpenseAndItemLinesWithoutApplyingTheCredit()
    {
        var source = new PreparedBill("VC-1", "Acme", "201", Date, null, "9", null, "", Region.NonUS, "TaxExcluded",
            [new("51", false, "Office", 25.50m, null, null, "7", 2),
             new("12", true, "Service", 15m, 1, 15m, "7", 3)], [2, 3], []);
        var credit = IntuitBillFactory.BuildVendorCredit(source);
        Assert.Equal("VC-1", credit.DocNumber);
        Assert.Equal("201", credit.VendorRef.Value);
        Assert.Equal("9", credit.APAccountRef.Value);
        Assert.True(credit.GlobalTaxCalculationSpecified);
        Assert.Null(credit.LinkedTxn);
        Assert.IsType<AccountBasedExpenseLineDetail>(credit.Line[0].AnyIntuitObject);
        Assert.IsType<ItemBasedExpenseLineDetail>(credit.Line[1].AnyIntuitObject);
        Assert.Equal(new[] { 25.50m, 15m }, credit.Line.Select(line => line.Amount));
    }

    [Theory]
    [InlineData("Expense", "Check")]
    [InlineData("CreditCardCredit", "CreditCard")]
    public void PurchaseSamplesExposePaymentAccountAndDirection(string entity, string paymentType)
    {
        var workbook = Assert.Single(ImportSamples.All, sample => sample.Entity == entity);
        Assert.Equal("any", workbook.Region);
        Assert.Contains("PaymentAccountId", workbook.Headers);
        Assert.Contains("ExpenseAccountId", workbook.Headers);
        Assert.True(ExportSpec.TryCreate(entity, null, out var spec));
        Assert.True(spec!.SupportsTransactionDate);
        Assert.Contains("PaymentAccountId", spec.Fields);
        using var csv = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(ExportSamples.Write(spec)));
        var row = Assert.Single(new TabularReader().Read(csv, "export.csv", null).Rows);
        Assert.Equal(paymentType, row.Get("PaymentType"));
        Assert.Equal((entity == "CreditCardCredit").ToString(), row.Get("Credit"));
    }

    [Fact]
    public void TransferUsesDistinctAccountsAndKeepsTheImportReferenceInTheMemo()
    {
        var source = new PreparedLedgerDocument("MOVE-1", Date, "", "Between bank accounts",
            [new(2, "40", 25.50m, null, "", null, "")], 25.50m, [2], [], "41");
        var transfer = Assert.IsType<Transfer>(IntuitQboGateway.BuildLedgerDocument(LedgerImportEntity.Transfer, source, false));
        Assert.Equal(Date.ToDateTime(TimeOnly.MinValue), transfer.TxnDate);
        Assert.True(transfer.TxnDateSpecified);
        Assert.Equal("40", transfer.FromAccountRef.Value);
        Assert.Equal("41", transfer.ToAccountRef.Value);
        Assert.Equal(25.50m, transfer.Amount);
        Assert.True(transfer.AmountSpecified);
        Assert.Equal("[Ref MOVE-1] Between bank accounts", transfer.PrivateNote);
        Assert.Null(transfer.DocNumber);
        Assert.Null(transfer.LinkedTxn);
    }
}
