using Microsoft.EntityFrameworkCore;
using Npgsql;
using TransactionPro.Application;

namespace TransactionPro.Infrastructure;

public sealed class SubscriptionException(string code) : Exception(code)
{
    public string Code => Message;
}

public sealed class SubscriptionStore(ImportDbContext db)
{
    public static IQueryable<OrganizationSubscription> ActiveTrials(ImportDbContext db, DateTimeOffset now) =>
        db.OrganizationSubscriptions.Where(x => x.PlanKey == "trial" && x.StartedAt <= now && x.EndsAt > now);

    public async Task<OrganizationSubscription> StartTrialAsync(Guid organizationId, Guid ownerUserId,
        string intuitSubject, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockOrganizationAsync(organizationId, ct);
        if (!await IsOwnerAsync(organizationId, ownerUserId, ct)) throw new SubscriptionException("forbidden");
        if (!await db.UserLogins.AnyAsync(x => x.UserId == ownerUserId && x.LoginProvider == "Intuit" &&
            x.ProviderKey == intuitSubject, ct)) throw new SubscriptionException("intuit_link_required");
        var current = await db.OrganizationSubscriptions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.OrganizationId == organizationId && x.PlanKey == "trial", ct);
        if (current is not null) return current;
        if (await db.TrialClaims.AnyAsync(x => x.ProviderSubject == intuitSubject, ct) ||
            await db.Memberships.AnyAsync(m => m.UserId == ownerUserId && m.Role == "Owner" &&
                db.OrganizationSubscriptions.Any(s => s.OrganizationId == m.OrganizationId && s.PlanKey == "trial"), ct))
            throw new SubscriptionException("trial_already_used");

        var now = DateTimeOffset.UtcNow;
        var subscription = new OrganizationSubscription { OrganizationId = organizationId, PlanKey = "trial", Interval = "Trial",
            Status = "TrialActive", StartedAt = now, EndsAt = now.AddDays(30), CreatedAt = now, UpdatedAt = now,
            CreatedByUserId = ownerUserId };
        var organization = await db.Organizations.SingleAsync(x => x.Id == organizationId, ct);
        organization.TrialStartedAt = now;
        organization.TrialEndsAt = now.AddDays(30);
        db.OrganizationSubscriptions.Add(subscription);
        db.TrialClaims.Add(new TrialClaim { ProviderSubject = intuitSubject, OrganizationId = organizationId, UserId = ownerUserId });
        Audit(organizationId, ownerUserId, "TrialStarted");
        try
        {
            await db.SaveChangesAsync(ct);
            await db.Entry(subscription).ReloadAsync(ct);
            await tx.CommitAsync(ct);
            return subscription;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            throw new SubscriptionException("trial_already_used");
        }
    }

    public async Task<OrganizationSubscription> SelectPaidAsync(Guid organizationId, Guid ownerUserId,
        string planKey, string interval, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockOrganizationAsync(organizationId, ct);
        if (!await IsOwnerAsync(organizationId, ownerUserId, ct)) throw new SubscriptionException("forbidden");
        if (!PlanCatalog.IsPaidSelection(planKey, interval)) throw new SubscriptionException("invalid_plan");
        var pending = await db.OrganizationSubscriptions.SingleOrDefaultAsync(
            x => x.OrganizationId == organizationId && x.Status == "PendingBilling", ct);
        if (pending?.PlanKey == planKey && pending.Interval == interval) return pending;
        if (pending is null)
        {
            pending = new OrganizationSubscription { OrganizationId = organizationId, CreatedByUserId = ownerUserId,
                CreatedAt = DateTimeOffset.UtcNow };
            db.OrganizationSubscriptions.Add(pending);
        }
        pending.PlanKey = planKey;
        pending.Interval = interval;
        pending.Status = "PendingBilling";
        pending.UpdatedAt = DateTimeOffset.UtcNow;
        Audit(organizationId, ownerUserId, "PaidPlanSelected");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return pending;
    }

    public async Task WithdrawPendingAsync(Guid organizationId, Guid ownerUserId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockOrganizationAsync(organizationId, ct);
        if (!await IsOwnerAsync(organizationId, ownerUserId, ct)) throw new SubscriptionException("forbidden");
        var changed = await db.OrganizationSubscriptions.Where(x => x.OrganizationId == organizationId && x.Status == "PendingBilling")
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.Status, "Withdrawn")
                .SetProperty(s => s.UpdatedAt, DateTimeOffset.UtcNow), ct);
        if (changed > 0)
        {
            Audit(organizationId, ownerUserId, "PaidPlanWithdrawn");
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    public Task<List<OrganizationSubscription>> ListAsync(Guid organizationId, CancellationToken ct) =>
        db.OrganizationSubscriptions.AsNoTracking().Where(x => x.OrganizationId == organizationId)
            .OrderByDescending(x => x.CreatedAt).ToListAsync(ct);

    public async Task<EntitlementSnapshot> GetEntitlementsAsync(Guid organizationId, CancellationToken ct)
    {
        var trial = await db.OrganizationSubscriptions.AsNoTracking().SingleOrDefaultAsync(
            x => x.OrganizationId == organizationId && x.PlanKey == "trial", ct);
        var count = await db.RealmConnections.CountAsync(x => x.OrganizationId == organizationId && x.IsConnected, ct);
        var now = DateTimeOffset.UtcNow;
        var active = trial?.StartedAt <= now && trial.EndsAt > now;
        var status = trial is null ? "NotStarted" : active ? "TrialActive" : "TrialExpired";
        var remaining = active ? Math.Max(0, (int)Math.Ceiling((trial!.EndsAt!.Value - now).TotalDays)) : 0;
        return new EntitlementSnapshot(status, active, count, PlanCatalog.TrialCompanyLimit, null, trial?.EndsAt, remaining);
    }

    private Task<bool> IsOwnerAsync(Guid organizationId, Guid userId, CancellationToken ct) =>
        db.Memberships.AnyAsync(x => x.OrganizationId == organizationId && x.UserId == userId && x.Role == "Owner", ct);

    public Task LockOrganizationAsync(Guid id, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM "Organizations" WHERE "Id" = {id} FOR UPDATE""", ct);

    private void Audit(Guid org, Guid actor, string action) =>
        db.AuditEvents.Add(new AuditEvent { OrganizationId = org, OperatorId = actor.ToString(), Action = action });
}
