using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class ExportApiTests
{
    [Theory]
    [InlineData("Customer", "DisplayName", "\"Acme, Inc\"")]
    [InlineData("Vendor", "CompanyName", "Supply Co")]
    [InlineData("Item", "Sku", "A-100")]
    [InlineData("Account", "AccountNumber", "1100")]
    [InlineData("Bill", "VendorId", "42")]
    [InlineData("SalesReceipt", "DepositToAccountId", "12")]
    [InlineData("CreditMemo", "Balance", "8.25")]
    public async Task OwnerCanPreviewAndDownloadSelectedFields(string entity, string field, string expected)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => { services.RemoveAll<IExportGateway>(); services.AddScoped<IExportGateway, FakeExportGateway>(); })
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "export@example.com");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Export org" });
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = body.RootElement.GetProperty("id").GetGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = "export-realm", OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var trial = await client.PostAsync("/api/subscriptions/trial", null)) trial.EnsureSuccessStatusCode();
        var dateFilters = entity is "Bill" or "SalesReceipt" or "CreditMemo";
        var from = dateFilters ? "2026-11-01" : null;
        var to = dateFilters ? "2026-11-30" : null;
        var request = new { realmId = "export-realm", entity, fields = new[] { field, "Id" }, from, to };
        using var capabilities = await client.GetFromJsonAsync<JsonDocument>($"/api/exports/capabilities/{entity.ToLowerInvariant()}");
        Assert.NotNull(capabilities);
        Assert.Equal(entity, capabilities.RootElement.GetProperty("entity").GetString());
        Assert.Equal(dateFilters, capabilities.RootElement.GetProperty("supportsTransactionDate").GetBoolean());
        Assert.Contains(capabilities.RootElement.GetProperty("fields").EnumerateArray(), value => value.GetString() == field);
        using var preview = await client.PostAsJsonAsync("/api/exports/preview", request);
        preview.EnsureSuccessStatusCode();
        using var previewBody = JsonDocument.Parse(await preview.Content.ReadAsStringAsync());
        var projected = previewBody.RootElement.GetProperty("rows")[0];
        Assert.Equal(new[] { field, "Id" }, projected.EnumerateObject().Select(x => x.Name));
        Assert.Equal(expected.Trim('"'), projected.GetProperty(field).GetString());
        if (dateFilters)
        {
            using var reversed = await client.PostAsJsonAsync("/api/exports/preview", request with { from = to, to = from });
            Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);
        }
        else
        {
            using var invalid = await client.PostAsJsonAsync("/api/exports/preview", request with { from = "2026-11-01" });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var response = await client.PostAsJsonAsync("/api/exports", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var jobId = result.RootElement.GetProperty("jobId").GetGuid();
        using var download = await client.GetAsync($"/api/exports/{jobId}/download");
        download.EnsureSuccessStatusCode();
        Assert.Equal($"{field},Id\r\n{expected},7\r\n", await download.Content.ReadAsStringAsync());
        using var disconnected = await client.DeleteAsync("/api/companies/export-realm");
        disconnected.EnsureSuccessStatusCode();
        using var historicalDownload = await client.GetAsync($"/api/exports/{jobId}/download");
        historicalDownload.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task OneTimeScheduleRunsAndCreatesDownloadableExport()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => { services.RemoveAll<IExportGateway>(); services.AddScoped<IExportGateway, FakeExportGateway>(); })
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "schedule@example.com");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Schedule org" });
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = body.RootElement.GetProperty("id").GetGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = "schedule-realm", OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var trial = await client.PostAsync("/api/subscriptions/trial", null)) trial.EnsureSuccessStatusCode();
        using var scheduled = await client.PostAsJsonAsync("/api/schedules", new
        {
            realmId = "schedule-realm", entity = "Bill", fields = new[] { "Id", "DocNumber" },
            frequency = "OneTime", timeZoneId = "UTC", nextRunAt = DateTimeOffset.UtcNow.AddSeconds(-2), lookbackDays = 5
        });
        Assert.Equal(HttpStatusCode.Created, scheduled.StatusCode);
        Guid? jobId = null;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500);
            using var history = await client.GetAsync("/api/exports");
            using var jobs = JsonDocument.Parse(await history.Content.ReadAsStringAsync());
            var first = jobs.RootElement.EnumerateArray().FirstOrDefault();
            if (first.ValueKind == JsonValueKind.Object && first.GetProperty("status").GetString() == "Completed")
            { jobId = first.GetProperty("id").GetGuid(); break; }
        }
        Assert.NotNull(jobId);
        using var download = await client.GetAsync($"/api/exports/{jobId}/download");
        download.EnsureSuccessStatusCode();
        var csv = await download.Content.ReadAsStringAsync();
        Assert.Contains("scheduled-bill-window", csv);
    }

    [Fact]
    public async Task InterruptedExportIsMarkedFailedInsteadOfStayingRunningForever()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        Guid jobId;
        Guid directJobId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var job = new ExportJob
            {
                OrganizationId = TenantIds.Legacy, RealmId = "old", Entity = "Customer",
                Status = "Running", ClaimedAt = DateTimeOffset.UtcNow.AddMinutes(-31)
            };
            db.ExportJobs.Add(job);
            var directJob = new ExportJob
            {
                OrganizationId = TenantIds.Legacy, RealmId = "old", Entity = "Customer",
                Status = "Running", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-31)
            };
            db.ExportJobs.Add(directJob);
            await db.SaveChangesAsync();
            jobId = job.Id;
            directJobId = directJob.Id;
        }
        var failed = false;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500);
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            failed = (await db.ExportJobs.FindAsync(jobId))?.Status == "Failed" &&
                (await db.ExportJobs.FindAsync(directJobId))?.Status == "Failed";
            if (failed) break;
        }
        Assert.True(failed);
    }

    [Fact]
    public async Task QueuedScheduleDoesNotExportAfterCreatorLosesAccess()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => { services.RemoveAll<IExportGateway>(); services.AddScoped<IExportGateway, FakeExportGateway>(); })
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        Guid jobId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = "revoked", OperatorId = "admin" });
            var schedule = new ExportSchedule
            {
                OrganizationId = TenantIds.Legacy, CreatedByUserId = Guid.NewGuid(),
                RealmId = "revoked", Entity = "Customer", FieldsJson = "[\"Id\"]",
                Active = false, NextRunAt = DateTimeOffset.UtcNow.AddHours(1)
            };
            db.ExportSchedules.Add(schedule);
            var job = new ExportJob
            {
                OrganizationId = TenantIds.Legacy, RealmId = "revoked", Entity = "Customer",
                FieldsJson = "[\"Id\"]", Status = "Queued", ScheduleId = schedule.Id,
                ScheduledAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            };
            db.ExportJobs.Add(job);
            await db.SaveChangesAsync();
            jobId = job.Id;
        }
        string? error = null;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500);
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var job = await db.ExportJobs.FindAsync(jobId);
            if (job?.Status == "Failed") { error = job.Error; break; }
        }
        Assert.Equal("company_access_removed", error);
    }

    private sealed class FakeExportGateway : IExportGateway
    {
        public Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> QueryAsync(string realmId, ExportSpec spec,
            DateOnly? from, DateOnly? to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, string>>>([
                new Dictionary<string, string> { ["Id"] = "7", ["DisplayName"] = "Acme, Inc",
                    ["CompanyName"] = "Supply Co", ["Sku"] = "A-100", ["AccountNumber"] = "1100", ["VendorId"] = "42",
                    ["DepositToAccountId"] = spec.Entity == "SalesReceipt" &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "12" : "",
                    ["Balance"] = spec.Entity == "CreditMemo" &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "8.25" : "",
                    ["DocNumber"] = from is DateOnly start && to is DateOnly end && end.DayNumber - start.DayNumber == 5
                        ? "scheduled-bill-window" : "no-window" }
            ]);
    }
}
