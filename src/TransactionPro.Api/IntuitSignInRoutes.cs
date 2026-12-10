
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Identity;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using TransactionPro.Infrastructure;

public static class IntuitSignInRoutes
{
    public const string SessionScheme = "TransactionPro.Intuit";
    private const string BrowserCookie = "__Host-transactionpro-intuit";
    private static CookieOptions BrowserOptions() => new()
    {
        Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = TimeSpan.FromMinutes(10)
    };

    public static void MapIntuitSignInRoutes(this WebApplication app)
    {
        var routes = app.MapGroup("/api/auth/intuit").RequireRateLimiting("IntuitSignIn").WithTags("Intuit sign-in");
        routes.MapGet("/start", async (HttpContext context, IntuitSignInService service, IntuitSignInOptions options, CancellationToken ct) =>
        {
            if (!options.IsConfigured) return Results.Json(new { error = "intuit_signin_unavailable" }, statusCode: 503);
            var url = await BeginAsync(context, service, ct);
            return Results.Redirect(url.ToString());
        }).WithSummary("Start Sign in with Intuit without QBO Accounting access");

        routes.MapGet("/callback", async (string? state, string? code, HttpContext context,
            IntuitSignInService service, IntuitSignInOptions options, CancellationToken ct) =>
        {
            DoNotCache(context);
            if (!options.IsConfigured) return Results.Json(new { error = "intuit_signin_unavailable" }, statusCode: 503);
            if (state is not { Length: 64 } || string.IsNullOrEmpty(code) || code.Length > 4096 ||
                !context.Request.Cookies.TryGetValue(BrowserCookie, out var browser))
                return Results.BadRequest(new { error = "invalid_signin_state" });
            context.Response.Cookies.Delete(BrowserCookie, BrowserOptions());
            try
            {
                var handoff = await service.CompleteAsync(state, code, browser, ct);
                return Results.Redirect(options.ClientSubscriptionUrl + "#code=" + handoff);
            }
            catch (IntuitSignInException ex)
            {
                return ex.Message == "intuit_account_conflict" ? Results.Conflict(new { error = ex.Message })
                    : Results.BadRequest(new { error = ex.Message });
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return Results.Conflict(new { error = "intuit_account_conflict" });
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException ||
                ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                return Results.Json(new { error = "intuit_signin_unavailable" }, statusCode: 502);
            }
        }).WithSummary("Validate the Intuit response and redirect to the configured client");

        routes.MapPost("/exchange", async (ExchangeRequest request, HttpContext context, IntuitSignInService service,
            SignInManager<AppUser> signIn, UserManager<AppUser> users, ImportDbContext db,
            IOptionsMonitor<BearerTokenOptions> tokens, CancellationToken ct) =>
        {
            DoNotCache(context);
            var user = request.Code is { Length: 64 } ? await service.RedeemAsync(request.Code, ct) : null;
            if (user is null) return Results.BadRequest(new { error = "invalid_signin_code" });
            if (!await signIn.CanSignInAsync(user) || await users.IsLockedOutAsync(user) ||
                !await db.UserLogins.AnyAsync(x => x.UserId == user.Id && x.LoginProvider == "Intuit", ct))
                return Results.Json(new { error = "intuit_signin_restricted" }, statusCode: 403);
            return await IssueSessionAsync(user, signIn, db, tokens.Get(SessionScheme), ct);
        }).RequireCors("IntuitClient").WithSummary("Exchange the one-time sign-in code for API credentials");

        routes.MapPost("/refresh", async (RefreshRequest request, HttpContext context, SignInManager<AppUser> signIn,
            UserManager<AppUser> users, ImportDbContext db, IOptionsMonitor<BearerTokenOptions> tokens, CancellationToken ct) =>
        {
            DoNotCache(context);
            var settings = tokens.Get(SessionScheme);
            var now = (settings.TimeProvider ?? TimeProvider.System).GetUtcNow();
            var ticket = request.RefreshToken is { Length: > 0 and <= 8192 }
                ? settings.RefreshTokenProtector.Unprotect(request.RefreshToken) : null;
            if (ticket?.Properties.ExpiresUtc is not { } expires || expires <= now) return Results.Unauthorized();
            var user = await signIn.ValidateSecurityStampAsync(ticket.Principal);
            if (user is null || !await signIn.CanSignInAsync(user) || await users.IsLockedOutAsync(user) ||
                !await db.UserLogins.AnyAsync(x => x.UserId == user.Id && x.LoginProvider == "Intuit", ct))
                return Results.Unauthorized();
            return await IssueSessionAsync(user, signIn, db, settings, ct);
        }).RequireCors("IntuitClient").WithSummary("Refresh a session created by Sign in with Intuit");
    }

    private static async Task<IResult> IssueSessionAsync(AppUser user, SignInManager<AppUser> signIn, ImportDbContext db,
        BearerTokenOptions settings, CancellationToken ct)
    {
        var ids = await db.Memberships.Where(x => x.UserId == user.Id).Select(x => x.OrganizationId).OrderBy(x => x).ToListAsync(ct);
        var active = ids.Count > 0 && await SubscriptionStore.ActiveTrials(db, DateTimeOffset.UtcNow)
            .AnyAsync(x => ids.Contains(x.OrganizationId), ct);
        var principal = await signIn.CreateUserPrincipalAsync(user);
        var scheme = SessionScheme;
        var now = (settings.TimeProvider ?? TimeProvider.System).GetUtcNow();
        return Results.Ok(new
        {
            tokenType = "Bearer",
            accessToken = settings.BearerTokenProtector.Protect(new AuthenticationTicket(principal,
                new AuthenticationProperties { ExpiresUtc = now + settings.BearerTokenExpiration }, scheme + ":AccessToken")),
            expiresIn = (long)settings.BearerTokenExpiration.TotalSeconds,
            refreshToken = settings.RefreshTokenProtector.Protect(new AuthenticationTicket(principal,
                new AuthenticationProperties { ExpiresUtc = now + settings.RefreshTokenExpiration }, scheme + ":RefreshToken")),
            nextAction = ids.Count == 0 ? "ChooseOrganization" : active ? "OpenApp" : "ChooseSubscription",
            organizationIds = ids
        });
    }

    private static async Task<Uri> BeginAsync(HttpContext context, IntuitSignInService service, CancellationToken ct)
    {
        var browser = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var url = await service.BeginAsync(browser, ct);
        context.Response.Cookies.Append(BrowserCookie, browser, BrowserOptions());
        DoNotCache(context);
        return url;
    }

    private static void DoNotCache(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    public sealed record ExchangeRequest(string? Code);
    public sealed record RefreshRequest(string? RefreshToken);
}
