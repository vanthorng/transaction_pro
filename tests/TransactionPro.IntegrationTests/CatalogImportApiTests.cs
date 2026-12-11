using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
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

public sealed class CatalogImportApiTests
{
    [Theory]
    [InlineData("accounts", "Accounts", CatalogEntity.Account, false)]
    [InlineData("items", "Products and Services", CatalogEntity.Item, true)]
    public async Task ValidatesAndCreatesOnlySelectedCatalogEntries(string resource, string sheetName, CatalogEntity entity, bool xlsx)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var gateway = new FakeCatalog();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.RemoveAll<ICatalogGateway>();
            services.AddSingleton<ICatalogGateway>(gateway);
        }).UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
          .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, $"{resource}@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Catalog workspace" });
        created.EnsureSuccessStatusCode();
        using var org = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = org.RootElement.GetProperty("id").GetGuid();
        const string realm = "catalog-realm";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var rows = entity == CatalogEntity.Item ? new[]
        {
            new[] { "Name", "Type", "UnitPrice", "Taxable", "IncomeAccount", "ExpenseAccount", "InvAssetAccount", "QtyOnHand", "InvStartDate", "PurchaseCost" },
            ["New entry", "Inventory", "7.50", "Y", "Product Sales", "Product Costs", "Stock", "8", "2026-11-01", "3.20"],
            ["Existing", "Service", "", "N", "Product Sales", "", "", "", "", ""],
            ["Doubled", "Service", "", "", "Product Sales", "", "", "", "", ""],
            ["DOUBLED", "Service", "", "", "Product Sales", "", "", "", "", ""],
            ["Invalid", "Inventory", "", "", "Stock", "", "", "", "", ""],
            ["Late", "Service", "3.00", "", "Product Sales", "", "", "", "", ""]
        } : new[]
        {
            new[] { "Name", "AccountType", "AccountSubType", "AccountNumber" },
            ["New entry", "Cost of Goods Sold", "CostOfLabor", "0042"],
            ["Existing", "Expense", "", ""],
            ["Doubled", "Bank", "Checking", "0200"],
            ["DOUBLED", "Bank", "Checking", "0200"],
            ["Invalid", "Bad type", "NotASubType", ""],
            ["Late", "Bank", "Checking", "0030"],
            ["Existing number", "Bank", "Checking", "0099"]
        };

        using var upload = new MultipartFormDataContent();
        upload.Add(new StringContent(realm), "realmId");
        if (xlsx)
        {
            using var book = new XLWorkbook();
            book.AddWorksheet("Instructions");
            var sheet = book.AddWorksheet(sheetName);
            for (var i = 0; i < rows.Length; i++)
                for (var j = 0; j < rows[i].Length; j++) sheet.Cell(i + 1, j + 1).Value = rows[i][j];
            sheet.Cell(2, 9).Value = new DateTime(2026, 11, 1);
            using var memory = new MemoryStream();
            book.SaveAs(memory);
            upload.Add(new ByteArrayContent(memory.ToArray()), "file", "inventory.xlsx");
            upload.Add(new StringContent(sheetName), "sheetName");
        }
        else
            upload.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(string.Join('\n', rows.Select(row => string.Join(',', row))))),
                "file", "accounts.csv");
        using var preview = await client.PostAsync($"/api/imports/{resource}/preview", upload);
        preview.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await preview.Content.ReadAsStringAsync());
        var id = json.RootElement.GetProperty("jobId").GetGuid();
        var version = json.RootElement.GetProperty("previewVersion").GetInt32();
        var entries = json.RootElement.GetProperty("entries").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!);
        void HasIssue(string name, string code) => Assert.Contains(entries[name].GetProperty("issues").EnumerateArray(),
            issue => issue.GetProperty("code").GetString() == code);

        Assert.Equal(entity.ToString(), json.RootElement.GetProperty("entity").GetString());
        Assert.Empty(entries["New entry"].GetProperty("issues").EnumerateArray());
        Assert.Empty(gateway.Created);
        HasIssue("Existing", "DUPLICATE_NAME_IN_QBO");
        HasIssue("Doubled", "DUPLICATE_NAME_IN_FILE");
        if (entity == CatalogEntity.Item)
        {
            HasIssue("Invalid", "INVENTORY_FIELDS_REQUIRED");
            HasIssue("Invalid", "ACCOUNT_REFERENCE_INVALID");
        }
        else
        {
            HasIssue("Invalid", "ACCOUNT_TYPE_INVALID");
            HasIssue("Invalid", "ACCOUNT_SUBTYPE_INVALID");
            HasIssue("Doubled", "DUPLICATE_ACCOUNT_NUMBER_IN_FILE");
            HasIssue("Existing number", "DUPLICATE_ACCOUNT_NUMBER_IN_QBO");
        }

        var request = new CatalogSubmitRequest(realm, version, ["New entry", "Invalid"]);
        var submit = $"/api/imports/{resource}/{id}/submit";
        using var rejected = await client.PostAsJsonAsync(submit, request);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var other = entity == CatalogEntity.Item ? "accounts" : "items";
        using var wrongRoute = await client.PostAsJsonAsync($"/api/imports/{other}/{id}/submit", request);
        Assert.Equal(HttpStatusCode.NotFound, wrongRoute.StatusCode);
        gateway.LateConflict = true;
        using var queued = await client.PostAsJsonAsync(submit, request with { Names = ["new ENTRY", "Late"] });
        Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);

        string? status = null;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(250);
            using var job = JsonDocument.Parse(await client.GetStringAsync(queued.Headers.Location));
            status = job.RootElement.GetProperty("status").GetString();
            if (status == "Completed") break;
        }
        Assert.Equal("Completed", status);
        var saved = Assert.Single(gateway.Created);
        Assert.Equal(entity, saved.Entity);
        Assert.Equal("New entry", saved.Entry.Name);
        if (entity == CatalogEntity.Item)
        {
            Assert.Equal("stock", saved.Entry.Item!.AssetAccountId);
            Assert.Equal(3.20m, saved.Entry.Item.PurchaseCost);
        }
        else
        {
            Assert.Equal("0042", saved.Entry.Account!.Number);
            Assert.Equal("CostofGoodsSold", saved.Entry.Account.Type);
        }
        var csv = await client.GetStringAsync($"/api/imports/{id}/results.csv?realmId={realm}");
        Assert.Contains("\"New entry\",\"2\",\"Succeeded\",\"catalog-id\"", csv);
        Assert.Contains("\"Late\",\"7\",\"NeedsReview\"", csv);
        Assert.Contains(entity == CatalogEntity.Account ? "DUPLICATE_ACCOUNT_IN_QBO" : "DUPLICATE_NAME_IN_QBO", csv);

        var retryPath = $"/api/imports/{resource}/{id}/retry";
        using var blockedRetry = await client.PostAsJsonAsync(retryPath, new CatalogRetryRequest(realm, "late"));
        Assert.Equal(HttpStatusCode.Conflict, blockedRetry.StatusCode);
        gateway.LateConflict = false;
        using var acceptedRetry = await client.PostAsJsonAsync(retryPath, new CatalogRetryRequest(realm, "late"));
        Assert.Equal(HttpStatusCode.Accepted, acceptedRetry.StatusCode);

        if (entity == CatalogEntity.Account)
        {
            using var secondFile = new MultipartFormDataContent();
            secondFile.Add(new StringContent(realm), "realmId");
            secondFile.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("Name,AccountType,AccountNumber\nDifferent name,Bank,0042\n")),
                "file", "other-account.csv");
            using var secondPreview = await client.PostAsync("/api/imports/accounts/preview", secondFile);
            secondPreview.EnsureSuccessStatusCode();
            using var second = JsonDocument.Parse(await secondPreview.Content.ReadAsStringAsync());
            var secondId = second.RootElement.GetProperty("jobId").GetGuid();
            var secondVersion = second.RootElement.GetProperty("previewVersion").GetInt32();
            using var reserved = await client.PostAsJsonAsync($"/api/imports/accounts/{secondId}/submit",
                new CatalogSubmitRequest(realm, secondVersion, ["Different name"]));
            Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);
            Assert.Contains("already reserved", await reserved.Content.ReadAsStringAsync());
        }
    }

    private sealed class FakeCatalog : ICatalogGateway
    {
        public volatile bool LateConflict;
        public ConcurrentBag<(CatalogEntity Entity, PreparedCatalogEntry Entry)> Created { get; } = [];
        public string? NormalizeAccountSubtype(string value) => value is "Checking" or "CostOfLabor" ? value : null;
        public Task<bool> InventoryEnabledAsync(string realmId, CancellationToken ct) => Task.FromResult(true);
        public Task<IReadOnlyList<CatalogAccount>> GetActiveAccountsAsync(string realmId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CatalogAccount>>([
                new("income", "Product Sales", "Product Sales", "Income", "SalesOfProductIncome"),
                new("cost", "Product Costs", "Product Costs", "CostofGoodsSold", "SuppliesMaterialsCogs"),
                new("stock", "Stock", "Stock", "OtherCurrentAsset", "Inventory")]);
        public Task<IReadOnlyList<CatalogIdentity>> FindExistingAsync(string realmId, CatalogEntity entity,
            IReadOnlyList<CatalogIdentity> candidates, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CatalogIdentity>>(candidates.SelectMany(candidate => candidate switch
            {
                { Name: "Existing" } => new[] { candidate },
                { AccountNumber: "0099" } => [new("Another QBO account", "0099")],
                { AccountNumber: "0030" } when LateConflict => [new("Late QBO account", "0030")],
                { Name: "Late" } when LateConflict => [candidate],
                _ => []
            }).ToArray());
        public Task<string> CreateCatalogEntryAsync(string realmId, CatalogEntity entity, PreparedCatalogEntry entry, CancellationToken ct)
        {
            Created.Add((entity, entry));
            return Task.FromResult("catalog-id");
        }
    }
}
