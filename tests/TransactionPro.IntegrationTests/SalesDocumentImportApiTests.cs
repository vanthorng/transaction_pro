using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class SalesDocumentImportApiTests
{
    [Theory]
    [InlineData(SalesDocumentEntity.SalesReceipt, false, "US")]
    [InlineData(SalesDocumentEntity.CreditMemo, true, "NonUS")]
    public async Task ValidatesPreviewAndImportsOnlySelectedEligibleSalesDocuments(SalesDocumentEntity entity, bool workbook, string region)
    {
        const string realm = "sales-import-realm";
        var root = entity == SalesDocumentEntity.SalesReceipt ? "/api/imports/sales-receipts" : "/api/imports/credit-memos";
        var other = entity == SalesDocumentEntity.SalesReceipt ? "/api/imports/credit-memos" : "/api/imports/sales-receipts";
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var gateway = new FakeSales(region == "US" ? "USA" : "CA");
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.RemoveAll<IQboGateway>().AddSingleton<IQboGateway>(gateway);
            services.RemoveAll<ISalesDocumentGateway>().AddSingleton<ISalesDocumentGateway>(gateway);
        }).UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "sales-owner@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Sales imports" });
        created.EnsureSuccessStatusCode();
        var orgId = (await ReadAsync(created)).GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        using var invalid = MakeUpload(realm, region, false,
            [["RefNumber", "Customer", "TxnDate", "LineItem", "LineAmount", "ProcessPayment"], ["PAY", "Acme", "2026-12-12", "Parts", "25", "true"]]);
        using var invalidFile = await client.PostAsync(root + "/preview", invalid);
        Assert.Equal(HttpStatusCode.BadRequest, invalidFile.StatusCode);

        var extraHeader = entity == SalesDocumentEntity.SalesReceipt ? "DepositToAccount" : "LineTaxCode";
        var extraValue = entity == SalesDocumentEntity.SalesReceipt ? "Checking" : "GST";
        var taxMode = workbook ? "TaxExcluded" : "";
        string[][] rows =
        [
            ["RefNumber", "Customer", "TxnDate", "LineItem", "LineAmount", extraHeader, "AmountsInclTax"],
            ["GOOD", "Acme", "2026-12-12", "Parts", "25", extraValue, taxMode],
            ["GOOD", "", "", "Parts", "15", extraValue, ""],
            ["LATE", "Acme", "2026-12-12", "Parts", "20", extraValue, taxMode],
            ["BAD", "Unknown", "2026-12-12", "Parts", "20", extraValue, taxMode],
            ["DUP", "Acme", "2026-12-12", "Parts", "20", extraValue, taxMode],
            ["NEG", "Acme", "2026-12-12", "Parts", "-20", extraValue, taxMode],
            ["ACCOUNT-OR-TAX", "Acme", "2026-12-12", "Parts", "20", "Invalid", taxMode]
        ];
        if (workbook)
        {
            string[][] missingMode = [rows[0], ["TAX", "Acme", "2026-12-12", "Parts", "20", "GST", ""]];
            AssertIssue(Document(await PreviewAsync(missingMode), "TAX"), "TAX_MODE_REQUIRED");
        }
        var preview = await PreviewAsync(rows);
        Assert.Equal(entity.ToString(), Field(preview, "entity"));
        var good = Document(preview, "GOOD");
        Assert.Empty(good.GetProperty("issues").EnumerateArray());
        Assert.Equal(2, good.GetProperty("lines").GetArrayLength());
        AssertIssue(Document(preview, "BAD"), "CUSTOMER_NOT_FOUND");
        AssertIssue(Document(preview, "DUP"), "DUPLICATE_DOC_NUMBER");
        AssertIssue(Document(preview, "NEG"), "LINE_INVALID");
        AssertIssue(Document(preview, "ACCOUNT-OR-TAX"), workbook ? "TAX_CODE_NOT_FOUND" : "DEPOSIT_ACCOUNT_INVALID");
        Assert.Empty(gateway.Created);

        var id = preview.GetProperty("jobId").GetGuid();
        var submitPath = $"{root}/{id}/submit";
        var submit = new SubmitRequest(realm, preview.GetProperty("previewVersion").GetInt32(), ["GOOD", "BAD"]);
        using var rejected = await client.PostAsJsonAsync(submitPath, submit);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var wrongEntity = await client.PostAsJsonAsync($"{other}/{id}/submit", submit);
        Assert.Equal(HttpStatusCode.NotFound, wrongEntity.StatusCode);

        gateway.LateDuplicate = true;
        using var accepted = await client.PostAsJsonAsync(submitPath, submit with { RefNumbers = ["good", "LATE"] });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var result = await WaitForCompletionAsync(accepted.Headers.Location!);
        var attempts = result.GetProperty("attempts").EnumerateArray().ToDictionary(x => Field(x, "refNumber")!);
        Assert.Equal("Succeeded", Field(attempts["GOOD"], "state"));
        Assert.Equal("NeedsReview", Field(attempts["LATE"], "state"));
        Assert.Equal("DUPLICATE_DOC_NUMBER", Field(attempts["LATE"], "errorCode"));
        var createdDocument = Assert.Single(gateway.Created);
        Assert.Equal(entity, createdDocument.Entity);
        Assert.Equal("GOOD", createdDocument.Document.RefNumber);
        if (workbook)
            Assert.All(createdDocument.Document.Lines, line => Assert.Equal("gst-1", line.TaxCode));
        else
            Assert.Equal("bank-1", createdDocument.Document.DepositAccountId);
        var csv = await client.GetStringAsync($"/api/imports/{id}/results.csv?realmId={realm}");
        Assert.Contains("\"2;3\",\"Succeeded\",\"qbo-doc-1\"", csv);
        Assert.DoesNotContain("\"BAD\"", csv);

        string[][] settingRows = [rows[0], ["SETTINGS", "Acme", "2026-12-12", "Parts", "25", extraValue, taxMode]];
        gateway.Preferences = new(true, false, MulticurrencyEnabled: true);
        AssertIssue(Document(await PreviewAsync(settingRows), "SETTINGS"), "MULTICURRENCY_UNSUPPORTED");
        gateway.Preferences = new(true, false);
        var settingPreview = await PreviewAsync(settingRows);
        gateway.Preferences = entity == SalesDocumentEntity.CreditMemo ? new(true, true) : new(false, false);
        var settingCode = entity == SalesDocumentEntity.CreditMemo ? "CREDIT_AUTO_APPLY" : "CUSTOM_NUMBERS_REQUIRED";
        AssertIssue(Document(await PreviewAsync(settingRows), "SETTINGS"), settingCode);

        var settingId = settingPreview.GetProperty("jobId").GetGuid();
        using var settingSubmit = await client.PostAsJsonAsync($"{root}/{settingId}/submit",
            new SubmitRequest(realm, settingPreview.GetProperty("previewVersion").GetInt32(), ["SETTINGS"]));
        Assert.Equal(HttpStatusCode.Accepted, settingSubmit.StatusCode);
        var settingResult = await WaitForCompletionAsync(settingSubmit.Headers.Location!);
        var blocked = Assert.Single(settingResult.GetProperty("attempts").EnumerateArray());
        Assert.Equal("Failed", Field(blocked, "state"));
        Assert.Equal(settingCode, Field(blocked, "errorCode"));
        Assert.Single(gateway.Created);

        async Task<JsonElement> PreviewAsync(string[][] source)
        {
            using var file = MakeUpload(realm, region, workbook, source);
            using var response = await client.PostAsync(root + "/preview", file);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await ReadAsync(response);
        }

        async Task<JsonElement> WaitForCompletionAsync(Uri location)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                var status = await client.GetFromJsonAsync<JsonElement>(location, deadline.Token);
                if (Field(status, "status") == "Completed") return status;
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    private static MultipartFormDataContent MakeUpload(string realm, string region, bool workbook, string[][] rows)
    {
        var content = new MultipartFormDataContent();
        content.Add(new StringContent(realm), "realmId");
        content.Add(new StringContent(region), "region");
        if (workbook)
        {
            using var book = new XLWorkbook();
            book.AddWorksheet("Instructions");
            var sheet = book.AddWorksheet("Documents");
            sheet.Cell("A1").InsertData(rows);
            sheet.Cell("C2").Value = new DateTime(2026, 12, 12);
            using var stream = new MemoryStream();
            book.SaveAs(stream);
            content.Add(new ByteArrayContent(stream.ToArray()), "file", "documents.xlsx");
            content.Add(new StringContent("Documents"), "sheetName");
        }
        else content.Add(new StringContent(string.Join('\n', rows.Select(row => string.Join(',', row)))), "file", "documents.csv");
        return content;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();
    private static string? Field(JsonElement row, string field) => row.GetProperty(field).GetString();
    private static JsonElement Document(JsonElement preview, string reference) =>
        preview.GetProperty("documents").EnumerateArray().Single(doc => Field(doc, "refNumber") == reference);
    private static void AssertIssue(JsonElement document, string code) =>
        Assert.Contains(document.GetProperty("issues").EnumerateArray(), issue => Field(issue, "code") == code);

    private sealed class FakeSales(string country) : IQboGateway, ISalesDocumentGateway
    {
        public volatile bool LateDuplicate;
        public volatile SalesImportPreferences Preferences = new(true, false);
        public ConcurrentQueue<(SalesDocumentEntity Entity, PreparedSalesDocument Document)> Created { get; } = new();

        public Task<string> GetCountryAsync(string realmId, CancellationToken ct) => Task.FromResult(country);
        public Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct) =>
            Task.FromResult<string?>(name == "Acme" ? "customer-1" : null);
        public Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct) =>
            Task.FromResult<string?>(name == "Parts" ? "item-1" : null);
        public Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct) =>
            Task.FromResult<string?>(name == "GST" ? "gst-1" : null);
        public Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct) => throw new NotSupportedException();

        public Task<SalesImportPreferences> ReadSalesImportPreferencesAsync(string realmId, CancellationToken ct) => Task.FromResult(Preferences);
        public Task<string?> FindSalesDocumentIdAsync(string realmId, SalesDocumentEntity entity, string refNumber, CancellationToken ct) =>
            Task.FromResult<string?>(refNumber == "DUP" || (refNumber == "LATE" && LateDuplicate) ? "existing" : null);
        public Task<string?> FindDepositAccountIdAsync(string realmId, string account, CancellationToken ct) =>
            Task.FromResult<string?>(account == "Checking" ? "bank-1" : null);
        public Task<string> CreateSalesDocumentAsync(string realmId, SalesDocumentEntity entity, PreparedSalesDocument document, CancellationToken ct)
        {
            Created.Enqueue((entity, document));
            return Task.FromResult("qbo-doc-1");
        }
    }
}
