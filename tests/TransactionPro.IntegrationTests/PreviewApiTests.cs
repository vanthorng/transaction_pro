using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public class PreviewApiTests
{
    [Fact]
    public async Task UnknownRealmReturnsNotFoundBeforeRegionValidation()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.UseImportOrganizationAsync(factory, client);
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent("unknown"), "realmId");
        content.Add(new StringContent("invalid-region"), "region");
        using var response = await client.PostAsync("/api/imports/preview", content);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task SavedMappingPresetCanPreviewRenamedCsv()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.RemoveAll<IQboGateway>(); services.AddScoped<IQboGateway, FakeQbo>();
        }).UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
          .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        var preset = new MappingPreset { RealmId = "realm", Region = "US", Name = "custom", FieldsJson = JsonSerializer.Serialize(new Dictionary<string,string> { ["RefNumber"]="Number", ["Customer"]="Buyer", ["TxnDate"]="Date", ["LineItem"]="Product", ["LineQty"]="Qty", ["LineUnitPrice"]="Price" }) };
        db.RealmConnections.Add(new RealmConnection { RealmId = "realm", OperatorId = "admin" });
        db.MappingPresets.Add(preset);
        await db.SaveChangesAsync();
        using var client = factory.CreateClient();
        await IntuitTestSession.UseImportOrganizationAsync(factory, client);
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent("realm"), "realmId"); content.Add(new StringContent("US"), "region");
        content.Add(new StringContent(preset.Id.ToString()), "presetId");
        content.Add(new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("Number,Buyer,Date,Product,Qty,Price\nA,Acme,2026-12-01,Service,2,10\n")), "file", "custom.csv");
        using var response = await client.PostAsync("/api/imports/preview", content);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("A", json.RootElement.GetProperty("invoices")[0].GetProperty("refNumber").GetString());
        Assert.Equal(1, json.RootElement.GetProperty("previewVersion").GetInt32());
        Assert.Equal("Number", json.RootElement.GetProperty("headers")[0].GetString());
        Assert.Equal("Number", json.RootElement.GetProperty("mapping").GetProperty("RefNumber").GetString());
    }

    [Theory]
    [InlineData("US", "us-realm", "LineTaxable", "TAX")]
    [InlineData("NonUS", "non-us-realm", "LineTaxCode", "VAT")]
    public async Task RegionalWorkbookProducesOneInvoiceAndRealmScopedResults(
        string region, string realmId, string taxHeader, string taxValue)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.RemoveAll<IQboGateway>();
            services.AddScoped<IQboGateway, FakeQbo>();
        }).UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
          .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        db.RealmConnections.AddRange(
            new RealmConnection { RealmId = realmId, OperatorId = "admin" },
            new RealmConnection { RealmId = "other-realm", OperatorId = "admin" });
        await db.SaveChangesAsync();
        using var book = new XLWorkbook();
        var sheet = book.AddWorksheet("Invoices");
        var columns = new[] { "RefNumber", "Customer", "TxnDate", "LineItem", "LineQty", "LineUnitPrice", "Currency", "UnsupportedField", taxHeader };
        for (var c = 0; c < columns.Length; c++) sheet.Cell(1, c + 1).Value = columns[c];
        for (var r = 2; r <= 3; r++)
        {
            sheet.Cell(r, 1).Value = "INV-1"; sheet.Cell(r, 2).Value = "Acme";
            sheet.Cell(r, 3).Value = "2026-12-01"; sheet.Cell(r, 4).Value = "Service";
            sheet.Cell(r, 5).Value = 1; sheet.Cell(r, 6).Value = 10;
            sheet.Cell(r, 9).Value = taxValue;
        }
        using var stream = new MemoryStream(); book.SaveAs(stream);
        var uploadedWorkbook = stream.ToArray();
        using var client = factory.CreateClient();
        await IntuitTestSession.UseImportOrganizationAsync(factory, client);
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(realmId), "realmId");
        content.Add(new StringContent(region), "region");
        content.Add(new ByteArrayContent(uploadedWorkbook) { Headers = { ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet") } }, "file", "sample.xlsx");
        using var response = await client.PostAsync("/api/imports/preview", content);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var invoice = Assert.Single(json.RootElement.GetProperty("invoices").EnumerateArray());
        Assert.Equal(2, invoice.GetProperty("lines").GetArrayLength());
        Assert.Equal(taxHeader, json.RootElement.GetProperty("mapping").GetProperty(taxHeader).GetString());
        Assert.Contains(json.RootElement.GetProperty("ignoredHeaders").EnumerateArray(), x => x.GetString() == "UnsupportedField");
        Assert.Contains(json.RootElement.GetProperty("ignoredHeaders").EnumerateArray(), x => x.GetString() == "Currency");
        var jobId = json.RootElement.GetProperty("jobId").GetGuid();
        using var submitted = await client.PostAsJsonAsync($"/api/imports/{jobId}/submit", new SubmitRequest(realmId, 1, ["INV-1"]));
        Assert.Equal(System.Net.HttpStatusCode.Accepted, submitted.StatusCode);
        string? status = null;
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(500);
            using var check = await client.GetAsync($"/api/imports/{jobId}?realmId={realmId}");
            using var body = JsonDocument.Parse(await check.Content.ReadAsStringAsync());
            status = body.RootElement.GetProperty("status").GetString();
            if (status == "Completed") break;
        }
        Assert.Equal("Completed", status);
        var csv = await client.GetStringAsync($"/api/imports/{jobId}/results.csv?realmId={realmId}");
        Assert.Contains("INV-1", csv);
        Assert.Contains("Succeeded", csv);
        Assert.Contains("SourceRows", csv);
        Assert.Contains("2;3", csv);
        using var wrongRealm = await client.GetAsync($"/api/imports/{jobId}/results.csv?realmId=other-realm");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, wrongRealm.StatusCode);
        Assert.Equal(stream.ToArray(), uploadedWorkbook);
    }

    private sealed class FakeQbo : IQboGateway
    {
        public Task<string> GetCountryAsync(string realmId, CancellationToken ct = default) =>
            Task.FromResult(realmId == "non-us-realm" ? "GB" : "US");
        public Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("1");
        public Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("2");
        public Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("3");
        public Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct = default) => Task.FromResult("3");
    }
}


