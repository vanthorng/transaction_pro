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
        var deletion = BulkAction.IsDelete(job.Entity);
        var delete = deletion ? services.GetRequiredService<IBulkDeleteGateway>() : null;
        var deactivate = deletion ? null : services.GetRequiredService<IBulkDeactivationGateway>();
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
            var issue = await RecheckAsync(job, candidate, delete, deactivate, ct);
            if (issue == "already_inactive")
                rows[i] = WithOutcome(candidate with { Row = candidate.Row with { Active = false } }, "Skipped", issue);
            else if (issue is not null) rows[i] = WithOutcome(candidate, "Skipped", issue);
            else if (job.ScheduledAt is not null && !await store.CanExecuteAsync(job, ct))
            {
                await SkipUnauthorizedAsync(job.Id, rows, i, store, ct);
                return;
            }
            else
            {
                rows[i] = candidate with { Row = candidate.Row with { Status = deletion ? "Deleting" : "Deactivating" } };
                if (!await store.CheckpointAsync(job.Id, rows, false, ct)) return;
                try
                {
                    if (delete is not null)
                    {
                        await delete.DeleteAsync(job.RealmId, job.Entity, id, candidate.SyncToken!, ct);
                        rows[i] = WithOutcome(candidate, "Deleted");
                    }
                    else
                    {
                        await deactivate!.DeactivateAsync(job.RealmId, job.Entity, id, candidate.SyncToken!, ct);
                        rows[i] = WithOutcome(candidate with { Row = candidate.Row with { Active = false } }, "Deactivated");
                    }
                }
                catch (QboRejectedException) { rows[i] = WithOutcome(candidate, "Rejected", "qbo_rejected"); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { rows[i] = WithOutcome(candidate, "NeedsReview", deletion ? "delete_outcome_unknown" : "deactivation_outcome_unknown"); }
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
        IBulkDeactivationGateway? deactivate, CancellationToken ct)
    {
        try
        {
            var id = candidate.Row.Id;
            if (delete is not null)
            {
                var current = (await delete.ReadAsync(job.RealmId, job.Entity, [id], ct)).SingleOrDefault(x => x.Id == id);
                return BulkDelete.EligibilityIssue(current) ?? CheckVersion(current!.SyncToken, candidate);
            }
            var record = (await deactivate!.ReadAsync(job.RealmId, job.Entity, [id], ct)).SingleOrDefault(x => x.Id == id);
            return BulkDeactivation.EligibilityIssue(record) ?? CheckVersion(record!.SyncToken, candidate);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return "qbo_read_failed"; }
    }

    private static string? CheckVersion(string syncToken, BulkCandidate candidate) =>
        syncToken == candidate.SyncToken ? null : "changed_since_preview";
}
