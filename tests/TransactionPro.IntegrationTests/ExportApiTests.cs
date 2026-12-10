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
    [Fact]
    public async Task OwnerCanExportSelectedCustomerFieldsAndDownloadHistoryArtifact()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => { services.RemoveAll<IExportGateway>(); services.AddScoped<IExportGateway, FakeExportGateway>(); })
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var register = await client.PostAsJsonAsync("/api/auth/register", new { email = "export@example.com", password = "Strong-Passw0rd!" });
        register.EnsureSuccessStatusCode();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "export@example.com", password = "Strong-Passw0rd!" });
        login.EnsureSuccessStatusCode();
        using var token = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.RootElement.GetProperty("accessToken").GetString());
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
        await ActivateTrialAsync(factory, client, "export@example.com", "export-subject");
        using var response = await client.PostAsJsonAsync("/api/exports", new { realmId = "export-realm", entity = "Customer", fields = new[] { "DisplayName", "Id" } });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var jobId = result.RootElement.GetProperty("jobId").GetGuid();
        using var download = await client.GetAsync($"/api/exports/{jobId}/download");
        download.EnsureSuccessStatusCode();
        Assert.Equal("DisplayName,Id\r\n\"Acme, Inc\",7\r\n", await download.Content.ReadAsStringAsync());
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
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var register = await client.PostAsJsonAsync("/api/auth/register", new { email = "schedule@example.com", password = "Strong-Passw0rd!" });
        register.EnsureSuccessStatusCode();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "schedule@example.com", password = "Strong-Passw0rd!" });
        using var token = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.RootElement.GetProperty("accessToken").GetString());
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
        await ActivateTrialAsync(factory, client, "schedule@example.com", "schedule-subject");
        using var scheduled = await client.PostAsJsonAsync("/api/schedules", new
        {
            realmId = "schedule-realm", entity = "Customer", fields = new[] { "Id", "DisplayName" },
            frequency = "OneTime", timeZoneId = "UTC", nextRunAt = DateTimeOffset.UtcNow.AddSeconds(-2)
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
        Assert.Contains("Acme, Inc", await download.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task InterruptedExportIsMarkedFailedInsteadOfStayingRunningForever()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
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
            .UseSetting("Operator:ApiKey", "test-key")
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

    private static async Task ActivateTrialAsync(WebApplicationFactory<Program> factory, HttpClient client, string email, string subject)
    {
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var userId = await db.Users.Where(x => x.Email == email).Select(x => x.Id).SingleAsync();
            db.UserLogins.Add(new IdentityUserLogin<Guid> { UserId = userId, LoginProvider = "Intuit", ProviderKey = subject, ProviderDisplayName = "Intuit" });
            await db.SaveChangesAsync();
        }
        using var response = await client.PostAsync("/api/subscriptions/trial", null);
        response.EnsureSuccessStatusCode();
    }

    private sealed class FakeExportGateway : IExportGateway
    {
        public Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> QueryAsync(string realmId, ExportSpec spec,
            DateOnly? from, DateOnly? to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, string>>>([
                new Dictionary<string, string> { ["Id"] = "7", ["DisplayName"] = "Acme, Inc" }
            ]);
    }
}
