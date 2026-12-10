using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using TransactionPro.Infrastructure;

public static class IntuitSignInRoutes
{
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
            var url = await BeginAsync(context, service, null, ct);
            return Results.Redirect(url.ToString());
        }).WithSummary("Start Sign in with Intuit without QBO Accounting access");

        routes.MapPost("/link", async (HttpContext context, IntuitSignInService service, IntuitSignInOptions options, CancellationToken ct) =>
        {
            if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
                return Results.Unauthorized();
            if (!options.IsConfigured) return Results.Json(new { error = "intuit_signin_unavailable" }, statusCode: 503);
            return Results.Ok(new { authorizationUrl = await BeginAsync(context, service, userId, ct) });
        }).RequireAuthorization(new Microsoft.AspNetCore.Authorization.AuthorizeAttribute
            { AuthenticationSchemes = IdentityConstants.BearerScheme })
            .RequireCors("IntuitClient").WithSummary("Link Intuit to the currently authenticated account");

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
                var url = handoff is null ? QueryHelpers.AddQueryString(options.ClientSubscriptionUrl, "linked", "true")
                    : options.ClientSubscriptionUrl + "#code=" + handoff;
                return Results.Redirect(url);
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
            if (!await signIn.CanSignInAsync(user) || await users.IsLockedOutAsync(user) || await users.GetTwoFactorEnabledAsync(user))
                return Results.Json(new { error = "intuit_signin_restricted" }, statusCode: 403);
            var ids = await db.Memberships.Where(x => x.UserId == user.Id).Select(x => x.OrganizationId).OrderBy(x => x).ToListAsync(ct);
            var active = ids.Count > 0 && await SubscriptionStore.ActiveTrials(db, DateTimeOffset.UtcNow)
                .AnyAsync(x => ids.Contains(x.OrganizationId), ct);
            var principal = await signIn.CreateUserPrincipalAsync(user);
            var scheme = IdentityConstants.BearerScheme;
            var settings = tokens.Get(scheme);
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
        }).RequireCors("IntuitClient").WithSummary("Exchange the one-time sign-in code for API credentials");
    }

    private static async Task<Uri> BeginAsync(HttpContext context, IntuitSignInService service, Guid? linker, CancellationToken ct)
    {
        var browser = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var url = await service.BeginAsync(browser, linker, ct);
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
}
