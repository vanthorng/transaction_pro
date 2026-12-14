using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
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
    [InlineData(SalesDocumentEntity.Estimate, false, "US")]
    [InlineData(SalesDocumentEntity.Estimate, true, "NonUS")]
    public async Task ValidatesPreviewAndImportsOnlySelectedEligibleSalesDocuments(SalesDocumentEntity entity, bool workbook, string region)
    {
        const string realm = "sales-import-realm";
        var root = entity switch
        {
            SalesDocumentEntity.SalesReceipt => "/api/imports/sales-receipts",
            SalesDocumentEntity.CreditMemo => "/api/imports/credit-memos",
            _ => "/api/imports/estimates"
        };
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

        var extraHeader = entity switch
        {
            SalesDocumentEntity.SalesReceipt => "DepositToAccount",
            SalesDocumentEntity.CreditMemo => "LineTaxCode",
            _ => "ExpirationDate"
        };
        var extraValue = entity switch
        {
            SalesDocumentEntity.SalesReceipt => "Checking",
            SalesDocumentEntity.CreditMemo => "GST",
            _ => "2027-01-12"
        };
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
        if (entity == SalesDocumentEntity.CreditMemo)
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
        var invalidFieldCode = entity switch
        {
            SalesDocumentEntity.SalesReceipt => "DEPOSIT_ACCOUNT_INVALID",
            SalesDocumentEntity.CreditMemo => "TAX_CODE_NOT_FOUND",
            _ => "EXPIRATION_DATE_INVALID"
        };
        AssertIssue(Document(preview, "ACCOUNT-OR-TAX"), invalidFieldCode);
        if (entity == SalesDocumentEntity.Estimate)
            AssertIssue(Document(await PreviewAsync([rows[0], ["EARLY", "Acme", "2026-12-12", "Parts", "20", "2026-12-11", taxMode]]),
                "EARLY"), "EXPIRATION_DATE_INVALID");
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
        if (entity == SalesDocumentEntity.CreditMemo)
            Assert.All(createdDocument.Document.Lines, line => Assert.Equal("gst-1", line.TaxCode));
        if (entity == SalesDocumentEntity.SalesReceipt)
            Assert.Equal("bank-1", createdDocument.Document.DepositAccountId);
        if (entity == SalesDocumentEntity.Estimate)
            Assert.Equal(new DateOnly(2027, 1, 12), createdDocument.Document.ExpirationDate);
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

    [Theory]
    [InlineData(SalesDocumentEntity.SalesReceipt, false, "US")]
    [InlineData(SalesDocumentEntity.CreditMemo, true, "NonUS")]
    [InlineData(SalesDocumentEntity.Estimate, false, "US")]
    [InlineData(SalesDocumentEntity.Estimate, true, "NonUS")]
    public async Task ScheduleUsesSnapshottedMappingAndRecordsValidationAndImportOutcomes(SalesDocumentEntity entity, bool workbook, string region)
    {
        const string realm = "scheduled-sales-realm";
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
        await IntuitTestSession.AuthorizeAsync(factory, client, "sales-scheduler@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Scheduled sales imports" });
        created.EnsureSuccessStatusCode();
        var orgId = (await ReadAsync(created)).GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
        await db.SaveChangesAsync();
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var fields = new Dictionary<string, string>
        {
            ["RefNumber"] = "Document", ["Customer"] = "Client", ["TxnDate"] = "Date",
            ["LineItem"] = "Product", ["LineAmount"] = "Amount"
        };
        if (entity == SalesDocumentEntity.SalesReceipt) fields.Add("DepositToAccount", "Ledger");
        else if (entity == SalesDocumentEntity.Estimate) fields.Add("ExpirationDate", "Valid until");
        else
        {
            fields.Add("LineTaxCode", "Tax");
            fields.Add("AmountsInclTax", "Tax calculation");
        }
        var mapping = new MappingRequest(realm, "Scheduled sales template", fields, region, entity.ToString());
        var unsupported = new Dictionary<string, string>(fields)
        {
            [entity == SalesDocumentEntity.SalesReceipt ? "ProcessPayment" : "DepositToAccount"] = "Unsupported"
        };
        using var disallowedMapping = await client.PostAsJsonAsync("/api/mappings", mapping with { Fields = unsupported });
        Assert.Equal(HttpStatusCode.BadRequest, disallowedMapping.StatusCode);
        using var wrongRegion = await client.PostAsJsonAsync("/api/mappings", mapping with { Region = "Any" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongRegion.StatusCode);
        using var saved = await client.PostAsJsonAsync("/api/mappings", mapping);
        saved.EnsureSuccessStatusCode();
        var preset = (await ReadAsync(saved)).GetProperty("id").GetGuid();

        var now = DateTimeOffset.UtcNow;
        var create = new CreateImportScheduleRequest("Daily sales", realm, entity.ToString(), preset, "Daily", "UTC", now.AddHours(1));
        using var wrongEntity = await client.PostAsJsonAsync("/api/import-schedules", create with { Entity = "Invoice" });
        Assert.Equal(HttpStatusCode.NotFound, wrongEntity.StatusCode);
        using var scheduled = await client.PostAsJsonAsync("/api/import-schedules", create);
        Assert.Equal(HttpStatusCode.Created, scheduled.StatusCode);
        var schedule = (await ReadAsync(scheduled)).GetProperty("id").GetGuid();
        var root = $"/api/import-schedules/{schedule}";

        // A schedule must continue to use the mapping captured when it was created.
        await db.MappingPresets.Where(x => x.Id == preset).ExecuteUpdateAsync(s => s.SetProperty(x => x.FieldsJson, "{}"));

        var headers = fields.Values.ToArray();
        string[][] validRows =
        [
            headers,
            entity switch
            {
                SalesDocumentEntity.SalesReceipt => ["GOOD", "Acme", "2026-12-12", "Parts", "25", "Checking"],
                SalesDocumentEntity.Estimate => ["GOOD", "Acme", "2026-12-12", "Parts", "25", "2027-01-12"],
                _ => ["GOOD", "Acme", "2026-12-12", "Parts", "25", "GST", "TaxExcluded"]
            }
        ];
        var good = validRows[1];
        using var unmapped = MakeUpload(realm, region, workbook, [[..headers, "Card number"], [..good, "unmapped data"]]);
        using var rejectedSource = await client.PutAsync(root + "/source", unmapped);
        Assert.Equal(HttpStatusCode.BadRequest, rejectedSource.StatusCode);

        var bad = (string[])good.Clone();
        bad[0] = "BAD";
        if (entity == SalesDocumentEntity.Estimate) bad[5] = "2026-12-11";
        else bad[1] = "Unknown";
        using var mixed = MakeUpload(realm, region, workbook, [headers, good, bad]);
        using var pending = await client.PutAsync(root + "/source", mixed);
        pending.EnsureSuccessStatusCode();
        Assert.Empty(gateway.Created);

        await MakeDueAsync(now.AddMinutes(-3));
        var failed = await AwaitRunAsync("ValidationFailed");
        var failedId = failed.GetProperty("id").GetGuid();
        var failure = await client.GetFromJsonAsync<JsonElement>($"{root}/runs/{failedId}");
        var issue = Assert.Single(failure.GetProperty("validation").EnumerateArray());
        Assert.Equal("BAD", Field(issue, "refNumber"));
        AssertIssue(issue, entity == SalesDocumentEntity.Estimate ? "EXPIRATION_DATE_INVALID" : "CUSTOMER_NOT_FOUND");
        Assert.Equal(3, Assert.Single(Assert.Single(issue.GetProperty("issues").EnumerateArray())
            .GetProperty("rows").EnumerateArray()).GetInt32());
        Assert.Empty(gateway.Created);

        var failedJob = failed.GetProperty("importJobId").GetGuid();
        var submitPath = entity switch
        {
            SalesDocumentEntity.SalesReceipt => "sales-receipts",
            SalesDocumentEntity.Estimate => "estimates",
            _ => "credit-memos"
        };
        using var manualSubmit = await client.PostAsJsonAsync($"/api/imports/{submitPath}/{failedJob}/submit",
            new SubmitRequest(realm, 1, ["GOOD"]));
        Assert.Equal(HttpStatusCode.BadRequest, manualSubmit.StatusCode);

        using var valid = MakeUpload(realm, region, workbook, validRows);
        using var uploaded = await client.PutAsync(root + "/source", valid);
        uploaded.EnsureSuccessStatusCode();
        await MakeDueAsync(now.AddMinutes(-2));
        var completed = await AwaitRunAsync("Completed");
        Assert.Equal(1, completed.GetProperty("succeeded").GetInt32());
        var job = await client.GetFromJsonAsync<JsonElement>(Field(completed, "jobUrl"));
        Assert.Equal(entity.ToString(), Field(job, "entity"));
        Assert.Contains("GOOD", await client.GetStringAsync(Field(completed, "resultsUrl")));
        var written = Assert.Single(gateway.Created);
        Assert.Equal(entity, written.Entity);
        Assert.Equal(25m, Assert.Single(written.Document.Lines).Amount);
        if (entity == SalesDocumentEntity.CreditMemo) Assert.Equal("gst-1", Assert.Single(written.Document.Lines).TaxCode);
        if (entity == SalesDocumentEntity.SalesReceipt) Assert.Equal("bank-1", written.Document.DepositAccountId);
        if (entity == SalesDocumentEntity.Estimate) Assert.Equal(new DateOnly(2027, 1, 12), written.Document.ExpirationDate);

        await MakeDueAsync(now.AddMinutes(-1));
        await AwaitRunAsync("NoSource");
        Assert.Single(gateway.Created);
        Assert.False(await db.ImportScheduleRuns.AnyAsync(x => x.ScheduleId == schedule && x.SourceBytes != null));

        async Task MakeDueAsync(DateTimeOffset at)
        {
            await db.ImportSchedules.Where(x => x.Id == schedule).ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRunAt, at));
        }

        async Task<JsonElement> AwaitRunAsync(string status)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (true)
            {
                var history = await client.GetFromJsonAsync<JsonElement>(root + "/runs", deadline.Token);
                foreach (var run in history.GetProperty("runs").EnumerateArray())
                    if (Field(run, "status") == status) return run;
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    internal static MultipartFormDataContent MakeUpload(string realm, string region, bool workbook, string[][] rows)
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
