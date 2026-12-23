using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class CreditCardBillPaymentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewValidatesFundingTypesAndDoesNotShareAccountCacheAcrossTypes(bool workbook)
    {
        var store = new CaptureStore();
        var gateway = new Accounts();
        var preview = new PreviewPaymentImports(new TabularReader(), gateway, store);
        string[][] rows = [
            ["RefNumber", "BillId", "VendorId", "AccountId", "TxnDate", "Amount", "PayType", "VendorCreditId", "CreditAmount"],
            ["BANK", "11", "5", "8", "2026-12-12", "25", "", "", ""],
            ["CARD", "12", "5", "9", "2026-12-12", "25", "creditcard", "", ""],
            ["BANK-AS-CARD", "13", "5", "8", "2026-12-12", "25", "CreditCard", "", ""],
            ["CARD-AS-BANK", "14", "5", "9", "2026-12-12", "25", "Check", "", ""],
            ["INVALID", "15", "5", "8", "2026-12-12", "25", "Cash", "", ""],
            ["NUMERIC", "16", "5", "8", "2026-12-12", "25", "1", "", ""],
            ["INACTIVE", "17", "5", "10", "2026-12-12", "25", "CreditCard", "", ""],
            ["CREDIT", "18", "5", "9", "2026-12-12", "25", "CreditCard", "71", "10"],
            ["PARTIAL-CREDIT", "19", "5", "9", "2026-12-12", "25", "CreditCard", "", "10"],
            ["EXPLICIT-CHECK", "20", "5", "8", "2026-12-12", "25", "check", "", ""]];
        using var file = Upload(rows, workbook);
        var result = await preview.ExecuteAsync("operator", "realm", PaymentImportEntity.BillPayment,
            workbook ? "bills.xlsx" : "bills.csv", file, null, default);
        Assert.Empty(Row("BANK").Issues);
        Assert.Empty(Row("CARD").Issues);
        Assert.Empty(Row("EXPLICIT-CHECK").Issues);
        AssertIssue("BANK-AS-CARD", "INVALID_ACCOUNT");
        AssertIssue("CARD-AS-BANK", "INVALID_ACCOUNT");
        AssertIssue("INVALID", "INVALID_PAY_TYPE");
        AssertIssue("NUMERIC", "INVALID_PAY_TYPE");
        AssertIssue("INACTIVE", "INVALID_ACCOUNT");
        AssertIssue("CREDIT", "CARD_VENDOR_CREDIT_UNSUPPORTED");
        AssertIssue("PARTIAL-CREDIT", "CARD_VENDOR_CREDIT_UNSUPPORTED");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Row("CARD")));
        Assert.Equal("CreditCard", json.RootElement.GetProperty("PayType").GetString());
        using var bank = JsonDocument.Parse(JsonSerializer.Serialize(Row("BANK")));
        Assert.Equal("Check", bank.RootElement.GetProperty("PayType").GetString());
        using var saved = JsonDocument.Parse(JsonSerializer.Serialize(store.Payments.Single(x => x.RefNumber == "CARD")));
        Assert.Equal("CreditCard", saved.RootElement.GetProperty("PayType").GetString());

        PaymentPreviewRow Row(string reference) => result.Documents.Single(x => x.RefNumber == reference);
        void AssertIssue(string reference, string code) => Assert.Contains(Row(reference).Issues, x => x.Code == code);
    }

    [Fact]
    public async Task OldFilesAndSavedPayloadsDefaultToCheck()
    {
        var payment = new PreparedPayment("OLD", "11", "5", "8", new(2026, 12, 12), 25, "", new("5", "0", 100, "20"), [2], []);
        var old = JsonSerializer.SerializeToNode(payment)!.AsObject();
        old.Remove("PayType");
        var restored = JsonSerializer.Deserialize<PreparedPayment>(old.ToJsonString())!;
        var request = Assert.IsType<Intuit.Ipp.Data.BillPayment>(IntuitQboGateway.BuildRecordedPayment(PaymentImportEntity.BillPayment, restored));
        Assert.Equal(Intuit.Ipp.Data.BillPaymentTypeEnum.Check, request.PayType);
        using var file = Upload([["RefNumber", "BillId", "VendorId", "AccountId", "TxnDate", "Amount"],
            ["OLD", "11", "5", "8", "2026-12-12", "25"]], false);
        var result = await new PreviewPaymentImports(new TabularReader(), new Accounts(), new CaptureStore())
            .ExecuteAsync("operator", "realm", PaymentImportEntity.BillPayment, "old.csv", file, null, default);
        Assert.Empty(Assert.Single(result.Documents).Issues);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(restored));
        Assert.Equal("Check", json.RootElement.GetProperty("PayType").GetString());
    }

    [Fact]
    public void SavedMappingAllowsPayTypeOnlyForBillPayments()
    {
        var fields = new[] { "RefNumber", "BillId", "VendorId", "AccountId", "TxnDate", "Amount" }.ToDictionary(x => x);
        fields["PayType"] = "Funding";
        Assert.Equal("Funding", ImportScheduleMapping.Parse("BillPayment", JsonSerializer.Serialize(fields))["PayType"]);
        fields.Remove("BillId"); fields.Remove("VendorId");
        fields["InvoiceId"] = "Invoice"; fields["CustomerId"] = "Customer";
        Assert.Throws<InvalidDataException>(() => ImportScheduleMapping.Parse("Payment", JsonSerializer.Serialize(fields)));
    }

    [Fact]
    public async Task CustomerPaymentRejectsPayTypeColumn()
    {
        using var file = Upload([["RefNumber", "InvoiceId", "CustomerId", "AccountId", "TxnDate", "Amount", "PayType"],
            ["RECEIPT", "11", "5", "8", "2026-12-12", "25", "CreditCard"]], false);
        await Assert.ThrowsAsync<InvalidDataException>(() => new PreviewPaymentImports(new TabularReader(), new Accounts(), new CaptureStore())
            .ExecuteAsync("operator", "realm", PaymentImportEntity.Payment, "receipt.csv", file, null, default));
    }

    private static MemoryStream Upload(string[][] rows, bool workbook)
    {
        var stream = new MemoryStream();
        if (workbook)
        {
            using var book = new XLWorkbook();
            var sheet = book.AddWorksheet("Payments");
            for (var r = 0; r < rows.Length; r++)
                for (var c = 0; c < rows[r].Length; c++) sheet.Cell(r + 1, c + 1).Value = rows[r][c];
            book.SaveAs(stream);
        }
        else stream.Write(Encoding.UTF8.GetBytes(string.Join("\n", rows.Select(x => string.Join(",", x)))));
        stream.Position = 0;
        return stream;
    }

    private sealed class CaptureStore : IPaymentPreviewStore
    {
        public IReadOnlyList<PreparedPayment> Payments { get; private set; } = [];
        public Task<(Guid JobId, int PreviewVersion)> SavePaymentPreviewAsync(string operatorId, string realmId,
            PaymentImportEntity entity, string fileName, string fileSha256, IReadOnlyList<PreparedPayment> documents, CancellationToken ct)
        { Payments = documents; return Task.FromResult((Guid.NewGuid(), 1)); }
    }

    private sealed class Accounts : IPaymentImportGateway
    {
        public Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct) => Task.FromResult(true);
        public Task<PaymentTarget?> ReadPaymentTargetAsync(string realmId, PaymentImportEntity entity, string id,
            bool requireSourcePayableAccount, CancellationToken ct) => Task.FromResult<PaymentTarget?>(new("5", "0", 100, "20"));
        public Task<VendorCreditTarget?> ReadVendorCreditTargetAsync(string realmId, string id, CancellationToken ct) =>
            Task.FromResult<VendorCreditTarget?>(new("5", "0", 100, "20", new(2026, 12, 1)));
        public Task<bool> IsPaymentAccountEligibleAsync(string realmId, PaymentImportEntity entity, string id, BillPaymentPayType payType, CancellationToken ct) => Task.FromResult(id == (payType == BillPaymentPayType.CreditCard ? "9" : "8"));
        public Task<bool> PaymentReferenceExistsAsync(string realmId, PaymentImportEntity entity, string payeeId, string reference, CancellationToken ct) => Task.FromResult(false);
        public Task<string> CreateRecordedPaymentAsync(string realmId, PaymentImportEntity entity, PreparedPayment payment, CancellationToken ct) => throw new NotSupportedException();
    }
}
