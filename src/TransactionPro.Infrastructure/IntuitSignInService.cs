using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace TransactionPro.Infrastructure;

public sealed class IntuitSignInOptions
{
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string RedirectUri { get; set; } = "";
    public string ClientSubscriptionUrl { get; set; } = "";
    public string DiscoveryUrl { get; set; } = "";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret) &&
        Uri.TryCreate(RedirectUri, UriKind.Absolute, out var redirect) && redirect.Scheme == Uri.UriSchemeHttps &&
        Uri.TryCreate(ClientSubscriptionUrl, UriKind.Absolute, out var client) && client.Scheme == Uri.UriSchemeHttps &&
        client.UserInfo.Length == 0 && client.Fragment.Length == 0 && client.Query.Length == 0 &&
        Uri.TryCreate(DiscoveryUrl, UriKind.Absolute, out var discovery) && discovery.Scheme == Uri.UriSchemeHttps;
}

public sealed class IntuitSignInService(ImportDbContext db, IntuitSignInOptions options, HttpClient http,
    UserManager<AppUser> users, IntuitDiscovery discovery)
{
    private const string AuthorizationEndpoint = "https://appcenter.intuit.com/connect/oauth2";

    public async Task<Uri> BeginAsync(string browser, Guid? linkingUserId, CancellationToken ct)
    {
        if (!options.IsConfigured) throw new InvalidOperationException("intuit_signin_unavailable");
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        db.IntuitSignInStates.Add(new IntuitSignInState
        {
            StateHash = Hash(state + ":" + browser), NonceHash = Hash(nonce), LinkingUserId = linkingUserId,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10)
        });
        await db.SaveChangesAsync(ct);
        var query = $"client_id={Uri.EscapeDataString(options.ClientId)}&response_type=code&scope={Uri.EscapeDataString("openid profile email")}&redirect_uri={Uri.EscapeDataString(options.RedirectUri)}&state={state}&nonce={nonce}";
        return new Uri($"{AuthorizationEndpoint}?{query}");
    }

    public async Task<string?> CompleteAsync(string state, string code, string browser, CancellationToken ct)
    {
        var hash = Hash(state + ":" + browser);
        var now = DateTimeOffset.UtcNow;
        var states = db.IntuitSignInStates.Where(x => x.StateHash == hash && x.ConsumedAt == null && x.ExpiresAt > now);
        var pending = await states.AsNoTracking().SingleOrDefaultAsync(ct);
        if (pending is null || await states.ExecuteUpdateAsync(x => x.SetProperty(s => s.ConsumedAt, now), ct) != 1)
            throw new IntuitSignInException("invalid_signin_state");

        var metadata = await discovery.GetAsync(ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, SecureEndpoint(metadata.TokenEndpoint));
        var credentials = Uri.EscapeDataString(options.ClientId) + ":" + Uri.EscapeDataString(options.ClientSecret);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = options.RedirectUri
        });
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new IntuitSignInException("intuit_code_rejected");
        using var token = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        var idToken = ReadString(token.RootElement, "id_token");
        if (idToken is null) throw new IntuitSignInException("invalid_intuit_token");
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        var validation = new TokenValidationParameters
        {
            ValidIssuer = metadata.Issuer, ValidAudience = options.ClientId,
            IssuerSigningKeys = metadata.SigningKeys, ValidateIssuerSigningKey = true,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256], ClockSkew = TimeSpan.FromMinutes(1),
            IgnoreTrailingSlashWhenValidatingAudience = false
        };
        var validated = await handler.ValidateTokenAsync(idToken, validation);
        if (validated.Exception is SecurityTokenSignatureKeyNotFoundException)
        {
            discovery.Refresh();
            validation.IssuerSigningKeys = (await discovery.GetAsync(ct)).SigningKeys;
            validated = await handler.ValidateTokenAsync(idToken, validation);
        }
        if (!validated.IsValid || validated.SecurityToken is not JsonWebToken jwt ||
            !jwt.TryGetPayloadValue<string>("nonce", out var nonce) || nonce is null || Hash(nonce) != pending.NonceHash ||
            string.IsNullOrWhiteSpace(jwt.Subject) || jwt.Subject.Length > 128 ||
            (jwt.Audiences.Count() > 1 || jwt.TryGetPayloadValue<string>("azp", out _)) &&
                (!jwt.TryGetPayloadValue<string>("azp", out var party) || party != options.ClientId))
            throw new IntuitSignInException("invalid_intuit_token");

        var subject = jwt.Subject;
        var linked = await users.FindByLoginAsync("Intuit", subject);
        string? email = null;
        if (linked is null && pending.LinkingUserId is null)
        {
            if (jwt.TryGetPayloadValue<bool>("email_verified", out var verified) && verified)
                jwt.TryGetPayloadValue("email", out email);
            if (string.IsNullOrWhiteSpace(email))
            {
                var access = ReadString(token.RootElement, "access_token") ?? throw new IntuitSignInException("intuit_email_required");
                using var infoRequest = new HttpRequestMessage(HttpMethod.Get, SecureEndpoint(metadata.UserInfoEndpoint));
                infoRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
                using var infoResponse = await http.SendAsync(infoRequest, ct);
                infoResponse.EnsureSuccessStatusCode();
                using var info = JsonDocument.Parse(await infoResponse.Content.ReadAsStreamAsync(ct));
                if (ReadString(info.RootElement, "sub") != subject || !IsVerifiedEmail(info.RootElement))
                    throw new IntuitSignInException("intuit_email_required");
                email = ReadString(info.RootElement, "email");
            }
            if (string.IsNullOrWhiteSpace(email) || email.Length > 256)
                throw new IntuitSignInException("intuit_email_required");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (pending.LinkingUserId is Guid linker)
        {
            var owner = await users.FindByIdAsync(linker.ToString()) ?? throw new IntuitSignInException("invalid_signin_state");
            await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "AspNetUsers" WHERE "Id" = {linker} FOR UPDATE""", ct);
            if ((linked is not null && linked.Id != linker) ||
                (await users.GetLoginsAsync(owner)).Any(x => x.LoginProvider == "Intuit" && x.ProviderKey != subject))
                throw new IntuitSignInException("intuit_account_conflict");
            if (linked is null && !(await users.AddLoginAsync(owner, new UserLoginInfo("Intuit", subject, "Intuit"))).Succeeded)
                throw new IntuitSignInException("intuit_account_conflict");
            var migrated = await db.OrganizationSubscriptions.Where(x => x.PlanKey == "trial" && x.CreatedByUserId == null &&
                db.Memberships.Any(m => m.OrganizationId == x.OrganizationId && m.UserId == linker && m.Role == "Owner"))
                .OrderBy(x => x.StartedAt).Select(x => (Guid?)x.OrganizationId).FirstOrDefaultAsync(ct);
            if (migrated is Guid organizationId)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "TrialClaims" ("ProviderSubject", "OrganizationId", "UserId")
                    VALUES ({subject}, {organizationId}, {linker}) ON CONFLICT ("ProviderSubject") DO NOTHING
                    """, ct);
            await tx.CommitAsync(ct);
            return null;
        }

        if (linked is null)
        {
            if (await users.FindByNameAsync(email!) is not null ||
                await db.Users.AnyAsync(x => x.NormalizedEmail == users.NormalizeEmail(email), ct))
                throw new IntuitSignInException("intuit_account_conflict");
            linked = new AppUser { Id = Guid.NewGuid(), UserName = email, Email = email, EmailConfirmed = true };
            if (!(await users.CreateAsync(linked)).Succeeded ||
                !(await users.AddLoginAsync(linked, new UserLoginInfo("Intuit", subject, "Intuit"))).Succeeded)
                throw new IntuitSignInException("intuit_account_conflict");
        }
        var handoff = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        db.IntuitHandoffs.Add(new IntuitHandoff { CodeHash = Hash(handoff), UserId = linked.Id,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2) });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return handoff;
    }

    public async Task<AppUser?> RedeemAsync(string code, CancellationToken ct)
    {
        var hash = Hash(code);
        var now = DateTimeOffset.UtcNow;
        var records = db.IntuitHandoffs.Where(x => x.CodeHash == hash && x.ConsumedAt == null && x.ExpiresAt > now);
        var id = await records.Select(x => (Guid?)x.UserId).SingleOrDefaultAsync(ct);
        return id is Guid userId && await records.ExecuteUpdateAsync(x => x.SetProperty(h => h.ConsumedAt, now), ct) == 1
            ? await users.FindByIdAsync(userId.ToString()) : null;
    }

    private static string? ReadString(JsonElement data, string key) =>
        data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsVerifiedEmail(JsonElement data) =>
        (data.TryGetProperty("email_verified", out var flag) || data.TryGetProperty("emailVerified", out flag)) &&
        (flag.ValueKind == JsonValueKind.True || flag.ValueKind == JsonValueKind.String && flag.GetString() == "true");

    private static Uri SecureEndpoint(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
            ? uri : throw new IntuitSignInException("invalid_intuit_metadata");

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public sealed class IntuitSignInException(string code) : Exception(code);

public sealed class IntuitDiscovery(IntuitSignInOptions options, HttpClient client)
{
    private ConfigurationManager<OpenIdConnectConfiguration>? manager;
    private readonly object gate = new();

    public Task<OpenIdConnectConfiguration> GetAsync(CancellationToken ct)
    {
        lock (gate)
        {
            manager ??= new ConfigurationManager<OpenIdConnectConfiguration>(options.DiscoveryUrl,
                new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever(client));
            return manager.GetConfigurationAsync(ct);
        }
    }

    public void Refresh() => manager?.RequestRefresh();
}
