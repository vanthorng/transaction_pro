using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class PurchaseOrderImportApiTests
{
    [Theory]
    [InlineData(false, "US")]
    [InlineData(true, "NonUS")]
    public async Task ValidatesPurchaseOrdersAndWritesOnlySelectedNewReferences(bool workbook, string region)
    {
        const string realm = "purchase-realm";
        const string root = "/api/imports/purchase-orders";
        var gateway = new FakePurchasing(region == "US" ? "USA" : "CA");
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.RemoveAll<IBillGateway>().AddSingleton<IBillGateway>(gateway);
            services.RemoveAll<IPurchaseOrderGateway>().AddSingleton<IPurchaseOrderGateway>(gateway);
        }).UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "purchase-owner@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Purchase imports" });
        created.EnsureSuccessStatusCode();
        var orgId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var header = new[] { "RefNumber", "Vendor", "TxnDate", "APAccount", "LineItem", "LineAmount",
            "LineQty", "LineUnitPrice", "AmountsInclTax", "LineTaxCode", "ExpenseAccount" };
        var mode = workbook ? "TaxExcluded" : "";
        var tax = workbook ? "GST" : "";
        string[][] rows =
        [
            header,
            ["GOOD", "Acme", "2026-12-12", "Payables", "Parts", "", "2", "5.50", mode, tax, ""],
            ["GOOD", "", "", "", "Parts", "10", "", "", "", tax, ""],
            ["LATE", "Acme", "2026-12-12", "Payables", "Parts", "20", "", "", mode, tax, ""],
            ["BAD", "Unknown", "2026-12-12", "", "Parts", "-20", "", "", mode, tax, ""],
            ["DUP", "Acme", "2026-12-12", "Payables", "Parts", "20", "", "", mode, tax, ""],
            ["EXPENSE", "Acme", "2026-12-12", "Payables", "Parts", "20", "", "", mode, tax, "Office"]
        ];
        var preview = await PreviewAsync(rows);
        Assert.Empty(Document(preview, "GOOD").GetProperty("issues").EnumerateArray());
        Assert.Equal(2, Document(preview, "GOOD").GetProperty("lines").GetArrayLength());
        AssertIssue(preview, "BAD", "AP_ACCOUNT_REQUIRED");
        AssertIssue(preview, "BAD", "REFERENCE_NOT_FOUND");
        AssertIssue(preview, "BAD", "LINE_INVALID");
        AssertIssue(preview, "DUP", "DUPLICATE_PURCHASE_ORDER");
        AssertIssue(preview, "EXPENSE", "UNSUPPORTED_ACCOUNTING_FIELD");
        Assert.Empty(gateway.Created);

        var jobId = preview.GetProperty("jobId").GetGuid();
        var version = preview.GetProperty("previewVersion").GetInt32();
        var submit = new SubmitRequest(realm, version, ["GOOD", "BAD"]);
        using var wrongType = await client.PostAsJsonAsync($"/api/imports/bills/{jobId}/submit", submit);
        Assert.Equal(HttpStatusCode.NotFound, wrongType.StatusCode);
        using var rejected = await client.PostAsJsonAsync($"{root}/{jobId}/submit", submit);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        gateway.LateDuplicate = true;
        var status = await SubmitAsync(preview, ["good", "LATE"]);
        Assert.Equal("PurchaseOrder", Text(status, "entity"));
        var attempts = status.GetProperty("attempts").EnumerateArray().ToDictionary(x => Text(x, "refNumber")!);
        Assert.Equal("Succeeded", Text(attempts["GOOD"], "state"));
        Assert.Equal("NeedsReview", Text(attempts["LATE"], "state"));
        Assert.Equal("DUPLICATE_DOC_NUMBER", Text(attempts["LATE"], "errorCode"));
        var order = Assert.Single(gateway.Created);
        Assert.Equal("payables-1", order.PayableAccountId);
        Assert.Equal(11m, order.Lines[0].Amount);
        Assert.All(order.Lines, line => Assert.Equal(workbook ? "gst-1" : null, line.TaxCodeId));
        var csv = await client.GetStringAsync($"/api/imports/{jobId}/results.csv?realmId={realm}");
        Assert.Contains("\"2;3\",\"Succeeded\",\"qbo-po-1\"", csv);
        Assert.DoesNotContain("\"BAD\"", csv);

        string[][] changed = [header, ["CHANGED", ..rows[1].Skip(1)]];
        var ready = await PreviewAsync(changed);
        gateway.Preferences = new(false, true, false);
        AssertIssue(await PreviewAsync(changed), "CHANGED", "PURCHASE_ORDERS_DISABLED");
        var changedStatus = await SubmitAsync(ready, ["CHANGED"]);
        var blocked = Assert.Single(changedStatus.GetProperty("attempts").EnumerateArray());
        Assert.Equal("Failed", Text(blocked, "state"));
        Assert.Equal("PURCHASE_ORDERS_DISABLED", Text(blocked, "errorCode"));
        Assert.Single(gateway.Created);

        async Task<JsonElement> PreviewAsync(string[][] source)
        {
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, region, workbook, source);
            using var response = await client.PostAsync(root + "/preview", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task<JsonElement> SubmitAsync(JsonElement previewResult, string[] references)
        {
            var id = previewResult.GetProperty("jobId").GetGuid();
            var previewVersion = previewResult.GetProperty("previewVersion").GetInt32();
            using var response = await client.PostAsJsonAsync($"{root}/{id}/submit", new SubmitRequest(realm, previewVersion, references));
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                var job = await client.GetFromJsonAsync<JsonElement>(response.Headers.Location!, deadline.Token);
                if (Text(job, "status") == "Completed") return job;
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    private static string? Text(JsonElement row, string field) => row.GetProperty(field).GetString();
    private static JsonElement Document(JsonElement preview, string reference) =>
        preview.GetProperty("purchaseOrders").EnumerateArray().Single(doc => Text(doc, "refNumber") == reference);
    private static void AssertIssue(JsonElement preview, string reference, string code) =>
        Assert.Contains(Document(preview, reference).GetProperty("issues").EnumerateArray(), issue => Text(issue, "code") == code);

    private sealed class FakePurchasing(string country) : IBillGateway, IPurchaseOrderGateway
    {
        public volatile bool LateDuplicate;
        public volatile PurchaseOrderPreferences Preferences = new(true, true, false);
        public ConcurrentQueue<PreparedBill> Created { get; } = new();

        public Task<string> GetCountryAsync(string realmId, CancellationToken ct) => Task.FromResult(country);
        public Task<string?> ResolveAsync(string realmId, BillReference type, string name, CancellationToken ct) =>
            Task.FromResult<string?>((type, name) switch
            {
                (BillReference.Vendor, "Acme") => "vendor-1",
                (BillReference.PayableAccount, "Payables") => "payables-1",
                (BillReference.Item, "Parts") => "item-1",
                (BillReference.TaxCode, "GST") => "gst-1",
                _ => null
            });
        public Task<string?> FindBillIdAsync(string realmId, string vendorId, string refNumber, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string> CreateBillAsync(string realmId, PreparedBill bill, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<PurchaseOrderPreferences> ReadPurchaseOrderPreferencesAsync(string realmId, CancellationToken ct) =>
            Task.FromResult(Preferences);
        public Task<string?> FindPurchaseOrderIdAsync(string realmId, string refNumber, CancellationToken ct) =>
            Task.FromResult<string?>(refNumber == "DUP" || (refNumber == "LATE" && LateDuplicate) ? "existing" : null);
        public Task<string> CreatePurchaseOrderAsync(string realmId, PreparedBill purchaseOrder, CancellationToken ct)
        {
            Created.Enqueue(purchaseOrder);
            return Task.FromResult("qbo-po-1");
        }
    }
}
