using Microsoft.EntityFrameworkCore;
using TransactionPro.Infrastructure;

public static class CompanyRoutes
{
    public static void MapCompanyRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/companies").WithTags("QBO company access");
        group.MapGet("/{realmId}/grants", async (string realmId, RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
            var grants = await db.CompanyGrants.Where(x => x.OrganizationId == tenant.OrganizationId && x.RealmId == realmId)
                .Select(x => new { x.UserId, x.RealmId }).ToListAsync(ct);
            return Results.Ok(grants);
        }).WithSummary("List company grants");
        group.MapPost("/{realmId}/grants", async (string realmId, CompanyGrantRequest request,
            RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
            if (!await db.Memberships.AnyAsync(x => x.OrganizationId == tenant.OrganizationId && x.UserId == request.UserId, ct))
                return Results.BadRequest(new { error = "User is not a member of this organization" });
            if (await db.CompanyGrants.AnyAsync(x => x.OrganizationId == tenant.OrganizationId && x.UserId == request.UserId && x.RealmId == realmId, ct))
                return Results.Conflict(new { error = "Company grant already exists" });
            var grant = new CompanyGrant { OrganizationId = tenant.OrganizationId, UserId = request.UserId, RealmId = realmId };
            db.CompanyGrants.Add(grant);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/companies/{Uri.EscapeDataString(realmId)}/grants/{request.UserId}", new { request.UserId, realmId });
        }).WithSummary("Grant a member access to a QBO company");
        group.MapDelete("/{realmId}/grants/{userId:guid}", async (string realmId, Guid userId,
            RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
            var removed = await db.CompanyGrants.Where(x => x.OrganizationId == tenant.OrganizationId && x.RealmId == realmId && x.UserId == userId)
                .ExecuteDeleteAsync(ct);
            return removed == 0 ? Results.NotFound() : Results.NoContent();
        }).WithSummary("Remove a member's access to a QBO company");
    }
}

public sealed record CompanyGrantRequest(Guid UserId);
