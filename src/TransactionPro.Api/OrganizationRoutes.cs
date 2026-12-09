using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

public static class OrganizationRoutes
{
    public static void MapOrganizationRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/organizations").RequireAuthorization().WithTags("Organizations");
        group.MapGet("/", async (ClaimsPrincipal user, ImportDbContext db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Results.Unauthorized();
            var organizations = await db.Memberships.AsNoTracking()
                .Where(x => x.UserId == userId)
                .Join(db.Organizations, m => m.OrganizationId, o => o.Id,
                    (m, o) => new { o.Id, o.Name, m.Role, o.TrialStartedAt, o.TrialEndsAt })
                .ToListAsync(ct);
            return Results.Ok(organizations);
        }).WithSummary("List your organizations and trial dates");
        group.MapPost("/", async (CreateOrganizationRequest request, ClaimsPrincipal user, ImportDbContext db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Results.Unauthorized();
            var name = request.Name?.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 120) return Results.BadRequest(new { error = "Organization name must be 1-120 characters" });
            var trial = TrialPolicy.Start(DateTimeOffset.UtcNow);
            var organization = new Organization { Name = name, TrialStartedAt = trial.StartedAt, TrialEndsAt = trial.EndsAt };
            db.Organizations.Add(organization);
            db.Memberships.Add(new Membership { OrganizationId = organization.Id, UserId = userId, Role = "Owner" });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/organizations/{organization.Id}", new
            {
                organization.Id, organization.Name, organization.TrialStartedAt, organization.TrialEndsAt,
                MonthlyRecordLimit = trial.MonthlyRecordLimit
            });
        }).WithSummary("Create an organization with a 30-day trial");

        group.MapGet("/{organizationId:guid}/members", async (Guid organizationId, ClaimsPrincipal user, ImportDbContext db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
                !await db.Memberships.AnyAsync(x => x.OrganizationId == organizationId && x.UserId == userId, ct)) return Results.NotFound();
            var members = await db.Memberships.Where(x => x.OrganizationId == organizationId)
                .Join(db.Users, m => m.UserId, u => u.Id, (m, u) => new { u.Id, u.Email, m.Role })
                .ToListAsync(ct);
            return Results.Ok(members);
        }).WithSummary("List organization members");

        group.MapPost("/{organizationId:guid}/members", async (Guid organizationId, AddMemberRequest request,
            ClaimsPrincipal user, ImportDbContext db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId)) return Results.Unauthorized();
            var actor = await db.Memberships.SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.UserId == actorId, ct);
            if (actor is null) return Results.NotFound();
            if (actor.Role is not ("Owner" or "Admin")) return Results.Forbid();
            if (request.Role is not ("Member" or "Admin") || string.IsNullOrWhiteSpace(request.Email))
                return Results.BadRequest(new { error = "Use an existing user email and Member or Admin role" });
            var normalized = request.Email.Trim().ToUpperInvariant();
            var target = await db.Users.SingleOrDefaultAsync(x => x.NormalizedEmail == normalized, ct);
            if (target is null) return Results.NotFound();
            if (await db.Memberships.AnyAsync(x => x.OrganizationId == organizationId && x.UserId == target.Id, ct))
                return Results.Conflict(new { error = "User is already a member" });
            db.Memberships.Add(new Membership { OrganizationId = organizationId, UserId = target.Id, Role = request.Role });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/organizations/{organizationId}/members/{target.Id}", new { target.Id, target.Email, request.Role });
        }).WithSummary("Add an existing registered user to an organization");

        group.MapDelete("/{organizationId:guid}/members/{memberId:guid}", async (Guid organizationId, Guid memberId,
            ClaimsPrincipal user, ImportDbContext db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId)) return Results.Unauthorized();
            var actor = await db.Memberships.SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.UserId == actorId, ct);
            if (actor is null) return Results.NotFound();
            if (actor.Role is not ("Owner" or "Admin")) return Results.Forbid();
            var member = await db.Memberships.SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.UserId == memberId, ct);
            if (member is null) return Results.NotFound();
            if (member.Role == "Owner") return Results.Conflict(new { error = "Transfer ownership before removing the owner" });
            await db.CompanyGrants.Where(x => x.OrganizationId == organizationId && x.UserId == memberId).ExecuteDeleteAsync(ct);
            db.Memberships.Remove(member);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).WithSummary("Remove an organization member and their company grants");
    }
}

public sealed record CreateOrganizationRequest(string? Name);
public sealed record AddMemberRequest(string? Email, string? Role);

public sealed class DevelopmentEmailSender : IEmailSender<AppUser>
{
    public Task SendConfirmationLinkAsync(AppUser user, string email, string confirmationLink) => Task.CompletedTask;
    public Task SendPasswordResetLinkAsync(AppUser user, string email, string resetLink) => Task.CompletedTask;
    public Task SendPasswordResetCodeAsync(AppUser user, string email, string resetCode) => Task.CompletedTask;
}
