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

public sealed class ScheduledDeactivationApiTests
{
    [Fact]
    public async Task ConfirmsAllFourEntitiesAndRechecksRecordsBeforeExecution()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var qbo = new FakeQbo();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IBulkDeactivationGateway>().AddSingleton<IBulkDeactivationGateway>(qbo))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "scheduled-deactivate-owner@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Scheduled deactivations" });
        created.EnsureSuccessStatusCode();
        var orgId = (await ReadJsonAsync(created)).GetProperty("id").GetGuid();
        const string realm = "scheduled-deactivate-realm";
        const string path = "/api/deactivation-schedules";
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        var scheduledAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds());
        var deletionId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            db.BulkActionJobs.Add(new BulkActionJob { Id = deletionId, OrganizationId = orgId, RealmId = realm, Entity = BulkEntity.Invoice,
                Status = "Completed", CandidatesJson = "[]", ConfirmedAt = DateTimeOffset.UtcNow, ScheduledAt = scheduledAt });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var blockers = new Dictionary<string, string>
        {
            ["Customer"] = "nonzero_balance", ["Vendor"] = "already_inactive", ["Item"] = "nonzero_inventory", ["Account"] = "protected_account"
        };
        var jobs = new Dictionary<string, Guid>();
        foreach (var (entity, blocker) in blockers)
        {
            var preview = await PreviewAsync(entity, entity == "Account" ? ["1", "2", "3", "4", "8"] : ["1", "4"]);
            Assert.Equal(scheduledAt, preview.GetProperty("scheduledAt").GetDateTimeOffset());
            Assert.True(preview.GetProperty("expiresAt").GetDateTimeOffset() < scheduledAt);
            Assert.Equal(blocker, Field(Row(preview, "4"), "code"));
            Assert.DoesNotContain("syncToken", preview.GetRawText(), StringComparison.OrdinalIgnoreCase);
            jobs.Add(entity, preview.GetProperty("jobId").GetGuid());
        }
        var account = jobs["Account"];
        var confirmation = new DeleteConfirmRequest(realm, ["1", "2", "3", "8"], "DEACTIVATE");
        using var wrongPhrase = await client.PostAsJsonAsync($"{path}/{account}/confirm", confirmation with { Confirmation = "DELETE" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongPhrase.StatusCode);
        using var wrongApi = await client.PostAsJsonAsync($"/api/deactivations/{account}/confirm", confirmation);
        Assert.Equal(HttpStatusCode.NotFound, wrongApi.StatusCode);
        using var wrongAction = await client.PostAsJsonAsync($"/api/delete-schedules/{account}/confirm", confirmation with { Confirmation = "DELETE" });
        Assert.Equal(HttpStatusCode.NotFound, wrongAction.StatusCode);
        using var protectedAccount = await client.PostAsJsonAsync($"{path}/{account}/confirm", confirmation with { Ids = ["1", "4"] });
        Assert.Equal(HttpStatusCode.BadRequest, protectedAccount.StatusCode);
        using var past = await client.PostAsJsonAsync($"{path}/preview", new ScheduledDeactivationPreviewRequest(realm, "Item", ["1"],
            DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);

        foreach (var (entity, id) in jobs)
            await ConfirmAsync(id, entity == "Account" ? confirmation.Ids! : ["1"]);
        await ConfirmAsync(account, ["8", "3", "2", "1"]);
        var pending = await ReadAsync(account);
        Assert.Equal("Scheduled", Field(pending, "status"));
        Assert.Equal(scheduledAt.AddMinutes(15), pending.GetProperty("expiresAt").GetDateTimeOffset());
        using (var scope = factory.Services.CreateScope())
            Assert.Null(await scope.ServiceProvider.GetRequiredService<BulkActionStore>().ClaimAsync(default));
        Assert.Empty(qbo.Attempts);

        var cancelled = (await PreviewAsync("Vendor", ["5"])).GetProperty("jobId").GetGuid();
        await ConfirmAsync(cancelled, ["5"]);
        using var cancel = await client.DeleteAsync($"{path}/{cancelled}");
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        Assert.Equal("cancelled", Field(Row(await ReadAsync(cancelled), "5"), "code"));
        var expired = (await PreviewAsync("Item", ["6"])).GetProperty("jobId").GetGuid();
        await ConfirmAsync(expired, ["6"]);
        var unconfirmed = (await PreviewAsync("Customer", ["7"])).GetProperty("jobId").GetGuid();

        qbo.Changed = true;
        var now = DateTimeOffset.UtcNow;
        await SetTimesAsync([.. jobs.Values, cancelled], now.AddSeconds(-1), now.AddMinutes(14));
        await SetTimesAsync([expired, unconfirmed], now.AddMinutes(-20), now.AddMinutes(-5));
        foreach (var (_, id) in jobs)
        {
            var result = await WaitAsync(id, "Completed");
            Assert.Equal("Deactivated", Field(Row(result, "1"), "status"));
            Assert.False(Row(result, "1").GetProperty("active").GetBoolean());
        }
        var accountResult = await ReadAsync(account);
        Assert.Equal("changed_since_preview", Field(Row(accountResult, "2"), "code"));
        Assert.Equal("has_child_records", Field(Row(accountResult, "3"), "code"));
        Assert.Equal("NeedsReview", Field(Row(accountResult, "8"), "status"));
        Assert.Equal("execution_expired", Field(Row(await WaitAsync(expired, "Expired"), "6"), "code"));
        Assert.Equal("Expired", Field(await ReadAsync(unconfirmed), "status"));
        Assert.Equal(5, qbo.Attempts.Count);
        foreach (var entity in blockers.Keys) Assert.Contains((realm, Enum.Parse<BulkEntity>(entity), "1", "0"), qbo.Attempts);
        Assert.Contains((realm, BulkEntity.Account, "8", "0"), qbo.Attempts);

        using var history = JsonDocument.Parse(await client.GetStringAsync($"{path}/runs?realmId={realm}"));
        var runs = history.RootElement.GetProperty("runs").EnumerateArray().ToDictionary(x => x.GetProperty("jobId").GetGuid());
        Assert.Equal(6, runs.Count);
        Assert.Equal("Cancelled", Field(runs[cancelled], "status"));
        Assert.Equal($"{path}/{account}", Field(runs[account], "detailsUrl"));
        using var deletionHistory = JsonDocument.Parse(await client.GetStringAsync($"/api/delete-schedules/runs?realmId={realm}"));
        Assert.Equal(deletionId, Assert.Single(deletionHistory.RootElement.GetProperty("runs").EnumerateArray()).GetProperty("jobId").GetGuid());

        using var auditScope = factory.Services.CreateScope();
        var audit = auditScope.ServiceProvider.GetRequiredService<ImportDbContext>();
        Assert.Equal(6, await audit.AuditEvents.CountAsync(x => x.OrganizationId == orgId && x.Action == "ScheduledBulkDeactivationConfirmed"));
        Assert.Equal(1, await audit.AuditEvents.CountAsync(x => x.JobId == cancelled && x.Action == "ScheduledBulkDeactivationCancelled"));

        async Task<JsonElement> PreviewAsync(string entity, string[] ids)
        {
            using var response = await client.PostAsJsonAsync($"{path}/preview", new ScheduledDeactivationPreviewRequest(realm, entity, ids, scheduledAt));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return await ReadJsonAsync(response);
        }

        async Task ConfirmAsync(Guid id, string[] ids)
        {
            using var response = await client.PostAsJsonAsync($"{path}/{id}/confirm", confirmation with { Ids = ids });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        async Task<JsonElement> ReadAsync(Guid id)
        {
            using var response = await client.GetAsync($"{path}/{id}");
            response.EnsureSuccessStatusCode();
            return await ReadJsonAsync(response);
        }

        async Task<JsonElement> WaitAsync(Guid id, string status)
        {
            var result = await ReadAsync(id);
            for (var i = 0; i < 100; i++)
            {
                if (Field(result, "status") == status) return result;
                await Task.Delay(250);
                result = await ReadAsync(id);
            }
            throw new InvalidOperationException($"Expected {status}. Last response: {result.GetRawText()}");
        }

        async Task SetTimesAsync(Guid[] ids, DateTimeOffset due, DateTimeOffset expires)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.BulkActionJobs.Where(x => ids.Contains(x.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.ScheduledAt, due)
                .SetProperty(x => x.ExpiresAt, expires));
        }
    }

    private static string? Field(JsonElement record, string key) => record.GetProperty(key).GetString();
    private static JsonElement Row(JsonElement result, string id) => result.GetProperty("rows").EnumerateArray().Single(x => Field(x, "id") == id);

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    private sealed class FakeQbo : IBulkDeactivationGateway
    {
        public volatile bool Changed;
        public ConcurrentBag<(string Realm, BulkEntity Entity, string Id, string Token)> Attempts { get; } = [];

        public Task<IReadOnlyList<DeactivationRecord>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeactivationRecord>>(ids.Select(id =>
            {
                var record = new DeactivationRecord(id, Changed && id == "2" ? "1" : "0", "Example " + id, true);
                if (Changed && id == "3") return record with { ProtectionCode = "has_child_records" };
                if (id != "4") return record;
                return entity switch
                {
                    BulkEntity.Customer => record with { Balance = 10m },
                    BulkEntity.Vendor => record with { Active = false },
                    BulkEntity.Item => record with { Type = "Inventory", QuantityOnHand = 5m },
                    BulkEntity.Account => record with { ProtectionCode = "protected_account" },
                    _ => throw new ArgumentOutOfRangeException(nameof(entity))
                };
            }).ToArray());

        public Task DeactivateAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct)
        {
            Attempts.Add((realmId, entity, id, syncToken));
            return id == "8" ? Task.FromException(new HttpRequestException("Simulated timeout")) : Task.CompletedTask;
        }
    }
}
