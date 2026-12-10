using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class OrganizationApiTests
{
    [Fact]
    public async Task RegisteredUserCanCreateOrganizationBeforeStartingTrial()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var denied = await client.GetAsync("/api/organizations");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var register = await client.PostAsJsonAsync("/api/auth/register", new { email = "owner@example.com", password = "Strong-Passw0rd!" });
        Assert.True(register.IsSuccessStatusCode);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "owner@example.com", password = "Strong-Passw0rd!" });
        login.EnsureSuccessStatusCode();
        using var tokenBody = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenBody.RootElement.GetProperty("accessToken").GetString());

        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Acme" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Assert.Equal("Acme", body.RootElement.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("monthlyRecordLimit").ValueKind);
        Assert.Equal(DateTimeOffset.UnixEpoch, body.RootElement.GetProperty("trialStartedAt").GetDateTimeOffset());
        Assert.Equal(DateTimeOffset.UnixEpoch, body.RootElement.GetProperty("trialEndsAt").GetDateTimeOffset());
        client.DefaultRequestHeaders.Add("X-Organization-Id", body.RootElement.GetProperty("id").GetGuid().ToString());
        using var trialResponse = await client.GetAsync("/api/trial");
        trialResponse.EnsureSuccessStatusCode();
        using var trialBody = JsonDocument.Parse(await trialResponse.Content.ReadAsStringAsync());
        Assert.Equal("Trial", trialBody.RootElement.GetProperty("plan").GetString());
        Assert.Equal("NotStarted", trialBody.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, trialBody.RootElement.GetProperty("monthlyRecordLimit").ValueKind);
    }

    [Fact]
    public async Task BearerUserOnlyListsCompaniesInSelectedOrganization()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var register = await client.PostAsJsonAsync("/api/auth/register", new { email = "owner2@example.com", password = "Strong-Passw0rd!" });
        register.EnsureSuccessStatusCode();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "owner2@example.com", password = "Strong-Passw0rd!" });
        login.EnsureSuccessStatusCode();
        using var tokenBody = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenBody.RootElement.GetProperty("accessToken").GetString());
        using var first = await client.PostAsJsonAsync("/api/organizations", new { name = "First" });
        using var second = await client.PostAsJsonAsync("/api/organizations", new { name = "Second" });
        first.EnsureSuccessStatusCode(); second.EnsureSuccessStatusCode();
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        using var secondBody = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var firstId = firstBody.RootElement.GetProperty("id").GetGuid();
        var secondId = secondBody.RootElement.GetProperty("id").GetGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = "first-realm", OrganizationId = firstId, OperatorId = firstId.ToString() });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", firstId.ToString());
        using var visible = await client.GetAsync("/api/connections");
        visible.EnsureSuccessStatusCode();
        Assert.Contains("first-realm", await visible.Content.ReadAsStringAsync());
        using var saved = await client.PostAsJsonAsync("/api/mappings", new
        {
            realmId = "first-realm", name = "first-map", region = "US",
            fields = new Dictionary<string, string> { ["RefNumber"] = "Number" }
        });
        saved.EnsureSuccessStatusCode();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            Assert.Equal(firstId, await db.MappingPresets.Where(x => x.Name == "first-map").Select(x => x.OrganizationId).SingleAsync());
        }
        client.DefaultRequestHeaders.Remove("X-Organization-Id");
        client.DefaultRequestHeaders.Add("X-Organization-Id", secondId.ToString());
        using var hidden = await client.GetAsync("/api/connections");
        hidden.EnsureSuccessStatusCode();
        Assert.DoesNotContain("first-realm", await hidden.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Remove("X-Organization-Id");
        client.DefaultRequestHeaders.Add("X-Organization-Id", firstId.ToString());
        using var disconnected = await client.DeleteAsync("/api/companies/first-realm");
        Assert.Equal(HttpStatusCode.NoContent, disconnected.StatusCode);
        using var deniedAfterDisconnect = await client.GetAsync("/api/mappings?realmId=first-realm");
        Assert.Equal(HttpStatusCode.NotFound, deniedAfterDisconnect.StatusCode);
    }

    [Fact]
    public async Task ExpiredTrialBlocksNewImportButKeepsCompanyHistoryReadable()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var register = await client.PostAsJsonAsync("/api/auth/register", new { email = "expired@example.com", password = "Strong-Passw0rd!" });
        register.EnsureSuccessStatusCode();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "expired@example.com", password = "Strong-Passw0rd!" });
        login.EnsureSuccessStatusCode();
        using var tokenBody = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenBody.RootElement.GetProperty("accessToken").GetString());
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Expired" });
        created.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = body.RootElement.GetProperty("id").GetGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var org = await db.Organizations.FindAsync(id);
            org!.TrialEndsAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", id.ToString());
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent("any"), "realmId");
        using var blocked = await client.PostAsync("/api/imports/preview", content);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Contains("trial_expired", await blocked.Content.ReadAsStringAsync());
        using var readable = await client.GetAsync("/api/connections");
        Assert.Equal(HttpStatusCode.OK, readable.StatusCode);
    }

    [Fact]
    public async Task MemberNeedsExplicitCompanyGrant()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        foreach (var email in new[] { "owner3@example.com", "member3@example.com" })
        {
            using var registered = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "Strong-Passw0rd!" });
            registered.EnsureSuccessStatusCode();
        }
        using var ownerLogin = await client.PostAsJsonAsync("/api/auth/login", new { email = "owner3@example.com", password = "Strong-Passw0rd!" });
        using var ownerToken = JsonDocument.Parse(await ownerLogin.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken.RootElement.GetProperty("accessToken").GetString());
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Shared" });
        using var createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = createdBody.RootElement.GetProperty("id").GetGuid();
        Guid memberId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            memberId = await db.Users.Where(x => x.Email == "member3@example.com").Select(x => x.Id).SingleAsync();
            db.RealmConnections.Add(new RealmConnection { RealmId = "restricted", OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        using var invited = await client.PostAsJsonAsync($"/api/organizations/{orgId}/invitations", new { email = "member3@example.com", role = "Member" });
        Assert.Equal(HttpStatusCode.Created, invited.StatusCode);
        using var inviteBody = JsonDocument.Parse(await invited.Content.ReadAsStringAsync());
        var code = inviteBody.RootElement.GetProperty("code").GetString();
        using var memberLogin = await client.PostAsJsonAsync("/api/auth/login", new { email = "member3@example.com", password = "Strong-Passw0rd!" });
        using var memberToken = JsonDocument.Parse(await memberLogin.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberToken.RootElement.GetProperty("accessToken").GetString());
        using var accepted = await client.PostAsJsonAsync("/api/invitations/accept", new { code });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var replay = await client.PostAsJsonAsync("/api/invitations/accept", new { code });
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var denied = await client.GetAsync("/api/mappings?realmId=restricted");
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var startDenied = await client.GetAsync("/api/connections/start");
        Assert.Equal(HttpStatusCode.Forbidden, startDenied.StatusCode);
        using var forbiddenGrant = await client.PostAsJsonAsync("/api/companies/restricted/grants", new { userId = memberId });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenGrant.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken.RootElement.GetProperty("accessToken").GetString());
        using var granted = await client.PostAsJsonAsync("/api/companies/restricted/grants", new { userId = memberId });
        Assert.Equal(HttpStatusCode.Created, granted.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", memberToken.RootElement.GetProperty("accessToken").GetString());
        using var allowed = await client.GetAsync("/api/mappings?realmId=restricted");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken.RootElement.GetProperty("accessToken").GetString());
        using var transferred = await client.PostAsJsonAsync($"/api/organizations/{orgId}/transfer-owner", new { userId = memberId });
        Assert.Equal(HttpStatusCode.OK, transferred.StatusCode);
        using var members = await client.GetAsync($"/api/organizations/{orgId}/members");
        using var membersBody = JsonDocument.Parse(await members.Content.ReadAsStringAsync());
        Assert.Contains(membersBody.RootElement.EnumerateArray(), x => x.GetProperty("id").GetGuid() == memberId && x.GetProperty("role").GetString() == "Owner");
    }
}
