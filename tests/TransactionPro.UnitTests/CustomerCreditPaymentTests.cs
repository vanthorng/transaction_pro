using System.Text;
using System.Text.Json;
using Payment = Intuit.Ipp.Data.Payment;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class CustomerCreditPaymentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupedCreditMemosLeaveOnlyTheCashRemainder(bool creditOnly)
    {
        using var input = Csv(
            $"PAY-201,11,5,{(creditOnly ? "" : "8")},2026-12-12,60,71,{(creditOnly ? 60 : 15)}",
            $"pay-201,12,,,,40,78,{(creditOnly ? 40 : 10)}");
        var store = new PreviewStore();
        var preview = await new PreviewPaymentImports(new TabularReader(), new Gateway(), store)
            .ExecuteAsync("operator", "realm", PaymentImportEntity.Payment, "payments.csv", input, null, default);

        var group = Assert.Single(preview.Documents);
        Assert.Empty(group.Issues);
        Assert.Equal(100m, group.Amount);
        Assert.Equal(creditOnly ? 100m : 25m, group.CreditAmount);
        var received = creditOnly ? 0m : 75m;
        var response = JsonSerializer.SerializeToElement(group);
        Assert.Equal(received, response.GetProperty("ReceivedAmount").GetDecimal());
        Assert.Equal("78", response.GetProperty("Allocations")[1].GetProperty("CreditMemoId").GetString());
        Assert.Equal(80m, response.GetProperty("Allocations")[1].GetProperty("AvailableCredit").GetDecimal());
        var persisted = JsonSerializer.Deserialize<PreparedPayment>(JsonSerializer.Serialize(Assert.Single(store.Payments)))!;
        var request = Assert.IsType<Payment>(IntuitQboGateway.BuildRecordedPayment(PaymentImportEntity.Payment, persisted));
        using var payload = JsonDocument.Parse(new JsonObjectSerializer().Serialize(request));
        var wire = payload.RootElement;
        Assert.Equal(received, wire.GetProperty("TotalAmt").GetDecimal());
        Assert.False(wire.GetProperty("ProcessPayment").GetBoolean());
        Assert.Equal(!creditOnly, wire.TryGetProperty("DepositToAccountRef", out _));
        Assert.Equal(new[] { "Invoice", "Invoice", "CreditMemo", "CreditMemo" },
            wire.GetProperty("Line").EnumerateArray().Select(line => line.GetProperty("LinkedTxn")[0].GetProperty("TxnType").GetString()));
        Assert.Equal(new[] { 60m, 40m, creditOnly ? 60m : 15m, creditOnly ? 40m : 10m },
            wire.GetProperty("Line").EnumerateArray().Select(line => line.GetProperty("Amount").GetDecimal()));
        Assert.True(IntuitQboGateway.MatchesCustomerPayment(request, persisted));
        request.PaymentRefNum = null;
        Assert.Equal(creditOnly, IntuitQboGateway.MatchesCustomerPayment(request, persisted));
        request.PaymentRefNum = persisted.RefNumber;
        request.TxnDate = request.TxnDate.AddDays(1);
        Assert.False(IntuitQboGateway.MatchesCustomerPayment(request, persisted));
        Assert.True(IntuitQboGateway.MatchesPaymentAllocations(request.Line.Reverse().ToArray(), PaymentImportEntity.Payment, persisted));
        request.Line[2].Amount = 5m;
        Assert.False(IntuitQboGateway.MatchesPaymentAllocations(request.Line, PaymentImportEntity.Payment, persisted));
    }

    [Theory]
    [InlineData("8", "71", "", "INVALID_CREDIT_MEMO")]
    [InlineData("8", "71", "41", "INVALID_CREDIT_MEMO")]
    [InlineData("", "72", "5", "INVALID_ID")]
    [InlineData("8", "72", "6", "CREDIT_MEMO_EXCEEDS_BALANCE")]
    [InlineData("8", "73", "5", "CREDIT_MEMO_DATE_INVALID")]
    [InlineData("8", "74", "5", "INCOMPLETE_CREDIT_MEMO")]
    [InlineData("8", "75", "5", "CREDIT_MEMO_NOT_FOUND")]
    [InlineData("8", "76", "5", "CREDIT_MEMO_CUSTOMER_MISMATCH")]
    [InlineData("8", "77", "5", "DUPLICATE_CREDIT_MEMO")]
    public async Task InvalidCreditOnOneRowBlocksTheGroup(string account, string creditId, string amount, string issue)
    {
        using var input = Csv($"PAY-202,11,5,{account},2026-12-12,60,77,15", $"pay-202,12,,,,40,{creditId},{amount}");
        var preview = await new PreviewPaymentImports(new TabularReader(), new Gateway(), new PreviewStore())
            .ExecuteAsync("operator", "realm", PaymentImportEntity.Payment, "payments.csv", input, null, default);
        Assert.Contains(Assert.Single(preview.Documents).Issues, x => x.Code == issue && x.Rows.Contains(3));
    }

    [Fact]
    public void CreditMemoSnapshotUsesRemainingCreditAndNeverSubstitutesTotal()
    {
        var memo = new Intuit.Ipp.Data.CreditMemo
        {
            CustomerRef = new Intuit.Ipp.Data.ReferenceType { Value = "5" }, SyncToken = "2",
            TxnDate = new DateTime(2026, 12, 1), TxnDateSpecified = true,
            RemainingCredit = 15m, RemainingCreditSpecified = true, TotalAmt = 100m, TotalAmtSpecified = true
        };
        Assert.Equal(new CreditMemoTarget("5", "2", 15m, new(2026, 12, 1)), IntuitQboGateway.MapCreditMemoTarget(memo));
        memo.RemainingCreditSpecified = false;
        Assert.Null(IntuitQboGateway.MapCreditMemoTarget(memo)!.RemainingCredit);
        memo.status = Intuit.Ipp.Data.EntityStatusEnum.Deleted;
        memo.statusSpecified = true;
        Assert.Null(IntuitQboGateway.MapCreditMemoTarget(memo));
    }

    private static MemoryStream Csv(params string[] rows) => new(Encoding.UTF8.GetBytes(
        "RefNumber,InvoiceId,CustomerId,AccountId,TxnDate,Amount,CreditMemoId,CreditAmount\n" + string.Join('\n', rows)));

    private sealed class PreviewStore : IPaymentPreviewStore
    {
        public IReadOnlyList<PreparedPayment> Payments { get; private set; } = [];

        public Task<(Guid JobId, int PreviewVersion)> SavePaymentPreviewAsync(string operatorId, string realmId,
            PaymentImportEntity entity, string fileName, string fileSha256, IReadOnlyList<PreparedPayment> documents, CancellationToken ct)
        {
            Payments = documents;
            return Task.FromResult((Guid.NewGuid(), 1));
        }
    }

    private sealed class Gateway : IPaymentImportGateway
    {
        public Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct) => Task.FromResult(true);
        public Task<PaymentTarget?> ReadPaymentTargetAsync(string realmId, PaymentImportEntity entity, string id,
            bool requireSourcePayableAccount, CancellationToken ct) => Task.FromResult<PaymentTarget?>(new("5", "0", 100m, null));
        public Task<CreditMemoTarget?> ReadCreditMemoTargetAsync(string realmId, string id, CancellationToken ct) =>
            Task.FromResult<CreditMemoTarget?>(id switch
            {
                "72" => new("5", "0", 5m, new(2026, 12, 1)),
                "73" => new("5", "0", 80m, new(2026, 12, 13)),
                "74" => new("5", "0", null, new(2026, 12, 1)),
                "75" => null,
                "76" => new("6", "0", 80m, new(2026, 12, 1)),
                _ => new("5", "0", 80m, new(2026, 12, 1))
            });
        public Task<VendorCreditTarget?> ReadVendorCreditTargetAsync(string realmId, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> IsPaymentAccountEligibleAsync(string realmId, PaymentImportEntity entity, string id, BillPaymentPayType payType,
            CancellationToken ct) => Task.FromResult(id == "8");
        public Task<bool> PaymentReferenceExistsAsync(string realmId, PaymentImportEntity entity, string payeeId, string reference,
            CancellationToken ct) => Task.FromResult(false);
        public Task<string> CreateRecordedPaymentAsync(string realmId, PaymentImportEntity entity, PreparedPayment payment,
            CancellationToken ct) => throw new NotSupportedException();
    }

}
