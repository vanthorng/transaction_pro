using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

public static class OrganizationRoutes
{
    public static void MapOrganizationRoutes(this WebApplication app)
    {
        app.MapGet("/api/trial", async (RequestTenant tenant, SubscriptionStore store, CancellationToken ct) =>
        {
            var entitlement = await store.GetEntitlementsAsync(tenant.OrganizationId, ct);
            var subscriptions = await store.ListAsync(tenant.OrganizationId, ct);
            var trial = subscriptions.SingleOrDefault(x => x.PlanKey == "trial");
            return Results.Ok(new
            {
                Plan = "Trial", Status = entitlement.Status == "NotStarted" ? "NotStarted" : entitlement.CanStartWork ? "Active" : "Expired",
                TrialStartedAt = trial?.StartedAt, TrialEndsAt = trial?.EndsAt,
                entitlement.MonthlyRecordLimit, entitlement.DaysRemaining
            });
        }).WithTags("Trial").WithSummary("Get 30-day trial status and unlimited record allowance");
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
            var organization = new Organization { Name = name, TrialStartedAt = DateTimeOffset.UnixEpoch,
                TrialEndsAt = DateTimeOffset.UnixEpoch };
            db.Organizations.Add(organization);
            db.Memberships.Add(new Membership { OrganizationId = organization.Id, UserId = userId, Role = "Owner" });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/organizations/{organization.Id}", new
            {
                organization.Id, organization.Name, organization.TrialStartedAt, organization.TrialEndsAt,
                MonthlyRecordLimit = (int?)null
            });
        }).WithSummary("Create an organization; its owner can then activate a 30-day trial");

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
            if (target is null || !target.EmailConfirmed) return Results.BadRequest(new { error = "Use an invitation for an unverified account" });
            if (await db.Memberships.AnyAsync(x => x.OrganizationId == organizationId && x.UserId == target.Id, ct))
                return Results.Conflict(new { error = "User is already a member" });
            db.Memberships.Add(new Membership { OrganizationId = organizationId, UserId = target.Id, Role = request.Role });
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/organizations/{organizationId}/members/{target.Id}", new { target.Id, target.Email, request.Role });
        }).WithSummary("Add an existing registered user to an organization");

        group.MapPost("/{organizationId:guid}/invitations", async (Guid organizationId, AddMemberRequest request,
            ClaimsPrincipal user, ImportDbContext db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId)) return Results.Unauthorized();
            var actor = await db.Memberships.SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.UserId == actorId, ct);
            if (actor is null) return Results.NotFound();
            if (actor.Role is not ("Owner" or "Admin")) return Results.Forbid();
            if (request.Role is not ("Member" or "Admin") || string.IsNullOrWhiteSpace(request.Email))
                return Results.BadRequest(new { error = "Email and Member or Admin role are required" });
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var invite = new Invitation
            {
                OrganizationId = organizationId, NormalizedEmail = request.Email.Trim().ToUpperInvariant(),
                Role = request.Role, CodeHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))),
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(7), CreatedByUserId = actorId
            };
            db.Invitations.Add(invite);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/organizations/{organizationId}/invitations/{invite.Id}",
                new { invite.Id, invite.ExpiresAt, code });
        }).WithSummary("Create a single-use invitation code for a member");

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

        group.MapPost("/{organizationId:guid}/transfer-owner", async (Guid organizationId, TransferOwnerRequest request,
            ClaimsPrincipal user, ImportDbContext db, SubscriptionStore subscriptions, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId)) return Results.Unauthorized();
            if (request.UserId == actorId) return Results.BadRequest(new { error = "Select another member" });
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await subscriptions.LockOrganizationAsync(organizationId, ct);
            var owner = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.UserId == actorId, ct);
            if (owner is null) return Results.NotFound();
            if (owner.Role != "Owner") return Results.Forbid();
            var target = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.UserId == request.UserId, ct);
            if (target is null) return Results.NotFound();
            await db.Memberships.Where(x => x.Id == owner.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.Role, "Admin"), ct);
            await db.Memberships.Where(x => x.Id == target.Id).ExecuteUpdateAsync(x => x.SetProperty(m => m.Role, "Owner"), ct);
            db.AuditEvents.Add(new AuditEvent { OrganizationId = organizationId, OperatorId = organizationId.ToString(),
                Action = "OwnerTransferred" });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Results.Ok(new { ownerId = request.UserId });
        }).WithSummary("Transfer organization ownership to another member");

        app.MapPost("/api/invitations/accept", async (AcceptInvitationRequest request, ClaimsPrincipal user,
            ImportDbContext db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
                string.IsNullOrWhiteSpace(request.Code)) return Results.BadRequest();
            var current = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, ct);
            if (current?.NormalizedEmail is null) return Results.Unauthorized();
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Code.Trim())));
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var invitation = await db.Invitations.AsNoTracking().SingleOrDefaultAsync(x => x.CodeHash == hash, ct);
            if (invitation is null || invitation.NormalizedEmail != current.NormalizedEmail || invitation.ExpiresAt <= DateTimeOffset.UtcNow)
                return Results.BadRequest(new { error = "Invalid or expired invitation" });
            var claimed = await db.Invitations.Where(x => x.Id == invitation.Id && x.AcceptedAt == null)
                .ExecuteUpdateAsync(x => x.SetProperty(i => i.AcceptedAt, DateTimeOffset.UtcNow), ct);
            if (claimed == 0) return Results.Conflict(new { error = "Invitation already used" });
            if (await db.Memberships.AnyAsync(x => x.OrganizationId == invitation.OrganizationId && x.UserId == userId, ct))
                return Results.Conflict(new { error = "Already a member" });
            db.Memberships.Add(new Membership { OrganizationId = invitation.OrganizationId, UserId = userId, Role = invitation.Role });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Results.Ok(new { invitation.OrganizationId, invitation.Role });
        }).RequireAuthorization().WithTags("Organizations").WithSummary("Accept a single-use invitation code");
    }
}

public sealed record CreateOrganizationRequest(string? Name);
public sealed record AddMemberRequest(string? Email, string? Role);
public sealed record AcceptInvitationRequest(string? Code);
public sealed record TransferOwnerRequest(Guid UserId);

public sealed class DevelopmentEmailSender : IEmailSender<AppUser>
{
    public Task SendConfirmationLinkAsync(AppUser user, string email, string confirmationLink) => Task.CompletedTask;
    public Task SendPasswordResetLinkAsync(AppUser user, string email, string resetLink) => Task.CompletedTask;
    public Task SendPasswordResetCodeAsync(AppUser user, string email, string resetCode) => Task.CompletedTask;
}
