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
    public bool IsReactivation { get; init; }
    public bool IsUpdate { get; init; }
    public string Status { get; init; } = "Preview";
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? ConfirmedAt { get; init; }
    public DateTimeOffset? ScheduledAt { get; init; }
    public DateTimeOffset? ClaimedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public required string CandidatesJson { get; init; }

    public BulkCandidate[] ReadCandidates() => JsonSerializer.Deserialize<BulkCandidate[]>(CandidatesJson)!;

    public BulkOperation GetOperation() => IsUpdate ? BulkOperation.Update : IsReactivation ? BulkOperation.Reactivate
        : BulkAction.IsDelete(Entity) ? BulkOperation.Delete : BulkOperation.Deactivate;

    public string DisplayStatus() => DisplayStatus(Status);

    public static string DisplayStatus(string status) => status switch
    {
        BulkActionStore.TransactionUpdatePreview or BulkActionStore.TransactionDeletePreview or BulkActionStore.SalesUpdatePreview or BulkActionStore.SalesDeletePreview or BulkActionStore.OrderDeletePreview or BulkActionStore.PaymentDeletePreview or BulkActionStore.OrderUpdatePreview or BulkActionStore.PaymentUpdatePreview or BulkActionStore.UpdatePreview or BulkActionStore.ReactivationPreview => "Preview",
        BulkActionStore.TransactionUpdateQueued or BulkActionStore.TransactionDeleteQueued or BulkActionStore.SalesUpdateQueued or BulkActionStore.SalesDeleteQueued or BulkActionStore.OrderDeleteQueued or BulkActionStore.PaymentDeleteQueued or BulkActionStore.OrderUpdateQueued or BulkActionStore.PaymentUpdateQueued or BulkActionStore.UpdateQueued or BulkActionStore.ReactivationQueued => "Queued",
        BulkActionStore.TransactionUpdateScheduled or BulkActionStore.TransactionDeleteScheduled or BulkActionStore.SalesUpdateScheduled or BulkActionStore.SalesDeleteScheduled or BulkActionStore.OrderDeleteScheduled or BulkActionStore.PaymentDeleteScheduled or BulkActionStore.OrderUpdateScheduled or BulkActionStore.PaymentUpdateScheduled or BulkActionStore.UpdateScheduled or BulkActionStore.ReactivationScheduled => "Scheduled",
        BulkActionStore.TransactionUpdateRunning or BulkActionStore.TransactionDeleteRunning or BulkActionStore.SalesUpdateRunning or BulkActionStore.SalesDeleteRunning or BulkActionStore.OrderDeleteRunning or BulkActionStore.PaymentDeleteRunning or BulkActionStore.OrderUpdateRunning or BulkActionStore.PaymentUpdateRunning or BulkActionStore.UpdateRunning or BulkActionStore.ReactivationRunning => "Running",
        _ => status
    };
}

