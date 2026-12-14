using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static class ExportScheduleRoutes
{
    public static void MapExportScheduleRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/schedules").WithTags("Export schedules");
        group.MapPost("/", async (CreateExportScheduleRequest request, RequestTenant tenant,
            ImportDbContext db, CancellationToken ct) =>
        {
            if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
            if (!ExportSpec.TryCreate(request.Entity, request.Fields, out var spec) || !spec!.SupportsScheduling)
                return Results.BadRequest(new { error = "Unsupported scheduled export entity or fields" });
            if (request.Frequency is not ("OneTime" or "Daily" or "Weekly" or "Monthly"))
                return Results.BadRequest(new { error = "Frequency must be OneTime, Daily, Weekly, or Monthly" });
            if (request.LookbackDays is < 1 or > 365)
                return Results.BadRequest(new { error = "LookbackDays must be 1-365" });
            if (request.LookbackDays is not null && !spec!.SupportsTransactionDate)
                return Results.BadRequest(new { error = "LookbackDays requires an entity with transaction date filtering" });
            if (request.LookbackDays is not null && (request.From is not null || request.To is not null))
                return Results.BadRequest(new { error = "Use a fixed from/to range or LookbackDays" });
            if (!spec!.AcceptsDateRange(request.From, request.To))
                return Results.BadRequest(new { error = "Invalid date range for this entity" });
            TimeZoneInfo zone;
            try { zone = TimeZoneInfo.FindSystemTimeZoneById(request.TimeZoneId ?? ""); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            { return Results.BadRequest(new { error = "Unknown timezone" }); }
            var due = request.NextRunAt.ToUniversalTime();
            if (due < DateTimeOffset.UtcNow.AddMinutes(-5))
                return Results.BadRequest(new { error = "NextRunAt is too far in the past" });
            var local = TimeZoneInfo.ConvertTime(due, zone);
            var schedule = new ExportSchedule
            {
                OrganizationId = tenant.OrganizationId, RealmId = request.RealmId,
                CreatedByUserId = tenant.UserId,
                Entity = spec!.Entity, FieldsJson = JsonSerializer.Serialize(spec.Fields),
                Frequency = request.Frequency, TimeZoneId = zone.Id,
                DayOfMonth = local.Day, LookbackDays = request.LookbackDays, From = request.From, To = request.To,
                NextRunAt = due
            };
            db.ExportSchedules.Add(schedule);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/schedules/{schedule.Id}", new
            {
                schedule.Id, schedule.NextRunAt, schedule.Frequency, schedule.From, schedule.To, schedule.LookbackDays
            });
        }).WithSummary("Create a one-time or recurring QBO export schedule")
            .WithDescription("Use inclusive from/to dates or LookbackDays for Invoice, Bill, SalesReceipt, CreditMemo, Estimate, and PurchaseOrder exports.");
        group.MapGet("/", async (RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            var schedules = await db.ExportSchedules.AsNoTracking().Where(x => x.OrganizationId == tenant.OrganizationId)
                .OrderBy(x => x.NextRunAt).ToListAsync(ct);
            if (tenant.UserId is not null && !tenant.CanManageCompanies)
            {
                var grants = await db.CompanyGrants.Where(x => x.OrganizationId == tenant.OrganizationId && x.UserId == tenant.UserId)
                    .Select(x => x.RealmId).ToListAsync(ct);
                schedules = schedules.Where(x => grants.Contains(x.RealmId)).ToList();
            }
            return Results.Ok(schedules.Select(x => new
            {
                x.Id, x.RealmId, x.Entity, x.Frequency, x.TimeZoneId, x.NextRunAt, x.Active, x.LastError, x.From, x.To, x.LookbackDays
            }));
        }).WithSummary("List schedules for accessible QBO companies");
        group.MapGet("/{scheduleId:guid}/runs", ListRunsAsync)
            .WithSummary("List runs and available CSV downloads for an export schedule");
        group.MapPatch("/{scheduleId:guid}", async (Guid scheduleId, SetScheduleActiveRequest request,
            RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            var schedule = await db.ExportSchedules.SingleOrDefaultAsync(x => x.Id == scheduleId && x.OrganizationId == tenant.OrganizationId, ct);
            if (schedule is null || !await tenant.CanUseCompanyAsync(db, schedule.RealmId, ct)) return Results.NotFound();
            if (request.Active && !await tenant.CanStartWorkAsync(db, ct)) return Results.Json(new { error = "trial_expired" }, statusCode: 403);
            if (request.Active && schedule.Frequency == "OneTime" &&
                (schedule.NextRunAt < DateTimeOffset.UtcNow.AddMinutes(-5) || await db.ExportJobs.AnyAsync(x => x.ScheduleId == scheduleId, ct)))
                return Results.BadRequest(new { error = "One-time schedule is already past or has run; create a new schedule" });
            schedule.Active = request.Active;
            schedule.LastError = null;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { schedule.Id, schedule.Active, schedule.NextRunAt });
        }).WithSummary("Pause or resume an export schedule");
    }
    private static async Task<IResult> ListRunsAsync(Guid scheduleId, int? limit, DateTimeOffset? before,
        RequestTenant tenant, ImportDbContext db, CancellationToken ct)
    {
        var schedule = await db.ExportSchedules.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == scheduleId && x.OrganizationId == tenant.OrganizationId, ct);
        if (schedule is null || !await tenant.CanViewCompanyAsync(db, schedule.RealmId, ct)) return Results.NotFound();
        var pageSize = limit ?? 25;
        if (pageSize is < 1 or > 100) return Results.BadRequest(new { error = "limit must be between 1 and 100" });

        var now = DateTimeOffset.UtcNow;
        var until = before?.ToUniversalTime();
        var jobs = await db.ExportJobs.AsNoTracking()
            .Where(x => x.ScheduleId == scheduleId && x.OrganizationId == tenant.OrganizationId &&
                x.RealmId == schedule.RealmId && x.ScheduledAt != null && (until == null || x.ScheduledAt < until))
            .OrderByDescending(x => x.ScheduledAt).Take(pageSize + 1)
            .Select(x => new
            {
                JobId = x.Id, x.Entity, x.ScheduledAt, x.From, x.To, x.Status, x.Error, x.CreatedAt, x.ClaimedAt,
                x.CompletedAt, x.ExpiresAt, CanDownload = x.Status == "Completed" && x.CsvData != null && x.ExpiresAt > now
            }).ToListAsync(ct);
        return Results.Ok(new
        {
            runs = jobs.Take(pageSize).Select(x => new
            {
                x.JobId, x.Entity, x.ScheduledAt, x.From, x.To, x.Status, x.Error, x.CreatedAt, x.ClaimedAt, x.CompletedAt, x.ExpiresAt,
                jobUrl = $"/api/exports/{x.JobId}",
                downloadUrl = x.CanDownload ? $"/api/exports/{x.JobId}/download" : null
            }),
            nextBefore = jobs.Count > pageSize ? jobs[pageSize - 1].ScheduledAt : null
        });
    }
}

public sealed record CreateExportScheduleRequest(string RealmId, string Entity, string[]? Fields,
    string Frequency, string TimeZoneId, DateTimeOffset NextRunAt, int? LookbackDays = null, DateOnly? From = null, DateOnly? To = null);
public sealed record SetScheduleActiveRequest(bool Active);
