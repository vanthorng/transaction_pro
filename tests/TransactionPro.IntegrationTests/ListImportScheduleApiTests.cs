using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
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

public sealed class ListImportScheduleApiTests
{
    [Fact]
    public async Task ImportsFourMappedListTypesAndKeepsTheWholeBatchOutWhenAnAccountNumberIsTaken()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var qbo = new FakeQbo();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.RemoveAll<IContactGateway>().AddSingleton<IContactGateway>(qbo);
            services.RemoveAll<ICatalogGateway>().AddSingleton<ICatalogGateway>(qbo);
        }).UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
          .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "list-scheduler@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "List schedules" });
        created.EnsureSuccessStatusCode();
        using var org = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = org.RootElement.GetProperty("id").GetGuid();
        const string realm = "list-schedules-realm";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var customer = await ScheduleAsync("Customer", new() { ["CompanyName"] = "Client", ["Email"] = "Inbox" });
        var vendor = await ScheduleAsync("Vendor", new() { ["DisplayName"] = "Supplier", ["AddressCity"] = "Town" });
        var item = await ScheduleAsync("Item", new()
        {
            ["Name"] = "Label", ["Type"] = "Kind", ["IncomeAccount"] = "Sales", ["ExpenseAccount"] = "Cost Ledger",
            ["InvAssetAccount"] = "Stock Ledger", ["QtyOnHand"] = "Quantity", ["InvStartDate"] = "As of", ["PurchaseCost"] = "Cost"
        });
        var accountFields = new Dictionary<string, string> { ["Name"] = "Label", ["AccountType"] = "Kind", ["AccountNumber"] = "Number" };
        var account = await ScheduleAsync("Account", accountFields);

        using var disallowedMapping = await client.PostAsJsonAsync("/api/mappings", new MappingRequest(realm, "Unsupported", new()
        { ["Name"] = "Label", ["AccountType"] = "Kind", ["OpeningBalance"] = "Opening" }, Entity: "Account"));
        Assert.Equal(HttpStatusCode.BadRequest, disallowedMapping.StatusCode);
        using var wrongEntity = await client.PostAsJsonAsync("/api/import-schedules", new CreateImportScheduleRequest("Mismatch", realm,
            "Customer", vendor.Preset, "Daily", "UTC", DateTimeOffset.UtcNow.AddHours(1)));
        Assert.Equal(HttpStatusCode.NotFound, wrongEntity.StatusCode);

        using var tooMany = await UploadAsync(customer.Id, "large.csv", Encoding.UTF8.GetBytes("Client,Inbox\n" +
            string.Join('\n', Enumerable.Range(1, 501).Select(x => $"Client {x},client{x}@example.com"))));
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        using var unrecognized = await UploadAsync(account.Id, "unmapped.csv", Encoding.UTF8.GetBytes("Label,Kind,Number,Opening\nChecking,Bank,0042,500"));
        Assert.Equal(HttpStatusCode.BadRequest, unrecognized.StatusCode);

        await SendAsync(customer.Id, "customers.csv", Encoding.UTF8.GetBytes("Client,Inbox\nNew client,hello@example.com"));
        await SendAsync(vendor.Id, "vendors.xlsx", Workbook(["Supplier", "Town"], ["New supplier", "Phnom Penh"]), "Upload");
        await SendAsync(item.Id, "items.xlsx", Workbook(["Label", "Kind", "Sales", "Cost Ledger", "Stock Ledger", "Quantity", "As of", "Cost"],
            ["New widget", "Inventory", "Product Sales", "Product Costs", "Stock", "8", "2026-12-01", "3.20"]), "Upload");
        await SendAsync(account.Id, "accounts.csv", Encoding.UTF8.GetBytes("Label,Kind,Number\nNew checking,Bank,0042"));
        Assert.Empty(qbo.Writes);

        var due = DateTimeOffset.UtcNow.AddMinutes(-3);
        await MakeDueAsync([customer.Id, vendor.Id, item.Id, account.Id], due);
        foreach (var scheduleId in new[] { customer.Id, vendor.Id, item.Id, account.Id })
        {
            var run = await AwaitLatestRunAsync(scheduleId, "Completed");
            Assert.Equal(1, run.GetProperty("succeeded").GetInt32());
            var results = await client.GetStringAsync(run.GetProperty("resultsUrl").GetString()!);
            Assert.Contains("Succeeded", results);
        }
        Assert.Equal(new[] { "Account:New checking:0042", "Customer:New client:hello@example.com", "Item:New widget:stock:8", "Vendor:New supplier:Phnom Penh" },
            qbo.Writes.Order(StringComparer.Ordinal).ToArray());

        await MakeDueAsync([account.Id], due.AddMinutes(1));
        await AwaitLatestRunAsync(account.Id, "NoSource");
        await SendAsync(account.Id, "mixed-accounts.csv", Encoding.UTF8.GetBytes("Label,Kind,Number\nAvailable,Bank,0077\nAlready used number,Bank,0099"));
        await MakeDueAsync([account.Id], due.AddMinutes(2));
        var failed = await AwaitLatestRunAsync(account.Id, "ValidationFailed");
        using var details = JsonDocument.Parse(await client.GetStringAsync($"/api/import-schedules/{account.Id}/runs/{failed.GetProperty("id").GetGuid()}"));
        var invalid = Assert.Single(details.RootElement.GetProperty("validation").EnumerateArray());
        Assert.Equal("Already used number", invalid.GetProperty("refNumber").GetString());
        Assert.Equal("DUPLICATE_ACCOUNT_NUMBER_IN_QBO", invalid.GetProperty("issues")[0].GetProperty("code").GetString());
        Assert.Equal(4, qbo.Writes.Count);

        async Task<(Guid Id, Guid Preset)> ScheduleAsync(string entity, Dictionary<string, string> fields)
        {
            using var presetResponse = await client.PostAsJsonAsync("/api/mappings", new MappingRequest(realm, "Nightly upload", fields, Entity: entity));
            presetResponse.EnsureSuccessStatusCode();
            using var preset = JsonDocument.Parse(await presetResponse.Content.ReadAsStringAsync());
            var presetId = preset.RootElement.GetProperty("id").GetGuid();
            using var response = await client.PostAsJsonAsync("/api/import-schedules", new CreateImportScheduleRequest(entity, realm, entity,
                presetId, "Daily", "UTC", DateTimeOffset.UtcNow.AddHours(1)));
            response.EnsureSuccessStatusCode();
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return (result.RootElement.GetProperty("id").GetGuid(), presetId);
        }

        async Task<HttpResponseMessage> UploadAsync(Guid id, string fileName, byte[] data, string? sheetName = null)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(data), "file", fileName);
            if (sheetName is not null) form.Add(new StringContent(sheetName), "sheetName");
            return await client.PutAsync($"/api/import-schedules/{id}/source", form);
        }

        async Task SendAsync(Guid id, string fileName, byte[] data, string? sheetName = null)
        {
            using var response = await UploadAsync(id, fileName, data, sheetName);
            response.EnsureSuccessStatusCode();
        }

        async Task MakeDueAsync(Guid[] ids, DateTimeOffset at)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.ImportSchedules.Where(x => ids.Contains(x.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRunAt, at));
        }

        async Task<JsonElement> AwaitLatestRunAsync(Guid id, string status)
        {
            var last = "no runs";
            for (var i = 0; i < 120; i++)
            {
                using var history = JsonDocument.Parse(await client.GetStringAsync($"/api/import-schedules/{id}/runs?limit=1"));
                var runs = history.RootElement.GetProperty("runs");
                if (runs.GetArrayLength() > 0)
                {
                    if (runs[0].GetProperty("status").GetString() == status) return runs[0].Clone();
                    last = runs[0].GetRawText();
                }
                await Task.Delay(250);
            }
            throw new InvalidOperationException($"Expected {status}. Last run: {last}");
        }
    }

    private static byte[] Workbook(string[] headers, string[] values)
    {
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("Instructions");
        workbook.AddWorksheet("Upload").Cell(1, 1).InsertData(new[] { headers, values });
        using var memory = new MemoryStream();
        workbook.SaveAs(memory);
        return memory.ToArray();
    }

    private sealed class FakeQbo : IContactGateway, ICatalogGateway
    {
        public ConcurrentBag<string> Writes { get; } = [];
        public Task<IReadOnlyList<ContactConflict>> FindConflictsAsync(string realmId, IReadOnlyList<string> displayNames, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ContactConflict>>([]);
        public Task<string> CreateContactAsync(string realmId, ContactEntity entity, ContactDetails details, CancellationToken ct)
        {
            Writes.Add($"{entity}:{details.DisplayName}:{(entity == ContactEntity.Customer ? details.Email : details.BillingAddress?.City)}");
            return Task.FromResult("contact-id");
        }
        public string? NormalizeAccountSubtype(string value) => value;
        public Task<IReadOnlyList<CatalogIdentity>> FindExistingAsync(string realmId, CatalogEntity entity, IReadOnlyList<CatalogIdentity> candidates, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CatalogIdentity>>(candidates.Any(x => x.AccountNumber == "0099") ? [new("Existing account", "0099")] : []);
        public Task<IReadOnlyList<CatalogAccount>> GetActiveAccountsAsync(string realmId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CatalogAccount>>([
                new("income", "Product Sales", "Product Sales", "Income", "SalesOfProductIncome"),
                new("cost", "Product Costs", "Product Costs", "CostofGoodsSold", "SuppliesMaterialsCogs"),
                new("stock", "Stock", "Stock", "OtherCurrentAsset", "Inventory")]);
        public Task<bool> InventoryEnabledAsync(string realmId, CancellationToken ct) => Task.FromResult(true);
        public Task<string> CreateCatalogEntryAsync(string realmId, CatalogEntity entity, PreparedCatalogEntry entry, CancellationToken ct)
        {
            Writes.Add(entity == CatalogEntity.Account ? $"Account:{entry.Name}:{entry.Account!.Number}"
                : FormattableString.Invariant($"Item:{entry.Name}:{entry.Item!.AssetAccountId}:{entry.Item.QuantityOnHand}"));
            return Task.FromResult("catalog-id");
        }
    }
}