public sealed class BulkActionStore(ImportDbContext db)
{
    // Operation-specific states keep older workers from claiming a newer operation.
    public const string TransactionDeletePreview = "TransactionDeletePreview";
    public const string TransactionDeleteQueued = "TransactionDeleteQueued";
    public const string TransactionDeleteScheduled = "TransactionDeleteScheduled";
    public const string TransactionDeleteRunning = "TransactionDeleteRunning";
    public const string OrderDeletePreview = "OrderDeletePreview";
    public const string OrderDeleteQueued = "OrderDeleteQueued";
    public const string OrderDeleteScheduled = "OrderDeleteScheduled";
    public const string OrderDeleteRunning = "OrderDeleteRunning";
    public const string PaymentDeletePreview = "PaymentDeletePreview";
    public const string PaymentDeleteQueued = "PaymentDeleteQueued";
    public const string PaymentDeleteScheduled = "PaymentDeleteScheduled";
    public const string PaymentDeleteRunning = "PaymentDeleteRunning";
    public const string SalesDeletePreview = "SalesDeletePreview";
    public const string SalesDeleteQueued = "SalesDeleteQueued";
    public const string SalesDeleteScheduled = "SalesDeleteScheduled";
    public const string SalesDeleteRunning = "SalesDeleteRunning";
    public const string SalesUpdatePreview = "SalesUpdatePreview";
    public const string SalesUpdateQueued = "SalesUpdateQueued";
    public const string SalesUpdateScheduled = "SalesUpdateScheduled";
    public const string SalesUpdateRunning = "SalesUpdateRunning";
    public const string OrderUpdatePreview = "OrderUpdatePreview";
    public const string OrderUpdateQueued = "OrderUpdateQueued";
    public const string OrderUpdateScheduled = "OrderUpdateScheduled";
    public const string OrderUpdateRunning = "OrderUpdateRunning";
    public const string PaymentUpdatePreview = "PaymentUpdatePreview";
    public const string PaymentUpdateQueued = "PaymentUpdateQueued";
    public const string PaymentUpdateScheduled = "PaymentUpdateScheduled";
    public const string PaymentUpdateRunning = "PaymentUpdateRunning";
    public const string TransactionUpdatePreview = "TransactionUpdatePreview";
    public const string TransactionUpdateQueued = "TransactionUpdateQueued";
    public const string TransactionUpdateScheduled = "TransactionUpdateScheduled";
    public const string TransactionUpdateRunning = "TransactionUpdateRunning";
    public const string UpdatePreview = "UpdatePreview";
    public const string UpdateQueued = "UpdateQueued";
    public const string UpdateScheduled = "UpdateScheduled";
    public const string UpdateRunning = "UpdateRunning";
    public const string ReactivationPreview = "ReactivationPreview";
    public const string ReactivationQueued = "ReactivationQueued";
    public const string ReactivationScheduled = "ReactivationScheduled";
    public const string ReactivationRunning = "ReactivationRunning";

