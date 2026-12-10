using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Infrastructure;

public static class BootstrapRoutes
{
    public static void MapBootstrapRoutes(this WebApplication app, IConfiguration configuration)
    {
        app.MapPost("/api/bootstrap/code", async (BootstrapEmailRequest request, HttpContext context,
            ImportDbContext db, IWebHostEnvironment environment, CancellationToken ct) =>
        {
            if (!environment.IsDevelopment()) return Results.NotFound();
            var supplied = Encoding.UTF8.GetBytes(context.Request.Headers["X-Api-Key"].ToString());
            var configured = Encoding.UTF8.GetBytes(configuration["Operator:ApiKey"] ?? "");
            if (configured.Length == 0 || supplied.Length != configured.Length ||
                !CryptographicOperations.FixedTimeEquals(supplied, configured)) return Results.Unauthorized();
            if (string.IsNullOrWhiteSpace(request.Email)) return Results.BadRequest();
            var organization = await db.Organizations.AsNoTracking().SingleAsync(x => x.Id == TenantIds.Legacy, ct);
            if (organization.IsClaimed) return Results.Conflict(new { error = "Legacy organization is already claimed" });
            var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            db.Invitations.Add(new Invitation
            {
                OrganizationId = TenantIds.Legacy, NormalizedEmail = request.Email.Trim().ToUpperInvariant(),
                Role = "Owner", CodeHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))),
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30), CreatedByUserId = Guid.Empty
            });
            await db.SaveChangesAsync(ct);
            return Results.Created("/api/bootstrap/claim", new { code, expiresInMinutes = 30 });
        }).WithTags("Legacy migration").WithSummary("Development-only: issue a one-time legacy claim code");

        app.MapPost("/api/bootstrap/claim", async (BootstrapCodeRequest request, ClaimsPrincipal user,
            ImportDbContext db, CancellationToken ct) =>
        {
            if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
                string.IsNullOrWhiteSpace(request.Code)) return Results.BadRequest();
            var appUser = await db.Users.AsNoTracking().SingleAsync(x => x.Id == userId, ct);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.Code.Trim())));
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var invitation = await db.Invitations.AsNoTracking().SingleOrDefaultAsync(x => x.CodeHash == hash && x.OrganizationId == TenantIds.Legacy, ct);
            if (invitation is null || invitation.ExpiresAt <= DateTimeOffset.UtcNow ||
                invitation.NormalizedEmail != appUser.NormalizedEmail) return Results.BadRequest(new { error = "Invalid or expired claim code" });
            if (invitation.AcceptedAt is not null) return Results.Conflict(new { error = "Claim code already used" });
            var now = DateTimeOffset.UtcNow;
            var claimed = await db.Organizations.Where(x => x.Id == TenantIds.Legacy && !x.IsClaimed)
                .ExecuteUpdateAsync(x => x.SetProperty(o => o.IsClaimed, true)
                    .SetProperty(o => o.TrialStartedAt, now).SetProperty(o => o.TrialEndsAt, now.AddDays(30)), ct);
            if (claimed == 0) return Results.Conflict(new { error = "Legacy organization is already claimed" });
            await db.OrganizationSubscriptions.Where(x => x.OrganizationId == TenantIds.Legacy && x.PlanKey == "trial")
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.StartedAt, now).SetProperty(s => s.EndsAt, now.AddDays(30))
                    .SetProperty(s => s.Status, "TrialActive").SetProperty(s => s.UpdatedAt, now), ct);
            await db.Invitations.Where(x => x.Id == invitation.Id && x.AcceptedAt == null)
                .ExecuteUpdateAsync(x => x.SetProperty(i => i.AcceptedAt, now), ct);
            var operatorId = TenantIds.Legacy.ToString();
            await db.RealmConnections.Where(x => x.OrganizationId == TenantIds.Legacy && x.OperatorId == "admin")
                .ExecuteUpdateAsync(x => x.SetProperty(c => c.OperatorId, operatorId), ct);
            await db.ImportJobs.Where(x => x.OrganizationId == TenantIds.Legacy && x.OperatorId == "admin")
                .ExecuteUpdateAsync(x => x.SetProperty(j => j.OperatorId, operatorId), ct);
            await db.AuditEvents.Where(x => x.OrganizationId == TenantIds.Legacy && x.OperatorId == "admin")
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.OperatorId, operatorId), ct);
            await db.OAuthStates.Where(x => x.OrganizationId == TenantIds.Legacy && x.OperatorId == "admin")
                .ExecuteDeleteAsync(ct);
            db.Memberships.Add(new Membership { OrganizationId = TenantIds.Legacy, UserId = userId, Role = "Owner" });
            db.AuditEvents.Add(new AuditEvent { OrganizationId = TenantIds.Legacy, OperatorId = operatorId, Action = "LegacyOrganizationClaimed" });
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Results.Ok(new { organizationId = TenantIds.Legacy, trialEndsAt = now.AddDays(30) });
        }).RequireAuthorization().WithTags("Legacy migration").WithSummary("Claim legacy jobs and QBO companies once");
    }
}

public sealed record BootstrapEmailRequest(string? Email);
public sealed record BootstrapCodeRequest(string? Code);
