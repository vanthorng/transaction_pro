using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class BulkReactivationApiTests
{
    [Fact]
    public async Task ConfirmsAndReactivatesOnlyEligibleRecordsAndKeepsSeparateHistory()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var qbo = new FakeQbo();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IBulkReactivationGateway>().AddSingleton<IBulkReactivationGateway>(qbo))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var member = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "reactivation-owner@example.test");
        await IntuitTestSession.AuthorizeAsync(factory, member, "reactivation-member@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Reactivation tests" });
        created.EnsureSuccessStatusCode();
        var orgId = (await ReadJsonAsync(created)).GetProperty("id").GetGuid();
        const string realm = "reactivate-test-realm";
        const string path = "/api/reactivations";
        var previousJob = Guid.NewGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        member.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var memberId = await db.Users.Where(x => x.Email == "reactivation-member@example.test").Select(x => x.Id).SingleAsync();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            db.Memberships.Add(new Membership { OrganizationId = orgId, UserId = memberId });
            db.CompanyGrants.Add(new CompanyGrant { OrganizationId = orgId, RealmId = realm, UserId = memberId });
            db.BulkActionJobs.Add(new BulkActionJob { Id = previousJob, OrganizationId = orgId, RealmId = realm, Entity = BulkEntity.Account,
                Status = "Completed", CandidatesJson = "[]", ConfirmedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        using var forbidden = await member.PostAsJsonAsync($"{path}/preview", new ReactivationPreviewRequest(realm, "Item", ["1"]));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var wrongEntity = await client.PostAsJsonAsync($"{path}/preview", new ReactivationPreviewRequest(realm, "Bill", ["1"]));
        Assert.Equal(HttpStatusCode.BadRequest, wrongEntity.StatusCode);
        var blockers = new Dictionary<string, string>
        {
            ["Customer"] = "inactive_or_missing_parent", ["Vendor"] = "incomplete_record", ["Item"] = "nonzero_inventory",
            ["Account"] = "inactive_or_missing_parent"
        };
        var jobs = new Dictionary<string, Guid>();
        foreach (var (entity, blocker) in blockers)
        {
            var preview = await PreviewAsync(entity, entity == "Account" ? ["1", "2", "3", "4", "5", "6", "7", "8"] : ["1", "2", "3", "4"]);
            Assert.Equal("Preview", Field(preview, "status"));
            Assert.Equal("Eligible", Field(Row(preview, "1"), "status"));
            Assert.Equal("already_active", Field(Row(preview, "2"), "code"));
            Assert.Equal(blocker, Field(Row(preview, "3"), "code"));
            Assert.Equal("not_found", Field(Row(preview, "4"), "code"));
            Assert.DoesNotContain("syncToken", preview.GetRawText(), StringComparison.OrdinalIgnoreCase);
            jobs.Add(entity, preview.GetProperty("jobId").GetGuid());
        }
        var unconfirmed = (await PreviewAsync("Item", ["1"])).GetProperty("jobId").GetGuid();
        var account = jobs["Account"];
        var confirmation = new DeleteConfirmRequest(realm, ["1", "5", "6", "7", "8"], "REACTIVATE");
        using var oldRoute = await client.PostAsJsonAsync($"/api/deactivations/{account}/confirm", confirmation with { Confirmation = "DEACTIVATE" });
        Assert.Equal(HttpStatusCode.NotFound, oldRoute.StatusCode);
        using var oldJob = await client.PostAsJsonAsync($"{path}/{previousJob}/confirm", confirmation);
        Assert.Equal(HttpStatusCode.NotFound, oldJob.StatusCode);
        using var noPhrase = await client.PostAsJsonAsync($"{path}/{account}/confirm", confirmation with { Confirmation = "DEACTIVATE" });
        Assert.Equal(HttpStatusCode.BadRequest, noPhrase.StatusCode);
        using var invalidSelection = await client.PostAsJsonAsync($"{path}/{account}/confirm", confirmation with { Ids = ["1", "2"] });
        Assert.Equal(HttpStatusCode.BadRequest, invalidSelection.StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<BulkActionStore>();
            Assert.Null(await store.ClaimAsync(default));
        }
        Assert.Empty(qbo.Attempts);

        qbo.Changed = true;
        foreach (var (entity, id) in jobs)
        {
            using var response = await client.PostAsJsonAsync($"{path}/{id}/confirm",
                entity == "Account" ? confirmation : confirmation with { Ids = ["1"] });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        using var identical = await client.PostAsJsonAsync($"{path}/{account}/confirm", confirmation with { Ids = ["8", "7", "6", "5", "1"] });
        Assert.Equal(HttpStatusCode.Accepted, identical.StatusCode);
        using var different = await client.PostAsJsonAsync($"{path}/{account}/confirm", confirmation with { Ids = ["1"] });
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);

        foreach (var (_, id) in jobs)
        {
            var result = await WaitAsync(id);
            Assert.Equal("Reactivated", Field(Row(result, "1"), "status"));
            Assert.True(Row(result, "1").GetProperty("active").GetBoolean());
        }
        var accountResult = await ReadAsync(account);
        Assert.Equal("changed_since_preview", Field(Row(accountResult, "5"), "code"));
        Assert.Equal("already_active", Field(Row(accountResult, "6"), "code"));
        Assert.Equal("inactive_or_missing_parent", Field(Row(accountResult, "7"), "code"));
        Assert.Equal("NeedsReview", Field(Row(accountResult, "8"), "status"));
        Assert.Equal("reactivation_outcome_unknown", Field(Row(accountResult, "8"), "code"));
        Assert.Equal(5, qbo.Attempts.Count);
        foreach (var entity in blockers.Keys) Assert.Contains((realm, Enum.Parse<BulkEntity>(entity), "1", "0"), qbo.Attempts);
        Assert.Contains((realm, BulkEntity.Account, "8", "0"), qbo.Attempts);

        using var history = JsonDocument.Parse(await client.GetStringAsync($"{path}/runs?realmId={realm}"));
        var runs = history.RootElement.GetProperty("runs").EnumerateArray().ToDictionary(x => x.GetProperty("jobId").GetGuid());
        Assert.Equal(4, runs.Count);
        Assert.DoesNotContain(unconfirmed, runs.Keys);
        Assert.DoesNotContain(previousJob, runs.Keys);
        Assert.Equal($"{path}/{account}", Field(runs[account], "detailsUrl"));
        using var page = JsonDocument.Parse(await client.GetStringAsync($"{path}/runs?realmId={realm}&limit=2"));
        Assert.Equal(2, page.RootElement.GetProperty("nextOffset").GetInt32());
        using var deniedHistory = await member.GetAsync($"{path}/runs?realmId={realm}");
        Assert.Equal(HttpStatusCode.Forbidden, deniedHistory.StatusCode);

        using var auditScope = factory.Services.CreateScope();
        var audit = auditScope.ServiceProvider.GetRequiredService<ImportDbContext>();
        Assert.Equal(4, await audit.AuditEvents.CountAsync(x => x.OrganizationId == orgId && x.Action == "BulkReactivationConfirmed"));

        async Task<JsonElement> PreviewAsync(string entity, string[] ids)
        {
            using var response = await client.PostAsJsonAsync($"{path}/preview", new ReactivationPreviewRequest(realm, entity, ids));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return await ReadJsonAsync(response);
        }

        async Task<JsonElement> ReadAsync(Guid id)
        {
            using var response = await client.GetAsync($"{path}/{id}");
            response.EnsureSuccessStatusCode();
            return await ReadJsonAsync(response);
        }

        async Task<JsonElement> WaitAsync(Guid id)
        {
            var result = await ReadAsync(id);
            for (var i = 0; i < 100; i++)
            {
                if (Field(result, "status") == "Completed") return result;
                await Task.Delay(250);
                result = await ReadAsync(id);
            }
            throw new InvalidOperationException($"Expected Completed. Last response: {result.GetRawText()}");
        }
    }

    private static string? Field(JsonElement record, string key) => record.GetProperty(key).GetString();
    private static JsonElement Row(JsonElement result, string id) => result.GetProperty("rows").EnumerateArray().Single(x => Field(x, "id") == id);

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    private sealed class FakeQbo : IBulkReactivationGateway
    {
        public volatile bool Changed;
        public ConcurrentBag<(string Realm, BulkEntity Entity, string Id, string Token)> Attempts { get; } = [];

        public Task<IReadOnlyList<ReactivationRecord>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ReactivationRecord>>(ids.Where(id => id != "4").Select(id =>
            {
                var record = new ReactivationRecord(id, Changed && id == "5" ? "1" : "0", "Example " + id,
                    id == "2" || (Changed && id == "6"));
                if (Changed && id == "7") return record with { ProtectionCode = "inactive_or_missing_parent" };
                if (id != "3") return record;
                return entity switch
                {
                    BulkEntity.Vendor => record with { Active = null },
                    BulkEntity.Item => record with { Type = "Inventory", QuantityOnHand = 5m },
                    _ => record with { ProtectionCode = "inactive_or_missing_parent" }
                };
            }).ToArray());

        public Task ReactivateAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct)
        {
            Attempts.Add((realmId, entity, id, syncToken));
            return id == "8" ? Task.FromException(new HttpRequestException("Simulated timeout")) : Task.CompletedTask;
        }
    }
}
