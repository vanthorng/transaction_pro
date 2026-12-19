using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class AdditionalTransactionImportApiTests
{
    [Theory]
    [InlineData("RefundReceipt", "refund-receipts", false, "DEPOSIT_ACCOUNT_INVALID")]
    [InlineData("RefundReceipt", "refund-receipts", true, "DEPOSIT_ACCOUNT_INVALID")]
    [InlineData("VendorCredit", "vendor-credits", false, "REFERENCE_NOT_FOUND")]
    [InlineData("VendorCredit", "vendor-credits", true, "REFERENCE_NOT_FOUND")]
    [InlineData("Transfer", "transfers", false, "SAME_TRANSFER_ACCOUNT")]
    [InlineData("Transfer", "transfers", true, "SAME_TRANSFER_ACCOUNT")]
    [InlineData("Expense", "expenses", false, "INVALID_PAYMENT_ACCOUNT")]
    [InlineData("Expense", "expenses", true, "INVALID_PAYMENT_ACCOUNT")]
    [InlineData("CreditCardCredit", "credit-card-credits", false, "INVALID_PAYMENT_ACCOUNT")]
    [InlineData("CreditCardCredit", "credit-card-credits", true, "INVALID_PAYMENT_ACCOUNT")]
    public async Task PreviewAndSubmitValidateSelectedRecordsAndProtectAgainstLateDuplicates(
        string entity, string route, bool workbook, string invalidCode)
    {
        const string realm = "additional-import-realm";
        var qbo = new FakeQuickBooks();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = CreateFactory(postgres, qbo);
        using var client = factory.CreateClient();
        await ConnectAsync(factory, client, realm);

        var fixture = Fixture(entity);
        var root = $"/api/imports/{route}";
        var preview = await PreviewAsync([fixture.Headers, fixture.Good, fixture.Invalid,
            ["SKIP", .. fixture.Good.Skip(1)], ["LATE", .. fixture.Good.Skip(1)]]);
        var documents = preview.GetProperty(fixture.Collection).EnumerateArray().ToDictionary(row => Text(row, "refNumber")!);
        Assert.Empty(documents["GOOD"].GetProperty("issues").EnumerateArray());
        if (entity is "Expense" or "CreditCardCredit")
        {
            var credit = entity == "CreditCardCredit";
            var purchase = documents["GOOD"].GetProperty("purchase");
            Assert.Equal(credit, purchase.GetProperty("credit").GetBoolean());
            Assert.Equal(credit ? "CreditCard" : "Check", Text(purchase, "paymentType"));
            Assert.Equal(credit ? "42" : "40", Text(purchase, "paymentAccountId"));
            var line = Assert.Single(documents["GOOD"].GetProperty("lines").EnumerateArray());
            Assert.Equal("51", Text(line, "accountId"));
            Assert.Equal(25.50m, line.GetProperty("amount").GetDecimal());
        }
        Assert.Contains(documents["INVALID"].GetProperty("issues").EnumerateArray(), issue => Text(issue, "code") == invalidCode);
        Assert.Empty(qbo.Created);
        var jobId = preview.GetProperty("jobId").GetGuid();
        var submit = new SubmitRequest(realm, preview.GetProperty("previewVersion").GetInt32(), ["GOOD", "INVALID"]);
        using var rejected = await client.PostAsJsonAsync($"{root}/{jobId}/submit", submit);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        qbo.Existing = "LATE";
        using var accepted = await client.PostAsJsonAsync($"{root}/{jobId}/submit", submit with { RefNumbers = ["good", "LATE"] });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var completed = await WaitForCompletionAsync(accepted.Headers.Location!);
        Assert.Equal(entity, Text(completed, "entity"));
        var attempts = completed.GetProperty("attempts").EnumerateArray().ToDictionary(row => Text(row, "refNumber")!);
        Assert.Equal(2, attempts.Count);
        Assert.Equal("Succeeded", Text(attempts["GOOD"], "state"));
        Assert.Equal("NeedsReview", Text(attempts["LATE"], "state"));
        Assert.Equal((entity, "GOOD"), Assert.Single(qbo.Created));
        var csv = await client.GetStringAsync($"/api/imports/{jobId}/results.csv?realmId={realm}");
        Assert.Contains("\"GOOD\",\"2\",\"Succeeded\"", csv);
        Assert.Contains("\"LATE\",\"5\",\"NeedsReview\"", csv);

        using var repeated = await client.PostAsJsonAsync($"{root}/{jobId}/submit", submit with { RefNumbers = ["GOOD"] });
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        Assert.Single(qbo.Created);
        if (entity is "Expense" or "CreditCardCredit")
        {
            var next = await PreviewAsync([fixture.Headers, ["SETTINGS", .. fixture.Good.Skip(1)]]);
            var nextId = next.GetProperty("jobId").GetGuid();
            qbo.FailCompanyRead = true;
            var nextSubmit = new SubmitRequest(realm, next.GetProperty("previewVersion").GetInt32(), ["SETTINGS"]);
            using var nextAccepted = await client.PostAsJsonAsync($"{root}/{nextId}/submit", nextSubmit);
            Assert.Equal(HttpStatusCode.Accepted, nextAccepted.StatusCode);
            var nextResult = await WaitForCompletionAsync(nextAccepted.Headers.Location!);
            var failed = Assert.Single(nextResult.GetProperty("attempts").EnumerateArray());
            Assert.Equal("Failed", Text(failed, "state"));
            Assert.Equal("QBO_READ_FAILED", Text(failed, "errorCode"));
            Assert.Single(qbo.Created);
        }

        async Task<JsonElement> PreviewAsync(string[][] rows)
        {
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook, rows);
            using var response = await client.PostAsync(root + "/preview", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task<JsonElement> WaitForCompletionAsync(Uri url)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (true)
            {
                var result = await client.GetFromJsonAsync<JsonElement>(url, deadline.Token);
                if (Text(result, "status") == "Completed") return result;
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    [Theory]
    [InlineData("RefundReceipt", false, "US", "DEPOSIT_ACCOUNT_INVALID")]
    [InlineData("RefundReceipt", true, "NonUS", "DEPOSIT_ACCOUNT_INVALID")]
    [InlineData("VendorCredit", false, "US", "REFERENCE_NOT_FOUND")]
    [InlineData("VendorCredit", true, "NonUS", "REFERENCE_NOT_FOUND")]
    [InlineData("Transfer", false, "Any", "SAME_TRANSFER_ACCOUNT")]
    [InlineData("Transfer", true, "Any", "SAME_TRANSFER_ACCOUNT")]
    public async Task ScheduledImportsUseSavedMappingsAndRecordValidationAndResults(
        string entity, bool workbook, string region, string invalidCode)
    {
        const string realm = "scheduled-additional-import-realm";
        var qbo = new FakeQuickBooks(region == "NonUS" ? "GB" : "US");
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = CreateFactory(postgres, qbo);
        using var client = factory.CreateClient();
        await ConnectAsync(factory, client, realm);

        var fixture = Fixture(entity);
        var headers = fixture.Headers.Select(field => $"Source {field}").ToArray();
        var fields = fixture.Headers.Zip(headers).ToDictionary(pair => pair.First, pair => pair.Second);
        using var saved = await client.PostAsJsonAsync("/api/mappings", new MappingRequest(realm, "Source mapping", fields, region, entity));
        saved.EnsureSuccessStatusCode();
        var preset = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var now = DateTimeOffset.UtcNow;
        using var schedule = await client.PostAsJsonAsync("/api/import-schedules", new CreateImportScheduleRequest(
            "Daily spreadsheet", realm, entity, preset, "Daily", "UTC", now.AddHours(1)));
        Assert.Equal(HttpStatusCode.Created, schedule.StatusCode);
        var scheduleId = (await schedule.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var path = $"/api/import-schedules/{scheduleId}";
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        await db.MappingPresets.Where(p => p.Id == preset).ExecuteUpdateAsync(p => p.SetProperty(x => x.FieldsJson, "{}"));

        using var unmapped = await UploadAsync([[.. headers, "Unmapped"], [.. fixture.Good, "Value"]]);
        Assert.Equal(HttpStatusCode.BadRequest, unmapped.StatusCode);
        using var mixed = await UploadAsync([headers, fixture.Good, fixture.Invalid]);
        mixed.EnsureSuccessStatusCode();
        await MakeDueAsync(now.AddMinutes(-3));
        var failed = await AwaitRunAsync("ValidationFailed");
        var details = await client.GetFromJsonAsync<JsonElement>($"{path}/runs/{failed.GetProperty("id").GetGuid()}");
        var invalid = Assert.Single(details.GetProperty("validation").EnumerateArray());
        Assert.Equal("INVALID", Text(invalid, "refNumber"));
        Assert.Contains(invalid.GetProperty("issues").EnumerateArray(), issue =>
            Text(issue, "code") == invalidCode && issue.GetProperty("rows").EnumerateArray().Any(row => row.GetInt32() == 3));
        Assert.Empty(qbo.Created);

        using var valid = await UploadAsync([headers, fixture.Good]);
        valid.EnsureSuccessStatusCode();
        await MakeDueAsync(now.AddMinutes(-2));
        var completed = await AwaitRunAsync("Completed");
        Assert.Equal(1, completed.GetProperty("succeeded").GetInt32());
        Assert.Equal((entity, "GOOD"), Assert.Single(qbo.Created));
        Assert.Contains("\"GOOD\",\"2\",\"Succeeded\"", await client.GetStringAsync(Text(completed, "resultsUrl")));

        await MakeDueAsync(now.AddMinutes(-1));
        await AwaitRunAsync("NoSource");
        Assert.Single(qbo.Created);

        async Task<HttpResponseMessage> UploadAsync(string[][] rows)
        {
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, region, workbook, rows);
            return await client.PutAsync($"{path}/source", form);
        }

        Task<int> MakeDueAsync(DateTimeOffset at) => db.ImportSchedules.Where(x => x.Id == scheduleId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRunAt, at));

        async Task<JsonElement> AwaitRunAsync(string status)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (true)
            {
                var history = await client.GetFromJsonAsync<JsonElement>($"{path}/runs", deadline.Token);
                foreach (var run in history.GetProperty("runs").EnumerateArray())
                    if (Text(run, "status") == status) return run;
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    private static WebApplicationFactory<Program> CreateFactory(PostgreSqlContainer postgres, FakeQuickBooks qbo) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.RemoveAll<IQboGateway>().AddSingleton<IQboGateway>(qbo);
            services.RemoveAll<ISalesDocumentGateway>().AddSingleton<ISalesDocumentGateway>(qbo);
            services.RemoveAll<IBillGateway>().AddSingleton<IBillGateway>(qbo);
            services.RemoveAll<IVendorCreditGateway>().AddSingleton<IVendorCreditGateway>(qbo);
            services.RemoveAll<ILedgerImportGateway>().AddSingleton<ILedgerImportGateway>(qbo);
        }).UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));

    private static async Task ConnectAsync(WebApplicationFactory<Program> factory, HttpClient client, string realm)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        db.RealmConnections.Add(new RealmConnection { RealmId = realm, OperatorId = "admin" });
        await db.SaveChangesAsync();
        await IntuitTestSession.UseImportOrganizationAsync(factory, client);
    }

    private static (string[] Headers, string[] Good, string[] Invalid, string Collection) Fixture(string entity) => entity switch
    {
        "RefundReceipt" => (["RefNumber", "Customer", "TxnDate", "LineItem", "LineAmount", "DepositToAccount", "PaymentRefNumber"],
            ["GOOD", "Acme", "2026-12-12", "Service", "25.50", "Checking", "CH-10"],
            ["INVALID", "Acme", "2026-12-12", "Service", "25.50", "Unknown", "CH-11"], "documents"),
        "VendorCredit" => (["RefNumber", "Vendor", "TxnDate", "ExpenseAccount", "ExpenseAmount", "APAccount"],
            ["GOOD", "Acme", "2026-12-12", "Office", "25.50", "Payables"],
            ["INVALID", "Acme", "2026-12-12", "Unknown", "25.50", "Payables"], "vendorCredits"),
        "Expense" => (["RefNumber", "PaymentAccountId", "TxnDate", "PaymentType", "ExpenseAccountId", "Amount"],
            ["GOOD", "40", "2026-12-12", "Check", "51", "25.50"],
            ["INVALID", "42", "2026-12-12", "Check", "51", "25.50"], "documents"),
        "CreditCardCredit" => (["RefNumber", "PaymentAccountId", "TxnDate", "ExpenseAccountId", "Amount"],
            ["GOOD", "42", "2026-12-12", "51", "25.50"],
            ["INVALID", "40", "2026-12-12", "51", "25.50"], "documents"),
        _ => (["RefNumber", "FromAccountId", "TxnDate", "ToAccountId", "Amount"],
            ["GOOD", "40", "2026-12-12", "41", "25.50"],
            ["INVALID", "40", "2026-12-12", "40", "25.50"], "documents")
    };

    private static string? Text(JsonElement row, string field) => row.GetProperty(field).GetString();

    private sealed class FakeQuickBooks(string country = "US") : IQboGateway, IBillGateway, ISalesDocumentGateway, IVendorCreditGateway, ILedgerImportGateway
    {
        public volatile string? Existing;
        public volatile bool FailCompanyRead;
        public ConcurrentBag<(string Entity, string RefNumber)> Created { get; } = [];

        public Task<string> GetCountryAsync(string realmId, CancellationToken ct) =>
            FailCompanyRead ? throw new HttpRequestException("Company lookup failed.") : Task.FromResult(country);
        public Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct) => Task.FromResult<string?>("101");
        public Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct) => Task.FromResult<string?>("12");
        public Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct) => Task.FromResult<string?>("13");
        public Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> ResolveAsync(string realmId, BillReference kind, string name, CancellationToken ct) =>
            Task.FromResult(name == "Unknown" ? null : kind == BillReference.Vendor ? "201" : "51");
        public Task<string?> FindBillIdAsync(string realmId, string vendorId, string refNumber, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CreateBillAsync(string realmId, PreparedBill bill, CancellationToken ct) => throw new NotSupportedException();
        public Task<SalesImportPreferences> ReadSalesImportPreferencesAsync(string realmId, CancellationToken ct) => Task.FromResult(new SalesImportPreferences(true, false));
        public Task<string?> FindSalesDocumentIdAsync(string realmId, SalesDocumentEntity entity, string refNumber, CancellationToken ct) => FindAsync(refNumber);
        public Task<string?> FindDepositAccountIdAsync(string realmId, string account, CancellationToken ct) =>
            Task.FromResult(account == "Checking" ? "40" : null);
        public Task<string> CreateSalesDocumentAsync(string realmId, SalesDocumentEntity entity, PreparedSalesDocument document, CancellationToken ct) =>
            RecordAsync(entity.ToString(), document.RefNumber);
        public Task<bool> CanImportVendorCreditsAsync(string realmId, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> FindVendorCreditIdAsync(string realmId, string refNumber, CancellationToken ct) => FindAsync(refNumber);
        public Task<string> CreateVendorCreditAsync(string realmId, PreparedBill credit, CancellationToken ct) =>
            RecordAsync("VendorCredit", credit.RefNumber);
        public Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyDictionary<string, CatalogAccount>> ReadLedgerAccountsAsync(string realmId, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, CatalogAccount>>(ids.ToDictionary(
                id => id, id => new CatalogAccount(id, id, id, id switch { "42" => "CreditCard", "51" => "Expense", _ => "Bank" }, null)));
        public Task<IReadOnlySet<string>> ReadActiveLedgerContactsAsync(string realmId, ContactEntity entity, string[] ids, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<IReadOnlyDictionary<DepositSourceLink, DepositSourceState>> ReadDepositSourcesAsync(string realmId,
            IReadOnlySet<DepositSourceLink> links, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlySet<string>> FindLedgerReferencesAsync(string realmId, LedgerImportEntity entity,
            IReadOnlyList<PreparedLedgerDocument> documents, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(documents.Where(document => document.RefNumber == Existing)
                .Select(document => document.RefNumber).ToHashSet());
        public Task<string> CreateLedgerDocumentAsync(string realmId, LedgerImportEntity entity, PreparedLedgerDocument document, bool useGlobalTax, CancellationToken ct) =>
            RecordAsync(entity.ToString(), document.RefNumber);

        private Task<string?> FindAsync(string reference) => Task.FromResult(reference == Existing ? "789" : null);
        private Task<string> RecordAsync(string entity, string reference)
        {
            Created.Add((entity, reference));
            return Task.FromResult("123");
        }
    }
}