    public async Task<BulkActionJob> SavePreviewAsync(Guid orgId, Guid userId, string realmId, BulkEntity entity,
        BulkCandidate[] candidates, CancellationToken ct, DateTimeOffset? scheduledAt = null, bool reactivation = false, bool update = false)
    {
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddMinutes(15);
        if (scheduledAt is { } due && due < expires) expires = due;
        var job = new BulkActionJob { OrganizationId = orgId, UserId = userId, RealmId = realmId, Entity = entity,
            IsReactivation = reactivation, IsUpdate = update,
            Status = PreviewStatus(update, reactivation, entity),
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
        var previewStatus = PreviewStatus(job.IsUpdate, job.IsReactivation, job.Entity);
        var nextStatus = (job.GetOperation(), scheduled) switch
        {
            (BulkOperation.Update, true) when BulkAction.IsSalesDocument(job.Entity) => SalesUpdateScheduled,
            (BulkOperation.Update, true) when BulkAction.IsOrderDocument(job.Entity) => OrderUpdateScheduled,
            (BulkOperation.Update, true) when BulkAction.IsPayment(job.Entity) => PaymentUpdateScheduled,
            (BulkOperation.Update, true) when BulkAction.IsRefundCreditOrTransfer(job.Entity) => TransactionUpdateScheduled,
            (BulkOperation.Update, true) => UpdateScheduled,
            (BulkOperation.Update, false) when BulkAction.IsSalesDocument(job.Entity) => SalesUpdateQueued,
            (BulkOperation.Update, false) when BulkAction.IsOrderDocument(job.Entity) => OrderUpdateQueued,
            (BulkOperation.Update, false) when BulkAction.IsPayment(job.Entity) => PaymentUpdateQueued,
            (BulkOperation.Update, false) when BulkAction.IsRefundCreditOrTransfer(job.Entity) => TransactionUpdateQueued,
            (BulkOperation.Update, false) => UpdateQueued,
            (BulkOperation.Reactivate, true) => ReactivationScheduled,
            (BulkOperation.Reactivate, false) => ReactivationQueued,
            (BulkOperation.Delete, true) when BulkAction.IsSalesDocument(job.Entity) => SalesDeleteScheduled,
            (BulkOperation.Delete, true) when BulkAction.IsOrderDocument(job.Entity) => OrderDeleteScheduled,
            (BulkOperation.Delete, true) when BulkAction.IsPayment(job.Entity) => PaymentDeleteScheduled,
            (BulkOperation.Delete, true) when BulkAction.IsRefundCreditOrTransfer(job.Entity) => TransactionDeleteScheduled,
            (BulkOperation.Delete, false) when BulkAction.IsOrderDocument(job.Entity) => OrderDeleteQueued,
            (BulkOperation.Delete, false) when BulkAction.IsPayment(job.Entity) => PaymentDeleteQueued,
            (BulkOperation.Delete, false) when BulkAction.IsSalesDocument(job.Entity) => SalesDeleteQueued,
            (BulkOperation.Delete, false) when BulkAction.IsRefundCreditOrTransfer(job.Entity) => TransactionDeleteQueued,
            (_, true) => "Scheduled",
            _ => "Queued"
        };
        var expires = job.ScheduledAt?.AddMinutes(15) ?? job.ExpiresAt;
        var json = JsonSerializer.Serialize(selected.Select(x => x with { Row = x.Row with { Status = "Pending" } }).ToArray());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var count = await db.BulkActionJobs.Where(x => x.Id == job.Id && x.Status == previewStatus && x.ExpiresAt > now &&
                (x.ScheduledAt == null || x.ScheduledAt > now))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, nextStatus).SetProperty(x => x.ConfirmedAt, now)
                .SetProperty(x => x.ExpiresAt, expires)
                .SetProperty(x => x.CandidatesJson, json), ct);
        if (count == 0) return false;
        db.AuditEvents.Add(new AuditEvent { OrganizationId = job.OrganizationId, RealmId = job.RealmId,
            OperatorId = job.UserId.ToString(), Action = (scheduled, job.GetOperation()) switch
            {
                (true, BulkOperation.Reactivate) => "ScheduledBulkReactivationConfirmed",
                (false, BulkOperation.Reactivate) => "BulkReactivationConfirmed",
                (true, BulkOperation.Delete) => "ScheduledBulkDeleteConfirmed",
                (true, BulkOperation.Deactivate) => "ScheduledBulkDeactivationConfirmed",
                (false, BulkOperation.Delete) => "BulkDeleteConfirmed",
                (true, BulkOperation.Update) => "ScheduledBulkUpdateConfirmed",
                (false, BulkOperation.Update) => "BulkUpdateConfirmed",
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
        var scheduledStatus = job.GetOperation() switch
        {
            BulkOperation.Update when BulkAction.IsSalesDocument(job.Entity) => SalesUpdateScheduled,
            BulkOperation.Update when BulkAction.IsOrderDocument(job.Entity) => OrderUpdateScheduled,
            BulkOperation.Update when BulkAction.IsPayment(job.Entity) => PaymentUpdateScheduled,
            BulkOperation.Update when BulkAction.IsRefundCreditOrTransfer(job.Entity) => TransactionUpdateScheduled,
            BulkOperation.Update => UpdateScheduled,
            BulkOperation.Reactivate => ReactivationScheduled,
            BulkOperation.Delete when BulkAction.IsSalesDocument(job.Entity) => SalesDeleteScheduled,
            BulkOperation.Delete when BulkAction.IsOrderDocument(job.Entity) => OrderDeleteScheduled,
            BulkOperation.Delete when BulkAction.IsPayment(job.Entity) => PaymentDeleteScheduled,
            BulkOperation.Delete when BulkAction.IsRefundCreditOrTransfer(job.Entity) => TransactionDeleteScheduled,
            _ => "Scheduled"
        };
        var rows = job.ReadCandidates().Select(x => WithOutcome(x, "Skipped", "cancelled")).ToArray();
        var json = JsonSerializer.Serialize(rows);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.BulkActionJobs.Where(x => x.Id == job.Id && x.ScheduledAt != null && x.Status == scheduledStatus && x.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Cancelled").SetProperty(x => x.CompletedAt, now)
                .SetProperty(x => x.CandidatesJson, json), ct);
        if (changed != 1) return false;
        db.AuditEvents.Add(new AuditEvent { OrganizationId = job.OrganizationId, RealmId = job.RealmId,
            OperatorId = userId.ToString(), Action = job.GetOperation() switch
            {
                BulkOperation.Delete => "ScheduledBulkDeleteCancelled",
                BulkOperation.Reactivate => "ScheduledBulkReactivationCancelled",
                BulkOperation.Update => "ScheduledBulkUpdateCancelled",
                _ => "ScheduledBulkDeactivationCancelled"
            },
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
            .Where(x => ((x.Status == "Queued" || x.Status == "Scheduled" || x.Status == ReactivationQueued ||
                          x.Status == ReactivationScheduled || x.Status == UpdateQueued || x.Status == UpdateScheduled ||
                          x.Status == SalesUpdateQueued || x.Status == SalesUpdateScheduled ||
                          x.Status == OrderUpdateQueued || x.Status == OrderUpdateScheduled || x.Status == PaymentUpdateQueued || x.Status == PaymentUpdateScheduled ||
                          x.Status == TransactionUpdateQueued || x.Status == TransactionUpdateScheduled ||
                          x.Status == TransactionDeleteQueued || x.Status == TransactionDeleteScheduled ||
                          x.Status == SalesDeleteQueued || x.Status == SalesDeleteScheduled ||
                          x.Status == OrderDeleteQueued || x.Status == OrderDeleteScheduled || x.Status == PaymentDeleteQueued || x.Status == PaymentDeleteScheduled) && x.ExpiresAt <= now) ||
                ((x.Status == "Running" || x.Status == TransactionUpdateRunning || x.Status == TransactionDeleteRunning || x.Status == ReactivationRunning || x.Status == UpdateRunning || x.Status == SalesUpdateRunning || x.Status == SalesDeleteRunning || x.Status == OrderDeleteRunning || x.Status == OrderUpdateRunning || x.Status == PaymentDeleteRunning || x.Status == PaymentUpdateRunning) && x.ClaimedAt <= stale))
            .OrderBy(x => x.CreatedAt).Take(25).ToListAsync(ct);
        foreach (var expired in staleJobs)
        {
            var rows = expired.ReadCandidates().Select(x => x.Row.Status switch
            {
                "Deleting" => WithOutcome(x, "NeedsReview", "delete_outcome_unknown"),
                "Deactivating" => WithOutcome(x, "NeedsReview", "deactivation_outcome_unknown"),
                "Reactivating" => WithOutcome(x, "NeedsReview", "reactivation_outcome_unknown"),
                "Updating" => WithOutcome(x, "NeedsReview", "update_outcome_unknown"),
                "Pending" => WithOutcome(x, "Skipped", "execution_expired"),
                _ => x
            }).ToArray();
            var status = expired.DisplayStatus() == "Running" ? "Interrupted" : "Expired";
            await db.BulkActionJobs.Where(x => x.Id == expired.Id && x.Status == expired.Status && x.CandidatesJson == expired.CandidatesJson)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status).SetProperty(x => x.CompletedAt, now)
                    .SetProperty(x => x.CandidatesJson, JsonSerializer.Serialize(rows, (JsonSerializerOptions?)null)), ct);
        }
        await db.BulkActionJobs.Where(x => (x.Status == "Preview" || x.Status == TransactionUpdatePreview || x.Status == TransactionDeletePreview || x.Status == ReactivationPreview || x.Status == UpdatePreview || x.Status == SalesUpdatePreview || x.Status == SalesDeletePreview || x.Status == OrderDeletePreview || x.Status == OrderUpdatePreview || x.Status == PaymentDeletePreview || x.Status == PaymentUpdatePreview) && x.ExpiresAt <= now.AddDays(-1)).ExecuteDeleteAsync(ct);

        now = DateTimeOffset.UtcNow;
        var ready = db.BulkActionJobs.Where(x => x.ExpiresAt > now).Where(x =>
            (x.IsUpdate && (((x.Status == UpdateQueued || x.Status == SalesUpdateQueued || x.Status == OrderUpdateQueued || x.Status == PaymentUpdateQueued || x.Status == TransactionUpdateQueued) && x.ScheduledAt == null) ||
                            ((x.Status == UpdateScheduled || x.Status == SalesUpdateScheduled || x.Status == OrderUpdateScheduled || x.Status == PaymentUpdateScheduled ||
                              x.Status == TransactionUpdateScheduled) && x.ScheduledAt <= now))) ||
            (x.IsReactivation && ((x.Status == ReactivationQueued && x.ScheduledAt == null) ||
                                  (x.Status == ReactivationScheduled && x.ScheduledAt <= now))) ||
            (!x.IsUpdate && !x.IsReactivation &&
                (x.Status == "Queued" || (x.Status == "Scheduled" && x.ScheduledAt <= now) ||
                 ((x.Status == TransactionDeleteQueued || x.Status == SalesDeleteQueued || x.Status == OrderDeleteQueued || x.Status == PaymentDeleteQueued) && x.ScheduledAt == null) ||
                 ((x.Status == TransactionDeleteScheduled || x.Status == SalesDeleteScheduled || x.Status == OrderDeleteScheduled ||
                   x.Status == PaymentDeleteScheduled) && x.ScheduledAt <= now))));
        var next = await ready.AsNoTracking()
            .OrderBy(x => x.ConfirmedAt).FirstOrDefaultAsync(ct);
        if (next is null) return null;
        now = DateTimeOffset.UtcNow;
        var runningStatus = next.Status switch
        {
            SalesDeleteQueued or SalesDeleteScheduled => SalesDeleteRunning,
            OrderDeleteQueued or OrderDeleteScheduled => OrderDeleteRunning,
            PaymentDeleteQueued or PaymentDeleteScheduled => PaymentDeleteRunning,
            TransactionDeleteQueued or TransactionDeleteScheduled => TransactionDeleteRunning,
            SalesUpdateQueued or SalesUpdateScheduled => SalesUpdateRunning,
            OrderUpdateQueued or OrderUpdateScheduled => OrderUpdateRunning,
            PaymentUpdateQueued or PaymentUpdateScheduled => PaymentUpdateRunning,
            TransactionUpdateQueued or TransactionUpdateScheduled => TransactionUpdateRunning,
            UpdateQueued or UpdateScheduled => UpdateRunning,
            ReactivationQueued or ReactivationScheduled => ReactivationRunning,
            _ => "Running"
        };
        var claimed = await ready.Where(x => x.Id == next.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, runningStatus)
                .SetProperty(x => x.ClaimedAt, now), ct);
        return claimed == 1 ? next : null;
    }

    public async Task<bool> CheckpointAsync(Guid id, BulkCandidate[] rows, bool complete, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var stale = now.AddMinutes(-15);
        var json = JsonSerializer.Serialize(rows);
        var count = await db.BulkActionJobs.Where(x => x.Id == id && (x.Status == "Running" || x.Status == TransactionUpdateRunning || x.Status == TransactionDeleteRunning || x.Status == ReactivationRunning || x.Status == UpdateRunning || x.Status == SalesUpdateRunning || x.Status == SalesDeleteRunning || x.Status == OrderDeleteRunning || x.Status == OrderUpdateRunning || x.Status == PaymentDeleteRunning || x.Status == PaymentUpdateRunning) && x.ClaimedAt > stale)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CandidatesJson, json)
                .SetProperty(x => x.Status, x => complete ? "Completed" : x.Status)
                .SetProperty(x => x.CompletedAt, complete ? now : (DateTimeOffset?)null), ct);
        return count == 1;
    }

    public async Task<bool> CanExecuteAsync(BulkActionJob job, CancellationToken ct) =>
        await db.Memberships.AnyAsync(x => x.OrganizationId == job.OrganizationId && x.UserId == job.UserId &&
            (x.Role == "Owner" || x.Role == "Admin"), ct) &&
        await db.RealmConnections.AnyAsync(x => x.OrganizationId == job.OrganizationId && x.RealmId == job.RealmId && x.IsConnected, ct) &&
        await SubscriptionStore.ActiveTrials(db, DateTimeOffset.UtcNow).AnyAsync(x => x.OrganizationId == job.OrganizationId, ct);

    private static string PreviewStatus(bool update, bool reactivation, BulkEntity entity)
    {
        var sales = BulkAction.IsSalesDocument(entity);
        if (update)
        {
            if (BulkAction.IsRefundCreditOrTransfer(entity)) return TransactionUpdatePreview;
            if (BulkAction.IsOrderDocument(entity)) return OrderUpdatePreview;
            if (BulkAction.IsPayment(entity)) return PaymentUpdatePreview;
            return sales ? SalesUpdatePreview : UpdatePreview;
        }
        if (reactivation) return ReactivationPreview;
        if (BulkAction.IsRefundCreditOrTransfer(entity)) return TransactionDeletePreview;
        if (BulkAction.IsOrderDocument(entity)) return OrderDeletePreview;
        if (BulkAction.IsPayment(entity)) return PaymentDeletePreview;
        return sales ? SalesDeletePreview : "Preview";
    }

    public static BulkCandidate WithOutcome(BulkCandidate candidate, string status, string? code = null) =>
        candidate with { Row = candidate.Row with { Status = status, Code = code }, SyncToken = null };
}
