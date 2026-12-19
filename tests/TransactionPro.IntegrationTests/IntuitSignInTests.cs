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
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32]))
            .UseSetting("IntuitSignIn:ClientId", "intuit-client")
            .UseSetting("IntuitSignIn:ClientSecret", "intuit-secret")
            .UseSetting("IntuitSignIn:RedirectUri", "https://api.example.test/api/auth/intuit/callback")
            .UseSetting("IntuitSignIn:ClientSubscriptionUrl", "https://app.example.test/subscriptions")
            .UseSetting("IntuitSignIn:DiscoveryUrl", "https://provider.example.test/discovery"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { AllowAutoRedirect = false, BaseAddress = new Uri("https://api.example.test") });

        string? callbackPath = null;
        string? browserCookie = null;
        async Task<HttpResponseMessage> CallbackAsync(string? fault)
        {
            using var start = await client.GetAsync("/api/auth/intuit/start");
            Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
            var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query);
            provider.Nonce = query["nonce"].ToString();
            provider.Fault = fault;
            callbackPath = $"/api/auth/intuit/callback?state={query["state"]}&code=provider-code";
            browserCookie = start.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];
            return await client.GetAsync(callbackPath);
        }

        foreach (var fault in new[] { "nonce", "issuer", "audience", "expiry", "signature" })
        {
            using var invalid = await CallbackAsync(fault);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var callback = await CallbackAsync(null);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        using var isolatedBrowser = factory.CreateClient(new WebApplicationFactoryClientOptions
        { AllowAutoRedirect = false, HandleCookies = false, BaseAddress = client.BaseAddress! });
        using var replayRequest = new HttpRequestMessage(HttpMethod.Get, callbackPath);
        replayRequest.Headers.Add("Cookie", browserCookie);
        using var stateReplay = await isolatedBrowser.SendAsync(replayRequest);
        Assert.Equal(HttpStatusCode.BadRequest, stateReplay.StatusCode);
        Assert.Contains("invalid_signin_state", await stateReplay.Content.ReadAsStringAsync());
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

        var refreshToken = document.RootElement.GetProperty("refreshToken").GetString();
        using var refreshed = await client.PostAsJsonAsync("/api/auth/intuit/refresh", new { refreshToken });
        refreshed.EnsureSuccessStatusCode();

        provider.Subject = "different-intuit-subject";
        using var collision = await CallbackAsync(null);
        Assert.Equal(HttpStatusCode.Conflict, collision.StatusCode);
        Assert.Contains("intuit_account_conflict", await collision.Content.ReadAsStringAsync());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        Assert.Single(await db.Users.ToListAsync());
        Assert.Equal("intuit-test-user", await db.UserLogins.Select(login => login.ProviderKey).SingleAsync());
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
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32]))
            .UseSetting("IntuitSignIn:ClientId", "intuit-client")
            .UseSetting("IntuitSignIn:ClientSecret", "intuit-secret")
            .UseSetting("IntuitSignIn:RedirectUri", "https://api.example.test/api/auth/intuit/callback")
            .UseSetting("IntuitSignIn:ClientSubscriptionUrl", "https://app.example.test/subscriptions")
            .UseSetting("IntuitSignIn:DiscoveryUrl", "https://developer.api.intuit.com/.well-known/openid_sandbox_configuration"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { AllowAutoRedirect = false, BaseAddress = new Uri("https://api.example.test") });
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
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.IntuitSignInStates.ExecuteUpdateAsync(x => x.SetProperty(s => s.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }
        var state = QueryHelpers.ParseQuery(response.Headers.Location!.Query)["state"].ToString();
        using var expired = await client.GetAsync($"/api/auth/intuit/callback?state={state}&code=unused");
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Contains("invalid_signin_state", await expired.Content.ReadAsStringAsync());
        using var callback = await client.GetAsync("/api/auth/intuit/callback?state=unknown&code=unused");
        Assert.Equal(HttpStatusCode.BadRequest, callback.StatusCode);
        using var exchange = await client.PostAsync("/api/auth/intuit/exchange",
            new StringContent("""{"code":"unknown"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, exchange.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://app.example.test/subscriptions")]
    [InlineData("https://app.example.test/subscriptions?returnTo=https://elsewhere.example.test")]
    public async Task MissingOrUnsafeClientUrlDisablesOnlySignIn(string clientUrl)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32]))
            .UseSetting("IntuitSignIn:ClientId", "intuit-client")
            .UseSetting("IntuitSignIn:ClientSecret", "intuit-secret")
            .UseSetting("IntuitSignIn:RedirectUri", "https://api.example.test/api/auth/intuit/callback")
            .UseSetting("IntuitSignIn:DiscoveryUrl", "https://provider.example.test/discovery")
            .UseSetting("IntuitSignIn:ClientSubscriptionUrl", clientUrl));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var response = await client.GetAsync("/api/auth/intuit/start");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("intuit_signin_unavailable", await response.Content.ReadAsStringAsync());
        using var callback = await client.GetAsync("/api/auth/intuit/callback?state=unused&code=unused");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, callback.StatusCode);
        Assert.Null(callback.Headers.Location);
        foreach (var path in new[] { "/api/auth/register", "/api/auth/login", "/api/auth/forgotPassword", "/api/auth/intuit/link" })
        {
            using var retired = await client.PostAsJsonAsync(path, new { email = "person@example.test", password = "Sample-password-112!" });
            Assert.Equal(HttpStatusCode.NotFound, retired.StatusCode);
        }
    }
}
