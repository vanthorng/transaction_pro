using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Domain;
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
        var end = await db.Organizations.Where(x => x.Id == OrganizationId).Select(x => x.TrialEndsAt).SingleAsync(ct);
        return DateTimeOffset.UtcNow < end;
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

    public static async Task ResolveAsync(HttpContext context, RequestDelegate next, string apiKey)
    {
        if (!context.Request.Path.StartsWithSegments("/api") ||
            context.Request.Path.StartsWithSegments("/api/auth") ||
            context.Request.Path == "/api/plans" ||
            context.Request.Path.StartsWithSegments("/api/invitations") ||
            context.Request.Path.StartsWithSegments("/api/bootstrap") ||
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
                var organization = await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == organizationId, context.RequestAborted);
                if (!new TrialPolicy(organization.TrialStartedAt, organization.TrialEndsAt).CanStartWork(DateTimeOffset.UtcNow))
                { context.Response.StatusCode = 403; await context.Response.WriteAsJsonAsync(new { error = "trial_expired" }); return; }
            }
        }
        else if (context.RequestServices.GetRequiredService<IWebHostEnvironment>().IsDevelopment())
        {
            var supplied = Encoding.UTF8.GetBytes(context.Request.Headers["X-Api-Key"].ToString());
            var expected = Encoding.UTF8.GetBytes(apiKey);
            if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(supplied, expected))
            { context.Response.StatusCode = 401; return; }
            var db = context.RequestServices.GetRequiredService<ImportDbContext>();
            if (await db.Organizations.AnyAsync(x => x.Id == TenantIds.Legacy && x.IsClaimed, context.RequestAborted))
            { context.Response.StatusCode = 403; await context.Response.WriteAsJsonAsync(new { error = "legacy_operator_retired" }); return; }
        }
        else { context.Response.StatusCode = 401; return; }

        await next(context);
    }

    private static bool IsNewWork(HttpRequest request) =>
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/imports")) ||
        (request.Method == "GET" && request.Path == "/api/connections/start") ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/exports")) ||
        (request.Method == "POST" && request.Path.StartsWithSegments("/api/schedules"));
}
