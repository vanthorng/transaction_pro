using Intuit.Ipp.Data;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitAdditionalUpdateTests
{
    [Theory]
    [InlineData(BulkEntity.RefundReceipt)]
    [InlineData(BulkEntity.Transfer)]
    public void SendsOnlyApprovedMemoFieldsInASparsePatch(BulkEntity entity)
    {
        var changes = new BulkUpdateChanges(PrivateNote: new("old", "new"))
        {
            CustomerMemo = entity == BulkEntity.RefundReceipt ? new("old customer memo", "new customer memo") : null
        };
        var patch = Assert.IsAssignableFrom<Transaction>(IntuitQboGateway.CreateUpdatePatch(entity, "11", "3", changes));
        Assert.Equal(entity.ToString(), patch.GetType().Name);
        Assert.True(patch.sparse);
        Assert.True(patch.sparseSpecified);
        Assert.Equal("11", patch.Id);
        Assert.Equal("3", patch.SyncToken);
        Assert.Equal("new", patch.PrivateNote);
        Assert.Null(patch.Line);
        Assert.Null(patch.LinkedTxn);
        Assert.False(patch.TxnDateSpecified);
        if (patch is RefundReceipt refund)
        {
            Assert.Equal("new customer memo", refund.CustomerMemo.Value);
            Assert.Null(refund.DepositToAccountRef);
            Assert.Null(refund.AnyIntuitObject);
        }
        if (patch is Transfer transfer)
        {
            Assert.Null(transfer.FromAccountRef);
            Assert.Null(transfer.ToAccountRef);
            Assert.False(transfer.AmountSpecified);
        }
    }

    [Fact]
    public void VendorCreditUpdateRetainsTheReadRecordAndChecksTheApprovedVersionAndNote()
    {
        var date = new DateTime(2026, 12, 18);
        var lines = new[] { new Line { Id = "1", Amount = 50, AmountSpecified = true } };
        var credit = new VendorCredit
        {
            Id = "11", SyncToken = "3", PrivateNote = "old", VendorRef = new ReferenceType { Value = "5" },
            APAccountRef = new ReferenceType { Value = "6" }, TxnDate = date, TxnDateSpecified = true,
            TotalAmt = 50, TotalAmtSpecified = true, Balance = 50, BalanceSpecified = true, Line = lines
        };
        var changes = new BulkUpdateChanges(PrivateNote: new("old", "new"));
        Assert.Throws<QboRejectedException>(() => IntuitQboGateway.PrepareVendorCreditUpdate(credit, "11", "2", changes));
        Assert.Same(credit, IntuitQboGateway.PrepareVendorCreditUpdate(credit, "11", "3", changes));
        Assert.False(credit.sparse);
        Assert.True(credit.sparseSpecified);
        Assert.Same(lines, credit.Line);
        Assert.Equal("5", credit.VendorRef.Value);
        Assert.Equal("6", credit.APAccountRef.Value);
        Assert.Equal(date, credit.TxnDate);
        Assert.Equal("new", credit.PrivateNote);
    }

    [Theory]
    [InlineData("Replacement", "[Ref MOVE-1] Replacement", null)]
    [InlineData("[Ref MOVE-1] Replacement", "[Ref MOVE-1] Replacement", null)]
    [InlineData("[Ref OTHER] Replacement", null, "transfer_reference_change")]
    [InlineData("", null, "no_changes")]
    public void TransferPreviewKeepsExistingImportReference(string note, string? expected, string? issue)
    {
        var row = new SourceRow(2, new Dictionary<string, string> { ["Id"] = "11", ["PrivateNote"] = note });
        var result = BulkUpdate.Preview(row, BulkEntity.Transfer, new UpdateRecord("11", "0", PrivateNote: "[Ref MOVE-1] Old"));
        Assert.Equal(issue, result.Row.Code);
        Assert.Equal(expected, result.Row.Changes?.PrivateNote?.After);
    }
}
