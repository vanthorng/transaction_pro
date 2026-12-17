using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Testcontainers.PostgreSql;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class SubscriptionApiTests
{
    [Fact]
    public async Task NewOrganizationHasNoTrialUntilStart()
    {
        await using var h = await ApiHarness.StartAsync();
        using var owner = await h.CreateUserAsync("owner-new@example.test");
        var orgId = await h.CreateOrganizationAsync(owner, "New organization");
        owner.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var trial = await owner.GetAsync("/api/trial");
        trial.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await trial.Content.ReadAsStringAsync());
        Assert.Equal("NotStarted", body.RootElement.GetProperty("status").GetString());
        using var entitlement = await owner.GetAsync("/api/entitlements");
        entitlement.EnsureSuccessStatusCode();
        using var ent = JsonDocument.Parse(await entitlement.Content.ReadAsStringAsync());
        Assert.False(ent.RootElement.GetProperty("canStartWork").GetBoolean());
    }

    [Fact]
    public async Task OwnerWithIntuitLinkStartsThirtyDayUnlimitedTrialOnce()
    {
        await using var h = await ApiHarness.StartAsync();
        using var owner = await h.CreateUserAsync("owner-trial@example.test");
        var orgId = await h.CreateOrganizationAsync(owner, "Trial organization");
        await h.LinkAsync("owner-trial@example.test", "subject-trial");
        owner.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var first = await owner.PostAsync("/api/subscriptions/trial", null);
        first.EnsureSuccessStatusCode();
        using var second = await owner.PostAsync("/api/subscriptions/trial", null);
        second.EnsureSuccessStatusCode();
        using var a = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        using var b = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(a.RootElement.GetProperty("id").GetGuid(), b.RootElement.GetProperty("id").GetGuid());
        var start = a.RootElement.GetProperty("startedAt").GetDateTimeOffset();
        var end = a.RootElement.GetProperty("endsAt").GetDateTimeOffset();
        Assert.Equal(TimeSpan.FromDays(30), end - start);
        Assert.Equal(end, b.RootElement.GetProperty("endsAt").GetDateTimeOffset());
        using var ent = await owner.GetAsync("/api/entitlements");
        ent.EnsureSuccessStatusCode();
        using var e = JsonDocument.Parse(await ent.Content.ReadAsStringAsync());
        Assert.True(e.RootElement.GetProperty("canStartWork").GetBoolean());
        Assert.Equal(1, e.RootElement.GetProperty("companyLimit").GetInt32());
        Assert.Equal(JsonValueKind.Null, e.RootElement.GetProperty("monthlyRecordLimit").ValueKind);
    }

    [Fact]
    public async Task ConcurrentStartsProduceOneTrial()
    {
        await using var h = await ApiHarness.StartAsync();
        using var owner = await h.CreateUserAsync("owner-concurrent@example.test");
        var orgId = await h.CreateOrganizationAsync(owner, "Concurrent");
        await h.LinkAsync("owner-concurrent@example.test", "subject-concurrent");
        owner.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        var responses = await Task.WhenAll(owner.PostAsync("/api/subscriptions/trial", null), owner.PostAsync("/api/subscriptions/trial", null));
        foreach (var response in responses) response.EnsureSuccessStatusCode();
        using var scope = h.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        Assert.Equal(1, await db.OrganizationSubscriptions.CountAsync(x => x.OrganizationId == orgId && x.PlanKey == "trial"));
        Assert.Equal(1, await db.TrialClaims.CountAsync(x => x.ProviderSubject == "subject-concurrent"));
    }

    [Fact]
    public async Task SameSubjectCannotTrialSecondOrganization()
    {
        await using var h = await ApiHarness.StartAsync();
        using var owner = await h.CreateUserAsync("owner-second@example.test");
        await h.LinkAsync("owner-second@example.test", "subject-second");
        var firstOrg = await h.CreateOrganizationAsync(owner, "First");
        var secondOrg = await h.CreateOrganizationAsync(owner, "Second");
        owner.DefaultRequestHeaders.Add("X-Organization-Id", firstOrg.ToString());
        using var first = await owner.PostAsync("/api/subscriptions/trial", null);
        first.EnsureSuccessStatusCode();
        owner.DefaultRequestHeaders.Remove("X-Organization-Id");
        owner.DefaultRequestHeaders.Add("X-Organization-Id", secondOrg.ToString());
        using var second = await owner.PostAsync("/api/subscriptions/trial", null);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("trial_already_used", await second.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task LinkedMigratedOwnerCannotTrialAgain()
    {
        await using var h = await ApiHarness.StartAsync();
        using var owner = await h.CreateUserAsync("owner-migrated@example.test");
        var oldOrg = await h.CreateOrganizationAsync(owner, "Old");
        var newOrg = await h.CreateOrganizationAsync(owner, "New");
        await h.LinkAsync("owner-migrated@example.test", "subject-migrated");
        using (var scope = h.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.OrganizationSubscriptions.Add(new OrganizationSubscription { OrganizationId = oldOrg, PlanKey = "trial", Interval = "Trial",
                Status = "TrialExpired", StartedAt = DateTimeOffset.UtcNow.AddDays(-40), EndsAt = DateTimeOffset.UtcNow.AddDays(-10) });
            await db.SaveChangesAsync();
        }
        owner.DefaultRequestHeaders.Add("X-Organization-Id", newOrg.ToString());
        using var response = await owner.PostAsync("/api/subscriptions/trial", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("trial_already_used", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task PaidChoiceIsPendingAndCannotUnlockWork()
    {
        await using var h = await ApiHarness.StartAsync();
        using var owner = await h.CreateUserAsync("owner-paid@example.test");
        var orgId = await h.CreateOrganizationAsync(owner, "Pending paid");
        owner.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var selected = await owner.PutAsJsonAsync("/api/subscriptions/selection", new { planKey = "growth", interval = "Annual" });
        selected.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await selected.Content.ReadAsStringAsync());
        Assert.Equal("PendingBilling", body.RootElement.GetProperty("status").GetString());
        using var entitlement = await owner.GetAsync("/api/entitlements");
        entitlement.EnsureSuccessStatusCode();
        using var ent = JsonDocument.Parse(await entitlement.Content.ReadAsStringAsync());
        Assert.False(ent.RootElement.GetProperty("canStartWork").GetBoolean());
        using var subscriptions = await owner.GetAsync("/api/subscriptions");
        subscriptions.EnsureSuccessStatusCode();
        Assert.Contains("PendingBilling", await subscriptions.Content.ReadAsStringAsync());
        using var connection = await owner.GetAsync("/api/connections/start/");
        Assert.Equal(HttpStatusCode.Forbidden, connection.StatusCode);
        Assert.Contains("paid_plan_pending", await connection.Content.ReadAsStringAsync());
        foreach (var path in new[] { "/api/exports/preview", "/api/imports/preview", "/api/schedules" })
        {
            using var work = await owner.PostAsJsonAsync(path, new { });
            Assert.Equal(HttpStatusCode.Forbidden, work.StatusCode);
            Assert.Contains("paid_plan_pending", await work.Content.ReadAsStringAsync());
        }
        using var withdraw = await owner.DeleteAsync("/api/subscriptions/selection");
        Assert.Equal(HttpStatusCode.NoContent, withdraw.StatusCode);
        using var history = await owner.GetAsync("/api/subscriptions");
        Assert.Contains("Withdrawn", await history.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ExpiredTrialBlocksNewAndQueuedWorkButKeepsHistoryAndDownloads()
    {
        await using var h = await ApiHarness.StartAsync();
        using var owner = await h.CreateUserAsync("expired-owner@example.test");
        var orgId = await h.CreateOrganizationAsync(owner, "Expired trial");
        owner.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var trial = await owner.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        const string realmId = "expired-trial-realm";
        const string csv = "Id\r\n7\r\n";
        var now = DateTimeOffset.UtcNow;
        var finished = new ExportJob
        {
            OrganizationId = orgId, RealmId = realmId, Entity = "Customer",
            Status = "Completed", CsvData = csv, CompletedAt = now, ExpiresAt = now.AddDays(1)
        };
        var schedule = new ExportSchedule
        {
            OrganizationId = orgId, RealmId = realmId, Entity = "Customer",
            Active = false, NextRunAt = now.AddMinutes(-1), FieldsJson = "[\"Id\"]"
        };
        var queued = new ExportJob
        {
            OrganizationId = orgId, RealmId = realmId, Entity = "Customer", Status = "Queued",
            FieldsJson = schedule.FieldsJson, ScheduleId = schedule.Id, ScheduledAt = schedule.NextRunAt
        };
        using (var scope = h.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.OrganizationSubscriptions.Where(x => x.OrganizationId == orgId && x.PlanKey == "trial")
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.StartedAt, now.AddDays(-31))
                    .SetProperty(t => t.EndsAt, now.AddDays(-1)));
            db.RealmConnections.Add(new RealmConnection { RealmId = realmId, OrganizationId = orgId, OperatorId = orgId.ToString() });
            db.ExportSchedules.Add(schedule);
            db.ExportJobs.AddRange(finished, queued);
            await db.SaveChangesAsync();
        }

        using var connection = await owner.GetAsync("/api/connections/start");
        Assert.Equal(HttpStatusCode.Forbidden, connection.StatusCode);
        foreach (var endpoint in new[] { "/api/exports/preview", "/api/imports/preview", "/api/schedules" })
        {
            using var blocked = await owner.PostAsJsonAsync(endpoint, new { });
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
            Assert.Contains("trial_expired", await blocked.Content.ReadAsStringAsync());
        }
        Assert.Contains("TrialExpired", await owner.GetStringAsync("/api/subscriptions"));
        Assert.Equal(csv, await owner.GetStringAsync($"/api/exports/{finished.Id}/download"));

        string? workerError = null;
        using var workerTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (workerError is null)
        {
            using var scope = h.Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var run = await db.ExportJobs.AsNoTracking().SingleAsync(x => x.Id == queued.Id, workerTimeout.Token);
            if (run.Status is "Failed" or "Completed")
            {
                Assert.Equal("Failed", run.Status);
                workerError = run.Error;
                break;
            }
            await Task.Delay(250, workerTimeout.Token);
        }
        Assert.Equal("trial_expired", workerError);
    }

    [Fact]
    public async Task MemberCannotChangeSubscription()
    {
        await using var h = await ApiHarness.StartAsync();
        using var owner = await h.CreateUserAsync("owner-member@example.test");
        using var member = await h.CreateUserAsync("member@example.test");
        var orgId = await h.CreateOrganizationAsync(owner, "Members");
        await h.LinkAsync("member@example.test", "member-subject");
        using (var scope = h.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var memberId = await db.Users.Where(x => x.Email == "member@example.test").Select(x => x.Id).SingleAsync();
            db.Memberships.Add(new Membership { OrganizationId = orgId, UserId = memberId, Role = "Member" });
            await db.SaveChangesAsync();
        }
        member.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var trial = await member.PostAsync("/api/subscriptions/trial", null);
        using var selection = await member.PutAsJsonAsync("/api/subscriptions/selection", new { planKey = "premium", interval = "Monthly" });
        Assert.Equal(HttpStatusCode.Forbidden, trial.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, selection.StatusCode);
    }

    [Fact]
    public async Task MigratedTrialCanRetainClaimsForSuccessiveOwners()
    {
        await using var h = await ApiHarness.StartAsync();
        using var first = await h.CreateUserAsync("first-claim@example.test");
        using var second = await h.CreateUserAsync("second-claim@example.test");
        var id = await h.CreateOrganizationAsync(first, "Migrated ownership");
        using var scope = h.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        var firstId = await db.Users.Where(x => x.Email == "first-claim@example.test").Select(x => x.Id).SingleAsync();
        var secondId = await db.Users.Where(x => x.Email == "second-claim@example.test").Select(x => x.Id).SingleAsync();
        db.TrialClaims.AddRange(new TrialClaim { OrganizationId = id, UserId = firstId, ProviderSubject = "first-claim" },
            new TrialClaim { OrganizationId = id, UserId = secondId, ProviderSubject = "second-claim" });
        await db.SaveChangesAsync();
        Assert.Equal(2, await db.TrialClaims.CountAsync(x => x.OrganizationId == id));
    }

    [Fact]
    public async Task CatalogHasThreeComingSoonPaidPlansAndNoPrices()
    {
        await using var h = await ApiHarness.StartAsync();
        using var client = h.Factory.CreateClient();
        using var response = await client.GetAsync("/api/plans");
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var plans = body.RootElement.EnumerateArray().ToArray();
        Assert.Equal(4, plans.Length);
        Assert.Equal(new[] { "trial", "essentials", "growth", "premium" }, plans.Select(x => x.GetProperty("key").GetString()));
        Assert.Equal(new[] { 1, 1, 3, 5 }, plans.Select(x => x.GetProperty("companyLimit").GetInt32()));
        Assert.All(plans, x => Assert.Equal(JsonValueKind.Null, x.GetProperty("monthlyRecordLimit").ValueKind));
        Assert.All(plans.Skip(1), x => { Assert.Equal("ComingSoon", x.GetProperty("availability").GetString()); Assert.Equal(JsonValueKind.Null, x.GetProperty("price").ValueKind); });
    }

    private sealed class ApiHarness : IAsyncDisposable
    {
        private readonly PostgreSqlContainer postgres;
        public WebApplicationFactory<Program> Factory { get; }

        private ApiHarness(PostgreSqlContainer postgres, WebApplicationFactory<Program> factory)
        { this.postgres = postgres; Factory = factory; }

        public static async Task<ApiHarness> StartAsync()
        {
            var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await postgres.StartAsync();
            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
                .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
                .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
            _ = factory.CreateClient();
            return new ApiHarness(postgres, factory);
        }

        public async Task<HttpClient> CreateUserAsync(string email)
        {
            var client = Factory.CreateClient();
            await IntuitTestSession.AuthorizeAsync(Factory, client, email);
            return client;
        }

        public async Task<Guid> CreateOrganizationAsync(HttpClient client, string name)
        {
            using var response = await client.PostAsJsonAsync("/api/organizations", new { name });
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return body.RootElement.GetProperty("id").GetGuid();
        }

        public async Task LinkAsync(string email, string subject)
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var id = await db.Users.Where(x => x.Email == email).Select(x => x.Id).SingleAsync();
            await db.UserLogins.Where(x => x.UserId == id && x.LoginProvider == "Intuit").ExecuteDeleteAsync();
            db.UserLogins.Add(new IdentityUserLogin<Guid> { UserId = id, LoginProvider = "Intuit", ProviderKey = subject, ProviderDisplayName = "Intuit" });
            await db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            await postgres.DisposeAsync();
        }
    }
    [Fact]
    public async Task MigrationPreservesActiveAndExpiredTrials()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync("20261209102404_TenantMappingNames");
        var activeStart = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var expiredStart = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var active = new Organization { Name = "Active", TrialStartedAt = activeStart, TrialEndsAt = activeStart.AddDays(30) };
        var expired = new Organization { Name = "Expired", TrialStartedAt = expiredStart, TrialEndsAt = expiredStart.AddDays(30) };
        db.Organizations.AddRange(active, expired);
        var legacy = await db.Organizations.SingleAsync(x => x.Id == TenantIds.Legacy);
        legacy.IsClaimed = true;
        await db.SaveChangesAsync();
        var historicalId = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ImportJobs" ("Id", "OrganizationId", "RealmId", "OperatorId", "Region", "FileName",
                "FileSha256", "PayloadJson", "Status", "PreviewVersion", "CreatedAt")
            VALUES ({historicalId}, {active.Id}, 'active-realm', {active.Id.ToString()}, 'US', 'old.csv',
                '', '[]', 'Completed', 1, {activeStart})
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "InvoiceAttempts" ("Id", "JobId", "RealmId", "RefNumber", "State", "QboId")
            VALUES ({Guid.NewGuid()}, {historicalId}, 'active-realm', 'OLD', 'Succeeded', 'qbo-old-invoice')
            """);

        await db.Database.MigrateAsync();
        await db.Database.MigrateAsync();

        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", active.Id).SingleAsync());
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", expired.Id).SingleAsync());
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", TenantIds.Legacy).SingleAsync());
        Assert.Equal(activeStart, await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT \"StartedAt\" AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", active.Id).SingleAsync());
        Assert.Equal(expiredStart.AddDays(30), await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT \"EndsAt\" AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", expired.Id).SingleAsync());
        var historical = await db.ImportJobs.Include(x => x.Attempts).SingleAsync(x => x.Id == historicalId);
        Assert.Equal("old.csv", historical.FileName);
        Assert.Equal("Invoice", historical.Entity);
        var attempt = Assert.Single(historical.Attempts);
        Assert.Equal("qbo-old-invoice", attempt.QboId);
        Assert.Empty(attempt.ReferenceScope);
        Assert.Null(attempt.SecondaryKey);
    }

    [Fact]
    public async Task MigratedExtraConnectionsRemainVisible()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync("20261209102404_TenantMappingNames");
        var org = new Organization { Name = "Two companies", TrialStartedAt = DateTimeOffset.UtcNow.AddDays(-1),
            TrialEndsAt = DateTimeOffset.UtcNow.AddDays(29) };
        db.Organizations.Add(org);
        db.RealmConnections.AddRange(
            new RealmConnection { RealmId = "one", OrganizationId = org.Id, OperatorId = org.Id.ToString() },
            new RealmConnection { RealmId = "two", OrganizationId = org.Id, OperatorId = org.Id.ToString() });
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();

        Assert.Equal(2, await db.RealmConnections.CountAsync(x => x.OrganizationId == org.Id && x.IsConnected));
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", org.Id).SingleAsync());
    }
}
