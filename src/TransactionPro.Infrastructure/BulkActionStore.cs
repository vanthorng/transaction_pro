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
    public DateTimeOffset? ClaimedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public required string CandidatesJson { get; init; }

    public BulkCandidate[] ReadCandidates() => JsonSerializer.Deserialize<BulkCandidate[]>(CandidatesJson)!;
}

public sealed class BulkActionStore(ImportDbContext db)
{
    public async Task<BulkActionJob> SavePreviewAsync(Guid orgId, Guid userId, string realmId, BulkEntity entity,
        BulkCandidate[] candidates, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var job = new BulkActionJob { OrganizationId = orgId, UserId = userId, RealmId = realmId, Entity = entity,
            CreatedAt = now, ExpiresAt = now.AddMinutes(15), CandidatesJson = JsonSerializer.Serialize(candidates) };
        db.BulkActionJobs.Add(job);
        await db.SaveChangesAsync(ct);
        return job;
    }

    public Task<BulkActionJob?> FindAsync(Guid orgId, Guid id, CancellationToken ct) =>
        db.BulkActionJobs.AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == orgId && x.Id == id, ct);

    public async Task<bool> ConfirmAsync(BulkActionJob job, BulkCandidate[] selected, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var json = JsonSerializer.Serialize(selected.Select(x => x with { Row = x.Row with { Status = "Pending" } }).ToArray());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var count = await db.BulkActionJobs.Where(x => x.Id == job.Id && x.Status == "Preview" && x.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Queued").SetProperty(x => x.ConfirmedAt, now)
                .SetProperty(x => x.CandidatesJson, json), ct);
        if (count == 0) return false;
        db.AuditEvents.Add(new AuditEvent { OrganizationId = job.OrganizationId, RealmId = job.RealmId,
            OperatorId = job.UserId.ToString(), Action = BulkAction.IsDelete(job.Entity) ? "BulkDeleteConfirmed" : "BulkDeactivationConfirmed",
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
            .Where(x => (x.Status == "Queued" && x.ExpiresAt <= now) || (x.Status == "Running" && x.ClaimedAt <= stale))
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
            var status = expired.Status == "Queued" ? "Expired" : "Interrupted";
            await db.BulkActionJobs.Where(x => x.Id == expired.Id && x.Status == expired.Status && x.CandidatesJson == expired.CandidatesJson)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status).SetProperty(x => x.CompletedAt, now)
                    .SetProperty(x => x.CandidatesJson, JsonSerializer.Serialize(rows, (JsonSerializerOptions?)null)), ct);
        }
        await db.BulkActionJobs.Where(x => x.Status == "Preview" && x.ExpiresAt <= now.AddDays(-1)).ExecuteDeleteAsync(ct);

        var next = await db.BulkActionJobs.AsNoTracking().Where(x => x.Status == "Queued" && x.ExpiresAt > now)
            .OrderBy(x => x.ConfirmedAt).FirstOrDefaultAsync(ct);
        if (next is null) return null;
        var claimed = await db.BulkActionJobs.Where(x => x.Id == next.Id && x.Status == "Queued" && x.ExpiresAt > now)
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
