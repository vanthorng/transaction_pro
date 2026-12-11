using TransactionPro.Application;
using TransactionPro.Infrastructure;
using static TransactionPro.Infrastructure.BulkDeleteStore;

public sealed class BulkDeleteWorker(IServiceScopeFactory scopes, ILogger<BulkDeleteWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<BulkDeleteStore>();
                var job = await store.ClaimAsync(stoppingToken);
                if (job is null) await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                else await RunAsync(job, store, scope.ServiceProvider.GetRequiredService<IBulkDeleteGateway>(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Bulk delete worker cycle failed");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private static async Task RunAsync(BulkDeleteJob job, BulkDeleteStore store, IBulkDeleteGateway gateway, CancellationToken ct)
    {
        var rows = job.ReadCandidates();
        for (var i = 0; i < rows.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await store.CanExecuteAsync(job, ct))
            {
                for (var j = i; j < rows.Length; j++) rows[j] = WithOutcome(rows[j], "Skipped", "authorization_changed");
                await store.CheckpointAsync(job.Id, rows, true, ct);
                return;
            }

            var candidate = rows[i];
            var id = candidate.Row.Id;
            var issue = await RecheckAsync(job, candidate, gateway, ct);
            if (issue is not null) rows[i] = WithOutcome(candidate, "Skipped", issue);
            else
            {
                rows[i] = candidate with { Row = candidate.Row with { Status = "Deleting" } };
                if (!await store.CheckpointAsync(job.Id, rows, false, ct)) return;
                try
                {
                    await gateway.DeleteAsync(job.RealmId, job.Entity, id, candidate.SyncToken!, ct);
                    rows[i] = WithOutcome(candidate, "Deleted");
                }
                catch (QboRejectedException) { rows[i] = WithOutcome(candidate, "Rejected", "qbo_rejected"); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { rows[i] = WithOutcome(candidate, "NeedsReview", "delete_outcome_unknown"); }
            }
            if (!await store.CheckpointAsync(job.Id, rows, i == rows.Length - 1, ct)) return;
            if (i < rows.Length - 1) await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }
    }

    private static async Task<string?> RecheckAsync(BulkDeleteJob job, DeleteCandidate candidate, IBulkDeleteGateway gateway, CancellationToken ct)
    {
        try
        {
            var current = (await gateway.ReadAsync(job.RealmId, job.Entity, [candidate.Row.Id], ct)).SingleOrDefault(x => x.Id == candidate.Row.Id);
            return BulkDelete.EligibilityIssue(current) ?? (current!.SyncToken != candidate.SyncToken ? "changed_since_preview" : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return "qbo_read_failed"; }
    }
}
