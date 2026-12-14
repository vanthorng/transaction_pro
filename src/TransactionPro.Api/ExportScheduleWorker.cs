using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public sealed class ExportScheduleWorker(IServiceScopeFactory scopes, ILogger<ExportScheduleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextSignInCleanup = DateTimeOffset.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
                var now = DateTimeOffset.UtcNow;
                if (now >= nextSignInCleanup)
                {
                    await db.IntuitSignInStates.Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(stoppingToken);
                    await db.IntuitHandoffs.Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(stoppingToken);
                    nextSignInCleanup = now.AddMinutes(15);
                }
                var worked = await QueueDueAsync(db, stoppingToken);
                worked |= await RunQueuedAsync(db, scope.ServiceProvider.GetRequiredService<ExportWorkflow>(), stoppingToken);
                var cutoff = DateTimeOffset.UtcNow.AddMinutes(-30);
                await db.ExportJobs.Where(x => x.Status == "Running" &&
                    (x.ClaimedAt < cutoff || (x.ClaimedAt == null && x.CreatedAt < cutoff)))
                    .ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Failed")
                        .SetProperty(j => j.Error, "worker_interrupted")
                        .SetProperty(j => j.CompletedAt, DateTimeOffset.UtcNow), stoppingToken);
                await db.ExportJobs.Where(x => x.CsvData != null && x.ExpiresAt <= DateTimeOffset.UtcNow)
                    .ExecuteUpdateAsync(x => x.SetProperty(j => j.CsvData, (string?)null), stoppingToken);
                await db.ExportJobs.Where(x => x.CreatedAt < DateTimeOffset.UtcNow.AddDays(-90))
                    .ExecuteDeleteAsync(stoppingToken);
                await Task.Delay(worked ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError("Export schedule worker cycle failed with {ErrorType}", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }

    private static async Task<bool> QueueDueAsync(ImportDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var schedule = await db.ExportSchedules.AsNoTracking().Where(x => x.Active && x.NextRunAt <= now)
            .OrderBy(x => x.NextRunAt).FirstOrDefaultAsync(ct);
        if (schedule is null) return false;
        var entitled = await HasAccessAsync(db, schedule.OrganizationId, ct);
        var connected = await db.RealmConnections.AnyAsync(x => x.RealmId == schedule.RealmId && x.OrganizationId == schedule.OrganizationId && x.IsConnected, ct);
        var memberAllowed = schedule.CreatedByUserId is null || await db.Memberships.AnyAsync(x =>
            x.OrganizationId == schedule.OrganizationId && x.UserId == schedule.CreatedByUserId &&
            (x.Role == "Owner" || x.Role == "Admin" || db.CompanyGrants.Any(g =>
                g.OrganizationId == x.OrganizationId && g.UserId == x.UserId && g.RealmId == schedule.RealmId)), ct);
        var blocked = !entitled ? "trial_expired" : !connected ? "company_disconnected" : !memberAllowed ? "company_access_removed" : null;
        var next = blocked is null
            ? ExportScheduleTime.Next(schedule.NextRunAt, schedule.Frequency, schedule.TimeZoneId, schedule.DayOfMonth)
            : null;
        while (next <= now) next = ExportScheduleTime.Next(next.Value, schedule.Frequency, schedule.TimeZoneId, schedule.DayOfMonth);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.ExportSchedules.Where(x => x.Id == schedule.Id && x.Active && x.NextRunAt == schedule.NextRunAt)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.Active, next != null)
                .SetProperty(s => s.NextRunAt, next ?? schedule.NextRunAt).SetProperty(s => s.LastError, blocked), ct);
        if (changed == 0) { await transaction.RollbackAsync(ct); return true; }
        if (await db.ExportJobs.AnyAsync(x => x.ScheduleId == schedule.Id && x.ScheduledAt == schedule.NextRunAt, ct))
        {
            await transaction.CommitAsync(ct);
            return true;
        }

        var from = schedule.From;
        var to = schedule.To;
        if (schedule.LookbackDays is int days &&
            ExportSpec.TryCreate(schedule.Entity, null, out var scheduledSpec) && scheduledSpec!.SupportsTransactionDate)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(schedule.TimeZoneId);
            to = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(schedule.NextRunAt, zone).DateTime);
            from = to.Value.AddDays(-days);
        }
        db.ExportJobs.Add(new ExportJob
        {
            OrganizationId = schedule.OrganizationId, RealmId = schedule.RealmId,
            Entity = schedule.Entity, FieldsJson = schedule.FieldsJson,
            From = from, To = to, Status = blocked is null ? "Queued" : "Blocked", Error = blocked,
            CompletedAt = blocked is null ? null : now, ScheduleId = schedule.Id, ScheduledAt = schedule.NextRunAt
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static async Task<bool> RunQueuedAsync(ImportDbContext db, ExportWorkflow workflow, CancellationToken ct)
    {
        var job = await db.ExportJobs.AsNoTracking().Where(x => x.Status == "Queued").OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(ct);
        if (job is null) return false;
        var claimed = await db.ExportJobs.Where(x => x.Id == job.Id && x.Status == "Queued")
            .ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Running").SetProperty(j => j.ClaimedAt, DateTimeOffset.UtcNow), ct);
        if (claimed == 0) return true;
        var connected = await db.RealmConnections.AnyAsync(x => x.RealmId == job.RealmId && x.OrganizationId == job.OrganizationId && x.IsConnected, ct);
        if (!connected) { await FailQueuedAsync(db, job.Id, "company_disconnected", ct); return true; }
        if (!await HasAccessAsync(db, job.OrganizationId, ct))
        {
            await FailQueuedAsync(db, job.Id, "trial_expired", ct);
            return true;
        }
        if (job.ScheduleId is Guid scheduleId)
        {
            var schedule = await db.ExportSchedules.AsNoTracking().SingleOrDefaultAsync(x => x.Id == scheduleId && x.OrganizationId == job.OrganizationId, ct);
            if (schedule is null) { await FailQueuedAsync(db, job.Id, "schedule_not_found", ct); return true; }
            if (schedule.CreatedByUserId is Guid userId)
            {
                var allowed = await db.Memberships.AnyAsync(x => x.OrganizationId == job.OrganizationId && x.UserId == userId &&
                    (x.Role == "Owner" || x.Role == "Admin" || db.CompanyGrants.Any(g =>
                        g.OrganizationId == job.OrganizationId && g.UserId == userId && g.RealmId == job.RealmId)), ct);
                if (!allowed) { await FailQueuedAsync(db, job.Id, "company_access_removed", ct); return true; }
            }
        }
        var fields = JsonSerializer.Deserialize<string[]>(job.FieldsJson) ?? [];
        if (!ExportSpec.TryCreate(job.Entity, fields, out var spec) || !spec!.AcceptsDateRange(job.From, job.To))
        {
            await FailQueuedAsync(db, job.Id, "Invalid export fields or date range", ct);
            return true;
        }
        await workflow.RunExistingAsync(job.Id, new ExportCommand(job.OrganizationId, job.RealmId, spec!, job.From, job.To, job.ScheduleId), ct);
        return true;
    }

    private static async Task<bool> HasAccessAsync(ImportDbContext db, Guid organizationId, CancellationToken ct) =>
        await SubscriptionStore.ActiveTrials(db, DateTimeOffset.UtcNow).AnyAsync(x => x.OrganizationId == organizationId, ct) ||
        organizationId == TenantIds.Legacy && await db.Organizations.AnyAsync(x => x.Id == organizationId && !x.IsClaimed, ct);

    private static Task FailQueuedAsync(ImportDbContext db, Guid id, string reason, CancellationToken ct) =>
        db.ExportJobs.Where(x => x.Id == id && x.Status == "Running")
            .ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Failed")
                .SetProperty(j => j.Error, reason).SetProperty(j => j.CompletedAt, DateTimeOffset.UtcNow), ct);
}
