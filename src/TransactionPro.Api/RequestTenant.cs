using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Infrastructure;

public sealed class RequestTenant
{
    public Guid OrganizationId { get; set; } = TenantIds.Legacy;
    public Guid? UserId { get; set; }
    public string Role { get; set; } = "Owner";
    public string OperatorId => UserId is null ? "admin" : OrganizationId.ToString();
    public bool CanManageCompanies => Role is "Owner" or "Admin";

    public async Task<bool> CanStartWorkAsync(ImportDbContext db, CancellationToken ct)
    {
        if (UserId is null) return true;
        return await SubscriptionStore.ActiveTrials(db, DateTimeOffset.UtcNow)
            .AnyAsync(x => x.OrganizationId == OrganizationId, ct);
    }

    public async Task<bool> CanUseCompanyAsync(ImportDbContext db, string realmId, CancellationToken ct)
    {
        return await CanViewCompanyAsync(db, realmId, ct) &&
            await db.RealmConnections.AnyAsync(x => x.RealmId == realmId && x.IsConnected, ct);
    }

    public async Task<bool> CanViewCompanyAsync(ImportDbContext db, string realmId, CancellationToken ct)
    {
        if (UserId is null) return await db.RealmConnections.AnyAsync(x => x.RealmId == realmId && x.OperatorId == "admin", ct);
        if (!await db.RealmConnections.AnyAsync(x => x.RealmId == realmId && x.OrganizationId == OrganizationId, ct)) return false;
        return CanManageCompanies || await db.CompanyGrants.AnyAsync(x => x.OrganizationId == OrganizationId && x.UserId == UserId && x.RealmId == realmId, ct);
    }

    public static async Task ResolveAsync(HttpContext context, RequestDelegate next)
    {
        if (!context.Request.Path.StartsWithSegments("/api") ||
            context.Request.Path.StartsWithSegments("/api/auth") ||
            context.Request.Path.StartsWithSegments(SampleRoutes.Prefix) ||
            string.Equals(context.Request.Path.Value?.TrimEnd('/'), "/api/plans", StringComparison.OrdinalIgnoreCase) ||
            context.Request.Path.StartsWithSegments("/api/invitations") ||
            context.Request.Path.StartsWithSegments("/api/organizations"))
        {
            await next(context);
            return;
        }

        var tenant = context.RequestServices.GetRequiredService<RequestTenant>();
        if (context.User.Identity?.IsAuthenticated == true &&
            Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            if (!Guid.TryParse(context.Request.Headers["X-Organization-Id"], out var organizationId))
            { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "X-Organization-Id is required" }); return; }
            var db = context.RequestServices.GetRequiredService<ImportDbContext>();
            var member = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(
                x => x.UserId == userId && x.OrganizationId == organizationId, context.RequestAborted);
            if (member is null) { context.Response.StatusCode = 403; return; }
            tenant.OrganizationId = organizationId;
            tenant.UserId = userId;
            tenant.Role = member.Role;
            if (IsNewWork(context.Request))
            {
                if (!await tenant.CanStartWorkAsync(db, context.RequestAborted))
                {
                    var pending = await db.OrganizationSubscriptions.AnyAsync(x => x.OrganizationId == organizationId &&
                        x.Status == "PendingBilling", context.RequestAborted);
                    context.Response.StatusCode = 403;
                    await context.Response.WriteAsJsonAsync(new { error = pending ? "paid_plan_pending" : "trial_expired" });
                    return;
                }
            }
        }
        else { context.Response.StatusCode = 401; return; }

        await next(context);
    }

    private static bool IsNewWork(HttpRequest request) =>
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/imports")) ||
        (request.Method == "GET" && string.Equals(request.Path.Value?.TrimEnd('/'), "/api/connections/start", StringComparison.OrdinalIgnoreCase)) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/exports")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/deletes")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/updates")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/update-schedules")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/delete-schedules")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/deactivations")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/reactivations")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/reactivation-schedules")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/deactivation-schedules")) ||
        ((HttpMethods.IsPost(request.Method) || HttpMethods.IsPut(request.Method)) && request.Path.StartsWithSegments("/api/import-schedules")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/schedules"));
}
