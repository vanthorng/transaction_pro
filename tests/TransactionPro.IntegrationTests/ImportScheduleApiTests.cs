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

public sealed class ImportScheduleApiTests
{
    [Fact]
    public async Task UsesSavedMappingsConsumesSourcesOnceAndRecordsRunOutcomes()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var qbo = new FakeQbo();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.RemoveAll<IQboGateway>().AddSingleton<IQboGateway>(qbo);
            services.RemoveAll<IBillGateway>().AddSingleton<IBillGateway>(qbo);
        }).UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
          .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "scheduler@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Scheduled workspace" });
        created.EnsureSuccessStatusCode();
        using var org = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = org.RootElement.GetProperty("id").GetGuid();
        const string realm = "schedule-test-realm";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var invoicePreset = await SaveMappingAsync(new MappingRequest(realm, "Upload", new()
        {
            ["RefNumber"] = "Document", ["TxnDate"] = "Date", ["Customer"] = "Client", ["LineItem"] = "Product", ["LineAmount"] = "Amount"
        }, "US"));
        var billPreset = await SaveMappingAsync(new MappingRequest(realm, "Upload", new()
        {
            ["RefNumber"] = "Document", ["TxnDate"] = "Date", ["Vendor"] = "Supplier", ["ExpenseAccount"] = "Ledger", ["ExpenseAmount"] = "Amount"
        }, "US", "Bill"));
        var due = DateTimeOffset.UtcNow.AddHours(1);
        var invoice = new CreateImportScheduleRequest("Invoices nightly", realm, "Invoice", invoicePreset, "Daily", "UTC", due);
        using var wrongPreset = await client.PostAsJsonAsync("/api/import-schedules", invoice with { PresetId = billPreset });
        Assert.Equal(HttpStatusCode.NotFound, wrongPreset.StatusCode);
        var invoiceSchedule = await CreateScheduleAsync(invoice);
        var billSchedule = await CreateScheduleAsync(invoice with { Name = "Bills today", Entity = "Bill", PresetId = billPreset, Frequency = "OneTime" });

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.MappingPresets.Where(x => x.Id == invoicePreset).ExecuteUpdateAsync(s => s.SetProperty(x => x.FieldsJson, "{}"));
        }
        const string invoiceHeader = "Document,Date,Client,Product,Amount\n";
        using var unmapped = await UploadAsync(invoiceSchedule,
            Encoding.UTF8.GetBytes("Document,Date,Client,Product,Amount,Extra\nI-1,2026-12-01,Client,Widget,12,unexpected\n"), "bad.csv");
        Assert.Equal(HttpStatusCode.BadRequest, unmapped.StatusCode);
        using var invoiceFile = await UploadAsync(invoiceSchedule, Encoding.UTF8.GetBytes(invoiceHeader + "I-1,2026-12-01,Client,Widget,12\n"), "invoices.csv");
        invoiceFile.EnsureSuccessStatusCode();
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("Instructions");
        var sheet = workbook.AddWorksheet("Bills to send");
        sheet.Cell(1, 1).InsertData(new[] { new[] { "Document", "Date", "Supplier", "Ledger", "Amount" }, new[] { "B-1", "2026-12-01", "Supplier", "Office", "20" } });
        using var xlsx = new MemoryStream();
        workbook.SaveAs(xlsx);
        using var billFile = await UploadAsync(billSchedule, xlsx.ToArray(), "bills.xlsx", "Bills to send");
        billFile.EnsureSuccessStatusCode();
        Assert.Empty(qbo.Writes);

        using var pause = await client.PatchAsJsonAsync($"/api/import-schedules/{invoiceSchedule}", new { active = false });
        pause.EnsureSuccessStatusCode();
        using var resume = await client.PatchAsJsonAsync($"/api/import-schedules/{invoiceSchedule}", new { active = true });
        resume.EnsureSuccessStatusCode();
        var anchor = DateTimeOffset.UtcNow;
        await MakeDueAsync(invoiceSchedule, anchor.AddMinutes(-3));
        await MakeDueAsync(billSchedule, anchor.AddMinutes(-3));
        var invoiceRun = await AwaitRunAsync(invoiceSchedule, "Completed");
        var billRun = await AwaitRunAsync(billSchedule, "Completed");
        Assert.Equal(1, invoiceRun.GetProperty("succeeded").GetInt32());
        Assert.Equal(1, billRun.GetProperty("succeeded").GetInt32());
        Assert.Contains("I-1", await client.GetStringAsync(invoiceRun.GetProperty("resultsUrl").GetString()!));
        Assert.Contains("B-1", await client.GetStringAsync(billRun.GetProperty("resultsUrl").GetString()!));
        Assert.Equal(new[] { "Bill:B-1:20", "Invoice:I-1:12" }, qbo.Writes.Order().ToArray());

        await MakeDueAsync(invoiceSchedule, anchor.AddMinutes(-2));
        await AwaitRunAsync(invoiceSchedule, "NoSource");
        using var mixed = await UploadAsync(invoiceSchedule,
            Encoding.UTF8.GetBytes(invoiceHeader + "I-2,2026-12-01,Client,Widget,12\nI-3,BAD,Client,Widget,12\n"), "mixed.csv");
        mixed.EnsureSuccessStatusCode();
        await MakeDueAsync(invoiceSchedule, anchor.AddMinutes(-1));
        var failed = await AwaitRunAsync(invoiceSchedule, "ValidationFailed");
        var runId = failed.GetProperty("id").GetGuid();
        using var details = JsonDocument.Parse(await client.GetStringAsync($"/api/import-schedules/{invoiceSchedule}/runs/{runId}"));
        Assert.Contains(details.RootElement.GetProperty("validation").EnumerateArray(), x => x.GetProperty("refNumber").GetString() == "I-3");
        Assert.Equal(2, qbo.Writes.Count);
        using var page = JsonDocument.Parse(await client.GetStringAsync($"/api/import-schedules/{invoiceSchedule}/runs?limit=2"));
        Assert.Equal(2, page.RootElement.GetProperty("runs").GetArrayLength());
        Assert.Equal(JsonValueKind.String, page.RootElement.GetProperty("nextBefore").ValueKind);
        using var scopeAfter = factory.Services.CreateScope();
        var after = scopeAfter.ServiceProvider.GetRequiredService<ImportDbContext>();
        Assert.Equal(4, await after.ImportScheduleRuns.CountAsync());
        Assert.False(await after.ImportScheduleRuns.AnyAsync(x => x.SourceBytes != null));
        Assert.False(await after.ImportSchedules.AnyAsync(x => x.SourceBytes != null));

        async Task<Guid> SaveMappingAsync(MappingRequest request)
        {
            using var response = await client.PostAsJsonAsync("/api/mappings", request);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("id").GetGuid();
        }

        async Task<Guid> CreateScheduleAsync(CreateImportScheduleRequest request)
        {
            using var response = await client.PostAsJsonAsync("/api/import-schedules", request);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return json.RootElement.GetProperty("id").GetGuid();
        }

        async Task<HttpResponseMessage> UploadAsync(Guid id, byte[] data, string name, string? sheetName = null)
        {
            using var file = new MultipartFormDataContent();
            file.Add(new ByteArrayContent(data), "file", name);
            if (sheetName is not null) file.Add(new StringContent(sheetName), "sheetName");
            return await client.PutAsync($"/api/import-schedules/{id}/source", file);
        }

        async Task MakeDueAsync(Guid id, DateTimeOffset at)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.ImportSchedules.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRunAt, at));
        }

        async Task<JsonElement> AwaitRunAsync(Guid id, string status)
        {
            var last = "no runs";
            for (var i = 0; i < 120; i++)
            {
                using var history = JsonDocument.Parse(await client.GetStringAsync($"/api/import-schedules/{id}/runs"));
                foreach (var run in history.RootElement.GetProperty("runs").EnumerateArray())
                {
                    if (run.GetProperty("status").GetString() == status) return run.Clone();
                    last = run.GetRawText();
                }
                await Task.Delay(250);
            }
            throw new InvalidOperationException($"Expected run status {status}. Last result: {last}");
        }
    }

    private sealed class FakeQbo : IQboGateway, IBillGateway
    {
        public ConcurrentBag<string> Writes { get; } = [];
        public Task<string> GetCountryAsync(string realmId, CancellationToken ct = default) => Task.FromResult("US");
        public Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("customer");
        public Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("item");
        public Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> FindBillIdAsync(string realmId, string vendorId, string refNumber, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<string?> ResolveAsync(string realmId, BillReference type, string name, CancellationToken ct) => Task.FromResult<string?>(type.ToString());
        public Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct = default)
        {
            Writes.Add(FormattableString.Invariant($"Invoice:{invoice.RefNumber}:{invoice.Lines.Single().Amount}"));
            return Task.FromResult("invoice-id");
        }
        public Task<string> CreateBillAsync(string realmId, PreparedBill bill, CancellationToken ct)
        {
            Writes.Add(FormattableString.Invariant($"Bill:{bill.RefNumber}:{bill.Lines.Single().Amount}"));
            return Task.FromResult("bill-id");
        }
    }
}
