using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.PostgreSql;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class IntuitSignInTests
{
    [Fact]
    public async Task SignedIntuitLoginIssuesBearerOnceAndRejectsInvalidTokens()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        using var provider = new IntuitProvider();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(s => s.AddHttpClient("IntuitSignIn").ConfigurePrimaryHttpMessageHandler(() => provider))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32]))
            .UseSetting("IntuitSignIn:ClientId", "intuit-client")
            .UseSetting("IntuitSignIn:ClientSecret", "intuit-secret")
            .UseSetting("IntuitSignIn:RedirectUri", "https://api.example.test/api/auth/intuit/callback")
            .UseSetting("IntuitSignIn:ClientSubscriptionUrl", "https://app.example.test/subscriptions")
            .UseSetting("IntuitSignIn:DiscoveryUrl", "https://provider.example.test/discovery"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { AllowAutoRedirect = false, BaseAddress = new Uri("https://api.example.test") });

        async Task<HttpResponseMessage> CallbackAsync(string? fault)
        {
            using var start = await client.GetAsync("/api/auth/intuit/start");
            Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
            var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query);
            provider.Nonce = query["nonce"].ToString();
            provider.Fault = fault;
            return await client.GetAsync($"/api/auth/intuit/callback?state={query["state"]}&code=provider-code");
        }

        foreach (var fault in new[] { "nonce", "issuer", "audience", "expiry", "signature" })
        {
            using var invalid = await CallbackAsync(fault);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var callback = await CallbackAsync(null);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("app.example.test", callback.Headers.Location!.Host);
        Assert.Empty(callback.Headers.Location.Query);
        var code = QueryHelpers.ParseQuery(callback.Headers.Location.Fragment.TrimStart('#'))["code"].ToString();
        Assert.Equal(64, code.Length);
        using var token = await client.PostAsJsonAsync("/api/auth/intuit/exchange", new { code });
        token.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await token.Content.ReadAsStringAsync());
        Assert.Equal("ChooseOrganization", document.RootElement.GetProperty("nextAction").GetString());
        var access = document.RootElement.GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        using var organizations = await client.GetAsync("/api/organizations");
        organizations.EnsureSuccessStatusCode();
        using var replay = await client.PostAsJsonAsync("/api/auth/intuit/exchange", new { code });
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);

        client.DefaultRequestHeaders.Authorization = null;
        using var anonymousLink = await client.PostAsync("/api/auth/intuit/link", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousLink.StatusCode);
        provider.Subject = "migrated-owner-subject";
        provider.Email = "existing-owner@example.test";
        const string password = "Strong-Passw0rd!";
        using var registration = await client.PostAsJsonAsync("/api/auth/register", new { email = provider.Email, password });
        registration.EnsureSuccessStatusCode();
        using var conflict = await CallbackAsync(null);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email = provider.Email, password });
        login.EnsureSuccessStatusCode();
        using var localToken = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            localToken.RootElement.GetProperty("accessToken").GetString());
        using var organization = await client.PostAsJsonAsync("/api/organizations", new { name = "Migrated firm" });
        organization.EnsureSuccessStatusCode();
        using var orgBody = JsonDocument.Parse(await organization.Content.ReadAsStringAsync());
        var orgId = orgBody.RootElement.GetProperty("id").GetGuid();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        db.OrganizationSubscriptions.Add(new OrganizationSubscription { OrganizationId = orgId, PlanKey = "trial",
            StartedAt = DateTimeOffset.UtcNow.AddDays(-40), EndsAt = DateTimeOffset.UtcNow.AddDays(-10) });
        await db.SaveChangesAsync();
        using var link = await client.PostAsync("/api/auth/intuit/link", null);
        link.EnsureSuccessStatusCode();
        using var linkBody = JsonDocument.Parse(await link.Content.ReadAsStringAsync());
        var authorization = new Uri(linkBody.RootElement.GetProperty("authorizationUrl").GetString()!);
        var linkParameters = QueryHelpers.ParseQuery(authorization.Query);
        provider.Nonce = linkParameters["nonce"].ToString();
        using var linked = await client.GetAsync($"/api/auth/intuit/callback?state={linkParameters["state"]}&code=provider-code");
        Assert.Equal(HttpStatusCode.Redirect, linked.StatusCode);
        Assert.Empty(linked.Headers.Location!.Fragment);
        Assert.Equal(orgId, await db.TrialClaims.Where(x => x.ProviderSubject == provider.Subject)
            .Select(x => x.OrganizationId).SingleAsync());
    }

    private sealed class IntuitProvider : HttpMessageHandler
    {
        private readonly RSA rsa = RSA.Create(2048);
        private readonly RSA wrongSigningKey = RSA.Create(2048);
        public string Nonce { get; set; } = "";
        public string? Fault { get; set; }
        public string Subject { get; set; } = "intuit-test-user";
        public string Email { get; set; } = "intuit-user@example.test";
        private const string Origin = "https://provider.example.test";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var key = rsa.ExportParameters(false);
            object payload = request.RequestUri!.AbsolutePath switch
            {
                "/discovery" => new { issuer = Origin, token_endpoint = Origin + "/token", jwks_uri = Origin + "/keys",
                    userinfo_endpoint = Origin + "/userinfo" },
                "/keys" => new { keys = new[] { new { kty = "RSA", kid = "test", e = Base64UrlEncoder.Encode(key.Exponent), n = Base64UrlEncoder.Encode(key.Modulus) } } },
                "/userinfo" => new { sub = Subject, email = Email, emailVerified = true },
                "/token" => new { access_token = "test-provider-access", id_token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    SigningCredentials = new SigningCredentials(new RsaSecurityKey(Fault == "signature" ? wrongSigningKey : rsa)
                        { KeyId = "test" }, SecurityAlgorithms.RsaSha256),
                    Issuer = Fault == "issuer" ? "https://wrong.example.test" : Origin,
                    Audience = Fault == "audience" ? "wrong-client" : "intuit-client",
                    IssuedAt = DateTime.UtcNow.AddHours(-1), NotBefore = DateTime.UtcNow.AddHours(-1),
                    Expires = DateTime.UtcNow.AddMinutes(Fault == "expiry" ? -5 : 5),
                    Claims = new Dictionary<string, object> { ["sub"] = Subject, ["nonce"] = Fault == "nonce" ? "incorrect" : Nonce }
                }) },
                _ => throw new InvalidOperationException("Unexpected test provider endpoint")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(payload) });
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                rsa.Dispose();
                wrongSigningKey.Dispose();
            }
            base.Dispose(disposing);
        }
    }
    [Fact]
    public async Task BeginUsesOpenIdScopesAndSeparateCallback()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32]))
            .UseSetting("IntuitSignIn:ClientId", "intuit-client")
            .UseSetting("IntuitSignIn:ClientSecret", "intuit-secret")
            .UseSetting("IntuitSignIn:RedirectUri", "https://api.example.test/api/auth/intuit/callback")
            .UseSetting("IntuitSignIn:ClientSubscriptionUrl", "https://app.example.test/subscriptions")
            .UseSetting("IntuitSignIn:DiscoveryUrl", "https://developer.api.intuit.com/.well-known/openid_sandbox_configuration"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync("/api/auth/intuit/start");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.StartsWith("https://appcenter.intuit.com/connect/oauth2?", location);
        var decoded = Uri.UnescapeDataString(location);
        Assert.Contains("scope=openid profile email", decoded);
        Assert.DoesNotContain("com.intuit.quickbooks.accounting", decoded);
        Assert.Contains("redirect_uri=https://api.example.test/api/auth/intuit/callback", decoded);
        Assert.Contains("state=", decoded);
        Assert.Contains("nonce=", decoded);
        using var callback = await client.GetAsync("/api/auth/intuit/callback?state=unknown&code=unused");
        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        using var exchange = await client.PostAsync("/api/auth/intuit/exchange",
            new StringContent("""{"code":"unknown"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, exchange.StatusCode);
    }

    [Fact]
    public async Task RejectsUnconfiguredRedirect()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Operator:ApiKey", "test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32]))
            .UseSetting("IntuitSignIn:ClientId", "intuit-client")
            .UseSetting("IntuitSignIn:ClientSecret", "intuit-secret"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync("/api/auth/intuit/start");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("intuit_signin_unavailable", await response.Content.ReadAsStringAsync());
    }
}
