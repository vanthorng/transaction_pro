using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class BulkDeactivationApiTests
{
    [Fact]
    public async Task MigrationPreservesExistingDeleteHistoryAndResults()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261211081001_BulkDeleteJobs");
        var id = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        const string original = """[{"Row":{"Id":"41","DocumentNumber":"INV-41","Total":10,"Balance":10,"Status":"Deleted"},"SyncToken":null}]""";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "BulkDeleteJobs"
                ("Id", "OrganizationId", "UserId", "RealmId", "Entity", "Status", "CreatedAt", "ExpiresAt", "ConfirmedAt", "CandidatesJson")
            VALUES ({id}, {TenantIds.Legacy}, {actor}, 'phase-six-realm', 0, 'Completed', {now}, {now.AddMinutes(15)}, {now}, {original})
            """);
        await migrator.MigrateAsync();

        var saved = await db.BulkActionJobs.SingleAsync(x => x.Id == id);
        Assert.Equal(BulkEntity.Invoice, saved.Entity);
        Assert.Equal(actor, saved.UserId);
        Assert.Equal(original, saved.CandidatesJson);
        var row = Assert.Single(saved.ReadCandidates()).Row;
        Assert.Equal("INV-41", row.DocumentNumber);
        Assert.Equal("Deleted", row.Status);
    }

    [Fact]
    public async Task OnlyConfirmedEligibleRecordsAreDeactivatedForAllFourEntities()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var gateway = new FakeDeactivationGateway();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IBulkDeactivationGateway>().AddSingleton<IBulkDeactivationGateway>(gateway))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var member = factory.CreateClient();
        const string realm = "deactivation-test-realm";
        await IntuitTestSession.AuthorizeAsync(factory, client, "deactivation-owner@example.test");
        await IntuitTestSession.AuthorizeAsync(factory, member, "deactivation-member@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Deactivation tests" });
        created.EnsureSuccessStatusCode();
        using var org = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = org.RootElement.GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        member.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var memberId = await db.Users.Where(x => x.Email == "deactivation-member@example.test").Select(x => x.Id).SingleAsync();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            db.Memberships.Add(new Membership { OrganizationId = orgId, UserId = memberId });
            db.CompanyGrants.Add(new CompanyGrant { OrganizationId = orgId, UserId = memberId, RealmId = realm });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var expected = new Dictionary<BulkEntity, string>
        {
            [BulkEntity.Customer] = "nonzero_balance", [BulkEntity.Vendor] = "balance_unavailable",
            [BulkEntity.Item] = "nonzero_inventory", [BulkEntity.Account] = "has_child_records"
        };
        using var memberPreview = await member.PostAsJsonAsync("/api/deactivations/preview", new DeactivationPreviewRequest(realm, "Vendor", ["1"]));
        Assert.Equal(HttpStatusCode.Forbidden, memberPreview.StatusCode);
        using var wrongEntity = await client.PostAsJsonAsync("/api/deactivations/preview", new DeactivationPreviewRequest(realm, "Invoice", ["1"]));
        Assert.Equal(HttpStatusCode.BadRequest, wrongEntity.StatusCode);

        var jobs = new Dictionary<Guid, BulkEntity>();
        foreach (var (entity, blocker) in expected)
        {
            using var preview = await client.PostAsJsonAsync("/api/deactivations/preview",
                new DeactivationPreviewRequest(realm, entity.ToString(), ["1", "2", "3", "4", "5", "6"]));
            Assert.Equal(HttpStatusCode.Created, preview.StatusCode);
            var body = await preview.Content.ReadAsStringAsync();
            Assert.DoesNotContain("syncToken", body, StringComparison.OrdinalIgnoreCase);
            using var json = JsonDocument.Parse(body);
            var rows = Rows(json);
            Assert.Equal("Eligible", Field(rows["1"], "status"));
            Assert.Equal("Example 1", Field(rows["1"], "name"));
            Assert.Equal("already_inactive", Field(rows["3"], "code"));
            Assert.Equal(blocker, Field(rows["4"], "code"));
            Assert.Equal("not_found", Field(rows["5"], "code"));
            jobs.Add(json.RootElement.GetProperty("jobId").GetGuid(), entity);
        }
        Assert.Empty(gateway.Attempts);

        var accountId = jobs.Single(x => x.Value == BulkEntity.Account).Key;
        var confirm = new DeleteConfirmRequest(realm, ["1", "2", "6"], "DEACTIVATE");
        using var wrongPath = await client.PostAsJsonAsync($"/api/deletes/{accountId}/confirm", confirm with { Confirmation = "DELETE" });
        Assert.Equal(HttpStatusCode.NotFound, wrongPath.StatusCode);
        using var wrongStatusPath = await client.GetAsync($"/api/deletes/{accountId}");
        Assert.Equal(HttpStatusCode.NotFound, wrongStatusPath.StatusCode);
        using var noPhrase = await client.PostAsJsonAsync($"/api/deactivations/{accountId}/confirm", confirm with { Confirmation = "DELETE" });
        Assert.Equal(HttpStatusCode.BadRequest, noPhrase.StatusCode);
        using var blocked = await client.PostAsJsonAsync($"/api/deactivations/{accountId}/confirm", confirm with { Ids = ["4"] });
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        using var wrongRealm = await client.PostAsJsonAsync($"/api/deactivations/{accountId}/confirm", confirm with { RealmId = "other" });
        Assert.Equal(HttpStatusCode.NotFound, wrongRealm.StatusCode);
        Assert.Empty(gateway.Attempts);

        gateway.Changed = true;
        foreach (var (id, entity) in jobs)
        {
            using var response = await client.PostAsJsonAsync($"/api/deactivations/{id}/confirm",
                entity == BulkEntity.Account ? confirm : confirm with { Ids = ["1", "2"] });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        using var repeated = await client.PostAsJsonAsync($"/api/deactivations/{accountId}/confirm", confirm with { Ids = ["6", "1", "2"] });
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);

        foreach (var (id, entity) in jobs)
        {
            Dictionary<string, JsonElement>? results = null;
            for (var i = 0; i < 100; i++)
            {
                using var job = JsonDocument.Parse(await client.GetStringAsync($"/api/deactivations/{id}"));
                if (Field(job.RootElement, "status") == "Completed")
                {
                    results = Rows(job);
                    break;
                }
                await Task.Delay(250);
            }
            Assert.NotNull(results);
            Assert.Equal("Deactivated", Field(results["1"], "status"));
            Assert.False(results["1"].GetProperty("active").GetBoolean());
            Assert.Equal("changed_since_preview", Field(results["2"], "code"));
            if (entity == BulkEntity.Account)
                Assert.Equal("deactivation_outcome_unknown", Field(results["6"], "code"));
        }
        Assert.Equal(5, gateway.Attempts.Count);
        foreach (var entity in expected.Keys)
            Assert.Contains((realm, entity, "1", "0"), gateway.Attempts);
        Assert.Contains((realm, BulkEntity.Account, "6", "0"), gateway.Attempts);
        using var auditScope = factory.Services.CreateScope();
        var auditDb = auditScope.ServiceProvider.GetRequiredService<ImportDbContext>();
        Assert.Equal(4, await auditDb.AuditEvents.CountAsync(x => x.OrganizationId == orgId && x.Action == "BulkDeactivationConfirmed"));
    }

    private static string? Field(JsonElement element, string key) => element.GetProperty(key).GetString();
    private static Dictionary<string, JsonElement> Rows(JsonDocument json) => json.RootElement.GetProperty("rows").EnumerateArray()
        .ToDictionary(x => Field(x, "id")!, x => x.Clone());

    private sealed class FakeDeactivationGateway : IBulkDeactivationGateway
    {
        public volatile bool Changed;
        public ConcurrentBag<(string Realm, BulkEntity Entity, string Id, string Token)> Attempts { get; } = [];

        public Task<IReadOnlyList<DeactivationRecord>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeactivationRecord>>(ids.Where(id => id != "5").Select(id =>
            {
                var record = new DeactivationRecord(id, Changed && id == "2" ? "1" : "0", "Example " + id, id != "3", Balance: 0m);
                if (id != "4") return record;
                return entity switch
                {
                    BulkEntity.Customer => record with { Balance = 12m },
                    BulkEntity.Vendor => record with { Balance = null, BalanceRequired = true },
                    BulkEntity.Item => record with { Type = "Inventory", QuantityOnHand = -1m },
                    BulkEntity.Account => record with { ProtectionCode = "has_child_records" },
                    _ => throw new ArgumentOutOfRangeException(nameof(entity))
                };
            }).ToArray());

        public Task DeactivateAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct)
        {
            Attempts.Add((realmId, entity, id, syncToken));
            return id == "6" ? Task.FromException(new HttpRequestException("Test write timeout")) : Task.CompletedTask;
        }
    }
}
