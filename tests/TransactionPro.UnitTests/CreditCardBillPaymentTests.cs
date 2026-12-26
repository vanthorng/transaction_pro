using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class CreditCardBillPaymentTests
{
    [Theory]
    [InlineData(false, "Check", "8", false)]
    [InlineData(true, "CreditCard", "9", false)]
    [InlineData(false, "Check", "8", true)]
    [InlineData(true, "CreditCard", "9", true)]
    public async Task GroupedBillPaymentAppliesDistinctBillsAndCredits(bool workbook, string payType, string account, bool creditOnly)
    {
        var store = new CaptureStore();
        var expectedFunding = creditOnly ? 0m : 75m;
        string[][] rows = [
            ["RefNumber", "BillId", "VendorId", "AccountId", "TxnDate", "Amount", "PayType", "VendorCreditId", "CreditAmount"],
            ["GROUP", "11", "5", account, "2026-12-12", "60", payType, "71", creditOnly ? "60" : "15"],
            ["group", "12", "", "", "", "40", payType.ToLowerInvariant(), "72", creditOnly ? "40" : "10"]];
        using var file = Upload(rows, workbook);
        var result = await new PreviewPaymentImports(new TabularReader(), new Accounts(), store)
            .ExecuteAsync("operator", "realm", PaymentImportEntity.BillPayment,
                workbook ? "bills.xlsx" : "bills.csv", file, null, default);

        var group = Assert.Single(result.Documents);
        Assert.Empty(group.Issues);
        Assert.Equal(new[] { 2, 3 }, group.SourceRows);
        Assert.Equal(100m, group.Amount);
        Assert.Equal(creditOnly ? 100m : 25m, group.CreditAmount);
        Assert.Equal(expectedFunding, group.FundedAmount);
        Assert.Equal(payType, group.PayType);
        Assert.Equal(payType == "Check" ? expectedFunding : (decimal?)null, group.CheckAmount);
        var payment = JsonSerializer.Deserialize<PreparedPayment>(JsonSerializer.Serialize(Assert.Single(store.Payments)))!;
        var request = Assert.IsType<Intuit.Ipp.Data.BillPayment>(
            IntuitQboGateway.BuildRecordedPayment(PaymentImportEntity.BillPayment, payment));
        using var json = JsonDocument.Parse(new JsonObjectSerializer().Serialize(request));
        var body = json.RootElement;
        var check = payType == "Check";
        Assert.Equal(expectedFunding, body.GetProperty("TotalAmt").GetDecimal());
        Assert.Equal(payType, body.GetProperty("PayType").GetString());
        Assert.Equal("20", body.GetProperty("APAccountRef").GetProperty("value").GetString());
        Assert.Equal(account, body.GetProperty(check ? "CheckPayment" : "CreditCardPayment")
            .GetProperty(check ? "BankAccountRef" : "CCAccountRef").GetProperty("value").GetString());
        (string? Type, string? Id, decimal Amount)[] expectedLinks =
            [("Bill", "11", 60m), ("Bill", "12", 40m), ("VendorCredit", "71", creditOnly ? 60m : 15m),
                ("VendorCredit", "72", creditOnly ? 40m : 10m)];
        Assert.Equal(expectedLinks, body.GetProperty("Line").EnumerateArray().Select(line =>
            {
                var link = Assert.Single(line.GetProperty("LinkedTxn").EnumerateArray());
                return (link.GetProperty("TxnType").GetString(), link.GetProperty("TxnId").GetString(),
                    line.GetProperty("Amount").GetDecimal());
            }));
        Assert.True(IntuitQboGateway.MatchesBillPayment(request, payment));
        Assert.True(IntuitQboGateway.MatchesPaymentAllocations(request.Line.Reverse().ToArray(), PaymentImportEntity.BillPayment, payment));
        request.Line[3].Amount = 9m;
        Assert.False(IntuitQboGateway.MatchesPaymentAllocations(request.Line, PaymentImportEntity.BillPayment, payment));
    }

    [Theory]
    [InlineData("9", "Check", "12", "72", "CONFLICTING_HEADER")]
    [InlineData("", "CreditCard", "12", "72", "CONFLICTING_HEADER")]
    [InlineData("", "", "14", "72", "AP_ACCOUNT_MISMATCH")]
    [InlineData("", "", "11", "72", "DUPLICATE_TARGET")]
    [InlineData("", "", "12", "71", "DUPLICATE_VENDOR_CREDIT")]
    public async Task InvalidContinuationBlocksTheWholeBillPayment(string account, string type, string bill, string credit, string issue)
    {
        using var file = Upload([
            ["RefNumber", "BillId", "VendorId", "AccountId", "TxnDate", "Amount", "PayType", "VendorCreditId", "CreditAmount"],
            ["GROUP", "11", "5", "8", "2026-12-12", "60", "Check", "71", "15"],
            ["group", bill, "", account, "", "40", type, credit, "10"]], false);
        var result = await new PreviewPaymentImports(new TabularReader(), new Accounts { DifferentPayableBillId = "14" }, new CaptureStore())
            .ExecuteAsync("operator", "realm", PaymentImportEntity.BillPayment, "bills.csv", file, null, default);
        Assert.Contains(Assert.Single(result.Documents).Issues, x => x.Code == issue && x.Rows.Contains(3));
    }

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
            ["EXPLICIT-CHECK", "20", "5", "8", "2026-12-12", "25", "check", "", ""],
            ["FULL-CREDIT", "21", "5", "9", "2026-12-12", "25", "CreditCard", "72", "25"],
            ["CHECK-CREDIT", "22", "5", "8", "2026-12-12", "25", "Check", "73", "10"]];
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
        Assert.Empty(Row("CREDIT").Issues);
        Assert.Empty(Row("FULL-CREDIT").Issues);
        Assert.Empty(Row("CHECK-CREDIT").Issues);
        AssertIssue("PARTIAL-CREDIT", "INVALID_VENDOR_CREDIT");
        AssertFunding("BANK", 25m, null);
        AssertFunding("CARD", 25m, null);
        AssertFunding("CREDIT", 15m, null);
        AssertFunding("FULL-CREDIT", 0m, null);
        AssertFunding("CHECK-CREDIT", 15m, 15m);
        Assert.Equal(100m, Row("CREDIT").AvailableCredit);
        var persisted = JsonSerializer.Deserialize<PreparedPayment>(JsonSerializer.Serialize(store.Payments.Single(x => x.RefNumber == "CREDIT")))!;
        Assert.Equal(15m, persisted.GetCheckAmount());
        Assert.Equal(10m, persisted.Credit!.Amount);
        Assert.Equal("20", persisted.Credit.Target!.PayableAccountId);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Row("CARD")));
        Assert.Equal("CreditCard", json.RootElement.GetProperty("PayType").GetString());
        using var bank = JsonDocument.Parse(JsonSerializer.Serialize(Row("BANK")));
        Assert.Equal("Check", bank.RootElement.GetProperty("PayType").GetString());
        using var saved = JsonDocument.Parse(JsonSerializer.Serialize(store.Payments.Single(x => x.RefNumber == "CARD")));
        Assert.Equal("CreditCard", saved.RootElement.GetProperty("PayType").GetString());

        void AssertFunding(string reference, decimal funded, decimal? check)
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(Row(reference)));
            Assert.Equal(funded, json.RootElement.GetProperty("FundedAmount").GetDecimal());
            if (check is null) Assert.False(json.RootElement.TryGetProperty("CheckAmount", out _));
            else Assert.Equal(check.Value, json.RootElement.GetProperty("CheckAmount").GetDecimal());
        }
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

    [Theory]
    [InlineData("", "10")]
    [InlineData("71", "")]
    [InlineData("x", "10")]
    [InlineData("71", "0")]
    [InlineData("71", "-1")]
    [InlineData("71", "25.001")]
    [InlineData("71", "26")]
    public async Task CardCreditRejectsIncompleteOrInvalidAmounts(string id, string creditAmount)
    {
        using var file = Upload([["RefNumber", "BillId", "VendorId", "AccountId", "TxnDate", "Amount", "PayType", "VendorCreditId", "CreditAmount"],
            ["INVALID", "11", "5", "9", "2026-12-12", "25", "CreditCard", id, creditAmount]], false);
        var result = await new PreviewPaymentImports(new TabularReader(), new Accounts(), new CaptureStore())
            .ExecuteAsync("operator", "realm", PaymentImportEntity.BillPayment, "invalid.csv", file, null, default);
        Assert.Contains(Assert.Single(result.Documents).Issues, x => x.Code == "INVALID_VENDOR_CREDIT");
    }

    [Theory]
    [InlineData("missingCredit", "VENDOR_CREDIT_NOT_FOUND")]
    [InlineData("creditVendor", "CREDIT_VENDOR_MISMATCH")]
    [InlineData("creditAp", "CREDIT_AP_ACCOUNT_MISMATCH")]
    [InlineData("missingCreditAp", "CREDIT_AP_ACCOUNT_MISMATCH")]
    [InlineData("creditBalance", "CREDIT_EXCEEDS_BALANCE")]
    [InlineData("creditVersion", "INCOMPLETE_VENDOR_CREDIT")]
    [InlineData("missingBalance", "INCOMPLETE_VENDOR_CREDIT")]
    [InlineData("missingDate", "INCOMPLETE_VENDOR_CREDIT")]
    [InlineData("futureCredit", "CREDIT_DATE_INVALID")]
    [InlineData("billAp", "INCOMPLETE_DOCUMENT")]
    [InlineData("billVersion", "INCOMPLETE_DOCUMENT")]
    [InlineData("missingBill", "DOCUMENT_NOT_FOUND")]
    [InlineData("billVendor", "PAYEE_MISMATCH")]
    [InlineData("billBalance", "AMOUNT_EXCEEDS_BALANCE")]
    [InlineData("bankAccount", "INVALID_ACCOUNT")]
    [InlineData("multicurrency", "MULTICURRENCY_UNSUPPORTED")]
    public async Task CreditOnlyCardRowsValidateBothSourcesAndTheFundingAccount(string changed, string code)
    {
        PaymentTarget? bill = new("5", "0", 100m, "20");
        VendorCreditTarget? credit = new("5", "0", 100m, "20", new(2026, 12, 1));
        switch (changed)
        {
            case "missingCredit": credit = null; break;
            case "creditVendor": credit = credit with { VendorId = "6" }; break;
            case "creditAp": credit = credit with { PayableAccountId = "21" }; break;
            case "missingCreditAp": credit = credit with { PayableAccountId = null }; break;
            case "creditBalance": credit = credit with { Balance = 24m }; break;
            case "creditVersion": credit = credit with { SyncToken = "" }; break;
            case "missingBalance": credit = credit with { Balance = null }; break;
            case "missingDate": credit = credit with { Date = null }; break;
            case "futureCredit": credit = credit with { Date = new(2026, 12, 13) }; break;
            case "billAp": bill = bill with { PayableAccountId = null }; break;
            case "billVersion": bill = bill with { SyncToken = "" }; break;
            case "missingBill": bill = null; break;
            case "billVendor": bill = bill with { PayeeId = "6" }; break;
            case "billBalance": bill = bill with { Balance = 24m }; break;
        }
        var gateway = new Accounts { Bill = bill, Credit = credit, SingleCurrency = changed != "multicurrency" };
        using var file = Upload([["RefNumber", "BillId", "VendorId", "AccountId", "TxnDate", "Amount", "PayType", "VendorCreditId", "CreditAmount"],
            ["CREDIT-ONLY", "11", "5", changed == "bankAccount" ? "8" : "9", "2026-12-12", "25", "CreditCard", "71", "25"]], false);
        var result = await new PreviewPaymentImports(new TabularReader(), gateway, new CaptureStore())
            .ExecuteAsync("operator", "realm", PaymentImportEntity.BillPayment, "credit.csv", file, null, default);
        Assert.Contains(Assert.Single(result.Documents).Issues, x => x.Code == code);
    }

    [Fact]
    public async Task CustomerPreviewOmitsBillFundingFields()
    {
        using var file = Upload([["RefNumber", "InvoiceId", "CustomerId", "AccountId", "TxnDate", "Amount"],
            ["PAYMENT", "11", "5", "8", "2026-12-12", "25"]], false);
        var result = await new PreviewPaymentImports(new TabularReader(), new Accounts(), new CaptureStore())
            .ExecuteAsync("operator", "realm", PaymentImportEntity.Payment, "payment.csv", file, null, default);
        var row = Assert.Single(result.Documents);
        Assert.Empty(row.Issues);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(row));
        foreach (var field in new[] { "PayType", "CheckAmount", "FundedAmount" }) Assert.False(json.RootElement.TryGetProperty(field, out _));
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
        public PaymentTarget? Bill { get; init; } = new("5", "0", 100, "20");
        public VendorCreditTarget? Credit { get; init; } = new("5", "0", 100, "20", new(2026, 12, 1));
        public bool SingleCurrency { get; init; } = true;
        public string? DifferentPayableBillId { get; init; }
        public Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct) => Task.FromResult(SingleCurrency);
        public Task<PaymentTarget?> ReadPaymentTargetAsync(string realmId, PaymentImportEntity entity, string id,
            bool requireSourcePayableAccount, CancellationToken ct) => Task.FromResult(id == DifferentPayableBillId && Bill is not null ? Bill with { PayableAccountId = "21" } : Bill);
        public Task<CreditMemoTarget?> ReadCreditMemoTargetAsync(string realmId, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<VendorCreditTarget?> ReadVendorCreditTargetAsync(string realmId, string id, CancellationToken ct) =>
            Task.FromResult(Credit);
        public Task<bool> IsPaymentAccountEligibleAsync(string realmId, PaymentImportEntity entity, string id, BillPaymentPayType payType, CancellationToken ct) => Task.FromResult(id == (payType == BillPaymentPayType.CreditCard ? "9" : "8"));
        public Task<bool> PaymentReferenceExistsAsync(string realmId, PaymentImportEntity entity, string payeeId, string reference, CancellationToken ct) => Task.FromResult(false);
        public Task<string> CreateRecordedPaymentAsync(string realmId, PaymentImportEntity entity, PreparedPayment payment, CancellationToken ct) => throw new NotSupportedException();
    }
}
