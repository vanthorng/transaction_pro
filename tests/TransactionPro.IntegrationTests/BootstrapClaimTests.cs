using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class BootstrapClaimTests
{
    [Fact]
    public async Task LocalOperatorCanAssignLegacyRealmOnceToRegisteredOwner()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = "old-realm", OperatorId = "admin" });
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", "test-key");
        using var issued = await client.PostAsJsonAsync("/api/bootstrap/code", new { email = "legacy@example.com" });
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        using var issuedBody = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        var code = issuedBody.RootElement.GetProperty("code").GetString();
        client.DefaultRequestHeaders.Remove("X-Api-Key");
        using var register = await client.PostAsJsonAsync("/api/auth/register", new { email = "legacy@example.com", password = "Strong-Passw0rd!" });
        register.EnsureSuccessStatusCode();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email = "legacy@example.com", password = "Strong-Passw0rd!" });
        using var token = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.RootElement.GetProperty("accessToken").GetString());
        using var claimed = await client.PostAsJsonAsync("/api/bootstrap/claim", new { code });
        Assert.Equal(HttpStatusCode.OK, claimed.StatusCode);
        client.DefaultRequestHeaders.Add("X-Organization-Id", TenantIds.Legacy.ToString());
        using var connections = await client.GetAsync("/api/connections");
        Assert.Contains("old-realm", await connections.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Remove("X-Organization-Id");
        using var replay = await client.PostAsJsonAsync("/api/bootstrap/claim", new { code });
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        client.DefaultRequestHeaders.Add("X-Api-Key", "test-key");
        using var legacyAccess = await client.GetAsync("/api/connections");
        Assert.Equal(HttpStatusCode.Forbidden, legacyAccess.StatusCode);
    }
}
