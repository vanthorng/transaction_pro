using TransactionPro.Application;
using TransactionPro.Infrastructure;
using static TransactionPro.Infrastructure.BulkActionStore;

public sealed class BulkActionWorker(IServiceScopeFactory scopes, ILogger<BulkActionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<BulkActionStore>();
                var job = await store.ClaimAsync(stoppingToken);
                if (job is null) await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                else await RunAsync(job, store, scope.ServiceProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Bulk action worker cycle failed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private static async Task RunAsync(BulkActionJob job, BulkActionStore store, IServiceProvider services, CancellationToken ct)
    {
        var operation = job.GetOperation();
        var delete = operation == BulkOperation.Delete ? services.GetRequiredService<IBulkDeleteGateway>() : null;
        var deactivate = operation == BulkOperation.Deactivate ? services.GetRequiredService<IBulkDeactivationGateway>() : null;
        var reactivate = operation == BulkOperation.Reactivate ? services.GetRequiredService<IBulkReactivationGateway>() : null;
        var update = operation == BulkOperation.Update ? services.GetRequiredService<IBulkUpdateGateway>() : null;
        var (working, complete, unknown) = operation switch
        {
            BulkOperation.Delete => ("Deleting", "Deleted", "delete_outcome_unknown"),
            BulkOperation.Deactivate => ("Deactivating", "Deactivated", "deactivation_outcome_unknown"),
            BulkOperation.Update => ("Updating", "Updated", "update_outcome_unknown"),
            _ => ("Reactivating", "Reactivated", "reactivation_outcome_unknown")
        };
        var rows = job.ReadCandidates();
        for (var i = 0; i < rows.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await store.CanExecuteAsync(job, ct))
            {
                await SkipUnauthorizedAsync(job.Id, rows, i, store, ct);
                return;
            }

            var candidate = rows[i];
            var id = candidate.Row.Id;
            var issue = await RecheckAsync(job, candidate, delete, deactivate, reactivate, update, ct);
            if (issue is "already_inactive" or "already_active")
                rows[i] = WithOutcome(candidate with { Row = candidate.Row with { Active = issue == "already_active" } }, "Skipped", issue);
            else if (issue is not null) rows[i] = WithOutcome(candidate, "Skipped", issue);
            else if ((job.ScheduledAt is not null || reactivate is not null || update is not null ||
                BulkAction.IsSalesDocument(job.Entity) || BulkAction.IsOrderDocument(job.Entity) ||
                BulkAction.IsPayment(job.Entity) || BulkAction.IsRefundCreditOrTransfer(job.Entity)) && !await store.CanExecuteAsync(job, ct))
            {
                await SkipUnauthorizedAsync(job.Id, rows, i, store, ct);
                return;
            }
            else
            {
                rows[i] = candidate with { Row = candidate.Row with { Status = working } };
                if (!await store.CheckpointAsync(job.Id, rows, false, ct)) return;
                try
                {
                    if (delete is not null) await delete.DeleteAsync(job.RealmId, job.Entity, id, candidate.SyncToken!, ct);
                    else if (deactivate is not null) await deactivate.DeactivateAsync(job.RealmId, job.Entity, id, candidate.SyncToken!, ct);
                    else if (reactivate is not null) await reactivate.ReactivateAsync(job.RealmId, job.Entity, id, candidate.SyncToken!, ct);
                    else await update!.UpdateAsync(job.RealmId, job.Entity, id, candidate.SyncToken!, candidate.Row.Changes!, ct);
                    var outcome = deactivate is not null || reactivate is not null
                        ? candidate with { Row = candidate.Row with { Active = reactivate is not null } }
                        : candidate;
                    rows[i] = WithOutcome(outcome, complete);
                }
                catch (QboRejectedException) { rows[i] = WithOutcome(candidate, "Rejected", "qbo_rejected"); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { rows[i] = WithOutcome(candidate, "NeedsReview", unknown); }
            }
            if (!await store.CheckpointAsync(job.Id, rows, i == rows.Length - 1, ct)) return;
            if (i < rows.Length - 1) await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private static Task<bool> SkipUnauthorizedAsync(Guid jobId, BulkCandidate[] rows, int start, BulkActionStore store, CancellationToken ct)
    {
        for (var i = start; i < rows.Length; i++) rows[i] = WithOutcome(rows[i], "Skipped", "authorization_changed");
        return store.CheckpointAsync(jobId, rows, true, ct);
    }

    private static async Task<string?> RecheckAsync(BulkActionJob job, BulkCandidate candidate, IBulkDeleteGateway? delete,
        IBulkDeactivationGateway? deactivate, IBulkReactivationGateway? reactivate, IBulkUpdateGateway? update, CancellationToken ct)
    {
        try
        {
            var id = candidate.Row.Id;
            if (delete is not null)
            {
                var current = (await delete.ReadAsync(job.RealmId, job.Entity, [id], ct)).SingleOrDefault(x => x.Id == id);
                return BulkDelete.Recheck(job.Entity, candidate, current);
            }
            if (deactivate is not null)
            {
                var current = (await deactivate.ReadAsync(job.RealmId, job.Entity, [id], ct)).SingleOrDefault(x => x.Id == id);
                return BulkDeactivation.EligibilityIssue(current) ?? CheckVersion(current!.SyncToken, candidate);
            }
            if (update is not null)
            {
                if (candidate.Row.Changes is null) return "missing_preview_changes";
                var current = (await update.ReadAsync(job.RealmId, job.Entity, [id], ct)).SingleOrDefault(x => x.Id == id);
                return BulkUpdate.EligibilityIssue(job.Entity, current) ?? CheckVersion(current!.SyncToken, candidate);
            }
            var record = (await reactivate!.ReadAsync(job.RealmId, job.Entity, [id], ct)).SingleOrDefault(x => x.Id == id);
            return BulkReactivation.EligibilityIssue(record) ?? CheckVersion(record!.SyncToken, candidate);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return "qbo_read_failed"; }
    }

    private static string? CheckVersion(string syncToken, BulkCandidate candidate) =>
        syncToken == candidate.SyncToken ? null : "changed_since_preview";
}
