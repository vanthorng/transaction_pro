using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;

namespace TransactionPro.Infrastructure;

public sealed class BulkActionJob
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid OrganizationId { get; init; }
    public Guid UserId { get; init; }
    public required string RealmId { get; init; }
    public BulkEntity Entity { get; init; }
    public string Status { get; init; } = "Preview";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }
    public DateTimeOffset? ScheduledAt { get; init; }
    public DateTimeOffset? ClaimedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public required string CandidatesJson { get; init; }

    public BulkCandidate[] ReadCandidates() => JsonSerializer.Deserialize<BulkCandidate[]>(CandidatesJson)!;
}

public sealed class BulkActionStore(ImportDbContext db)
{
    public async Task<BulkActionJob> SavePreviewAsync(Guid orgId, Guid userId, string realmId, BulkEntity entity,
        BulkCandidate[] candidates, CancellationToken ct, DateTimeOffset? scheduledAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddMinutes(15);
        if (scheduledAt is { } due && due < expires) expires = due;
        var job = new BulkActionJob { OrganizationId = orgId, UserId = userId, RealmId = realmId, Entity = entity,
            CreatedAt = now, ExpiresAt = expires, ScheduledAt = scheduledAt, CandidatesJson = JsonSerializer.Serialize(candidates) };
        db.BulkActionJobs.Add(job);
        await db.SaveChangesAsync(ct);
        return job;
    }

    public Task<BulkActionJob?> FindAsync(Guid orgId, Guid id, CancellationToken ct) =>
        db.BulkActionJobs.AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == orgId && x.Id == id, ct);

    public async Task<bool> ConfirmAsync(BulkActionJob job, BulkCandidate[] selected, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var scheduled = job.ScheduledAt is not null;
        var deletion = BulkAction.IsDelete(job.Entity);
        var expires = job.ScheduledAt?.AddMinutes(15) ?? job.ExpiresAt;
        var json = JsonSerializer.Serialize(selected.Select(x => x with { Row = x.Row with { Status = "Pending" } }).ToArray());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var count = await db.BulkActionJobs.Where(x => x.Id == job.Id && x.Status == "Preview" && x.ExpiresAt > now &&
                (x.ScheduledAt == null || x.ScheduledAt > now))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, scheduled ? "Scheduled" : "Queued").SetProperty(x => x.ConfirmedAt, now)
                .SetProperty(x => x.ExpiresAt, expires)
                .SetProperty(x => x.CandidatesJson, json), ct);
        if (count == 0) return false;
        db.AuditEvents.Add(new AuditEvent { OrganizationId = job.OrganizationId, RealmId = job.RealmId,
            OperatorId = job.UserId.ToString(), Action = (scheduled, deletion) switch
            {
                (true, true) => "ScheduledBulkDeleteConfirmed",
                (true, false) => "ScheduledBulkDeactivationConfirmed",
                (false, true) => "BulkDeleteConfirmed",
                _ => "BulkDeactivationConfirmed"
            },
            JobId = job.Id, At = now });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<bool> CancelScheduledAsync(BulkActionJob job, Guid userId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = job.ReadCandidates().Select(x => WithOutcome(x, "Skipped", "cancelled")).ToArray();
        var json = JsonSerializer.Serialize(rows);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.BulkActionJobs.Where(x => x.Id == job.Id && x.ScheduledAt != null && x.Status == "Scheduled" && x.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Cancelled").SetProperty(x => x.CompletedAt, now)
                .SetProperty(x => x.CandidatesJson, json), ct);
        if (changed != 1) return false;
        db.AuditEvents.Add(new AuditEvent { OrganizationId = job.OrganizationId, RealmId = job.RealmId,
            OperatorId = userId.ToString(), Action = BulkAction.IsDelete(job.Entity) ? "ScheduledBulkDeleteCancelled" : "ScheduledBulkDeactivationCancelled",
            JobId = job.Id, At = now });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<BulkActionJob?> ClaimAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var stale = now.AddMinutes(-15);
        var staleJobs = await db.BulkActionJobs.AsNoTracking()
            .Where(x => ((x.Status == "Queued" || x.Status == "Scheduled") && x.ExpiresAt <= now) ||
                (x.Status == "Running" && x.ClaimedAt <= stale))
            .OrderBy(x => x.CreatedAt).Take(25).ToListAsync(ct);
        foreach (var expired in staleJobs)
        {
            var rows = expired.ReadCandidates().Select(x => x.Row.Status switch
            {
                "Deleting" => WithOutcome(x, "NeedsReview", "delete_outcome_unknown"),
                "Deactivating" => WithOutcome(x, "NeedsReview", "deactivation_outcome_unknown"),
                "Pending" => WithOutcome(x, "Skipped", "execution_expired"),
                _ => x
            }).ToArray();
            var status = expired.Status == "Running" ? "Interrupted" : "Expired";
            await db.BulkActionJobs.Where(x => x.Id == expired.Id && x.Status == expired.Status && x.CandidatesJson == expired.CandidatesJson)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status).SetProperty(x => x.CompletedAt, now)
                    .SetProperty(x => x.CandidatesJson, JsonSerializer.Serialize(rows, (JsonSerializerOptions?)null)), ct);
        }
        await db.BulkActionJobs.Where(x => x.Status == "Preview" && x.ExpiresAt <= now.AddDays(-1)).ExecuteDeleteAsync(ct);

        now = DateTimeOffset.UtcNow;
        var ready = db.BulkActionJobs.Where(x => x.ExpiresAt > now &&
            (x.Status == "Queued" || (x.Status == "Scheduled" && x.ScheduledAt <= now)));
        var next = await ready.AsNoTracking()
            .OrderBy(x => x.ConfirmedAt).FirstOrDefaultAsync(ct);
        if (next is null) return null;
        now = DateTimeOffset.UtcNow;
        var claimed = await ready.Where(x => x.Id == next.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Running").SetProperty(x => x.ClaimedAt, now), ct);
        return claimed == 1 ? next : null;
    }

    public async Task<bool> CheckpointAsync(Guid id, BulkCandidate[] rows, bool complete, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var stale = now.AddMinutes(-15);
        var json = JsonSerializer.Serialize(rows);
        var count = await db.BulkActionJobs.Where(x => x.Id == id && x.Status == "Running" && x.ClaimedAt > stale)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CandidatesJson, json)
                .SetProperty(x => x.Status, complete ? "Completed" : "Running")
                .SetProperty(x => x.CompletedAt, complete ? now : (DateTimeOffset?)null), ct);
        return count == 1;
    }

    public async Task<bool> CanExecuteAsync(BulkActionJob job, CancellationToken ct) =>
        await db.Memberships.AnyAsync(x => x.OrganizationId == job.OrganizationId && x.UserId == job.UserId &&
            (x.Role == "Owner" || x.Role == "Admin"), ct) &&
        await db.RealmConnections.AnyAsync(x => x.OrganizationId == job.OrganizationId && x.RealmId == job.RealmId && x.IsConnected, ct) &&
        await SubscriptionStore.ActiveTrials(db, DateTimeOffset.UtcNow).AnyAsync(x => x.OrganizationId == job.OrganizationId, ct);

    public static BulkCandidate WithOutcome(BulkCandidate candidate, string status, string? code = null) =>
        candidate with { Row = candidate.Row with { Status = status, Code = code }, SyncToken = null };
}
