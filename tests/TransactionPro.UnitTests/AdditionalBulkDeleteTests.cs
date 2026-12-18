using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class AdditionalBulkDeleteTests
{
    [Theory]
    [InlineData(BulkEntity.RefundReceipt, null)]
    [InlineData(BulkEntity.VendorCredit, 100)]
    [InlineData(BulkEntity.Transfer, null)]
    public void EligibleRecordsAreDeleteOnlyAndShowTheFieldsUsedToConfirm(BulkEntity entity, int? balance)
    {
        var record = Transaction(balance);
        Assert.True(BulkAction.IsDelete(entity));
        var candidate = BulkDelete.Preview(entity, record.Id, record);
        Assert.Equal("Eligible", candidate.Row.Status);
        Assert.Null(BulkDelete.Recheck(entity, candidate, record));
        var changed = record with { Total = 101m, Balance = balance.HasValue ? 101m : null };
        Assert.Equal("changed_since_preview", BulkDelete.Recheck(entity, candidate, changed));
    }

    [Fact]
    public void AppliedCreditsAndIncompleteTransfersAreBlocked()
    {
        var credit = Transaction(25);
        Assert.Equal("applied_payment_or_credit", BulkDelete.EligibilityIssue(BulkEntity.VendorCredit, credit));
        Assert.Equal("incomplete_transaction", BulkDelete.EligibilityIssue(BulkEntity.VendorCredit, credit with { Balance = null }));

        var transfer = Transaction(null);
        Assert.Equal("incomplete_transfer_accounts", BulkDelete.EligibilityIssue(BulkEntity.Transfer, transfer with { FromAccountId = null }));
        Assert.Equal("incomplete_transfer_accounts", BulkDelete.EligibilityIssue(BulkEntity.Transfer, transfer with { ToAccountId = transfer.FromAccountId }));
        Assert.Equal("linked_transaction", BulkDelete.EligibilityIssue(BulkEntity.Transfer, transfer with { HasLinks = true }));
    }

    [Fact]
    public void CardRefundsAndCreditsWithLineLinksAreBlocked()
    {
        var refund = new RefundReceipt
        {
            Id = "21", SyncToken = "0", DocNumber = "RR-1", TxnDate = new DateTime(2026, 12, 18), TxnDateSpecified = true,
            TotalAmt = 100m, TotalAmtSpecified = true, DepositToAccountRef = new ReferenceType { Value = "31" }
        };
        var snapshot = IntuitQboGateway.MapRefundReceiptForDelete(refund);
        Assert.Equal("31", snapshot.DepositAccountId);
        Assert.Null(BulkDelete.EligibilityIssue(BulkEntity.RefundReceipt, snapshot));
        refund.AnyIntuitObject = new CreditCardPayment();
        Assert.Equal("processed_refund", BulkDelete.EligibilityIssue(BulkEntity.RefundReceipt,
            IntuitQboGateway.MapRefundReceiptForDelete(refund)));

        var credit = new VendorCredit
        {
            Id = "21", SyncToken = "0", TxnDate = refund.TxnDate, TxnDateSpecified = true,
            TotalAmt = 100m, TotalAmtSpecified = true, Balance = 100m, BalanceSpecified = true,
            Line = [new Line { LinkedTxn = [new LinkedTxn { TxnId = "15", TxnType = "BillPayment" }] }]
        };
        Assert.Equal("linked_transaction", BulkDelete.EligibilityIssue(BulkEntity.VendorCredit,
            IntuitQboGateway.MapVendorCreditForDelete(credit)));
    }

    [Fact]
    public void TransferDeleteKeepsTheReadPayloadAndRejectsAStaleVersion()
    {
        var transfer = new Transfer
        {
            Id = "21", SyncToken = "0", TxnDate = new DateTime(2026, 12, 18), TxnDateSpecified = true,
            FromAccountRef = new ReferenceType { Value = "31" }, ToAccountRef = new ReferenceType { Value = "32" },
            Amount = 100m, AmountSpecified = true, PrivateNote = "Accounting memo"
        };
        Assert.Same(transfer, IntuitQboGateway.ValidateTransferForDelete(transfer, "21", "0"));
        Assert.Throws<QboRejectedException>(() => IntuitQboGateway.ValidateTransferForDelete(transfer, "21", "1"));
        transfer.LinkedTxn = [new LinkedTxn { TxnId = "15", TxnType = "Deposit" }];
        Assert.Throws<QboRejectedException>(() => IntuitQboGateway.ValidateTransferForDelete(transfer, "21", "0"));
    }

    private static DeleteTransaction Transaction(int? balance) =>
        new("21", "0", "REF-1", new DateOnly(2026, 12, 18), "Acme", 100m, balance, "USD", false,
            DepositAccountId: "31", FromAccountId: "31", ToAccountId: "32");
}
