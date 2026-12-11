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
            if (!ExportSpec.TryCreate(request.Entity, request.Fields, out var spec))
                return Results.BadRequest(new { error = "Unsupported export entity or fields" });
            if (request.Frequency is not ("OneTime" or "Daily" or "Weekly" or "Monthly"))
                return Results.BadRequest(new { error = "Frequency must be OneTime, Daily, Weekly, or Monthly" });
            if (request.LookbackDays is < 1 or > 365)
                return Results.BadRequest(new { error = "LookbackDays must be 1-365" });
            if (request.LookbackDays is not null && !spec!.SupportsTransactionDate)
                return Results.BadRequest(new { error = "LookbackDays requires an entity with transaction date filtering" });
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
                DayOfMonth = local.Day, LookbackDays = request.LookbackDays,
                NextRunAt = due
            };
            db.ExportSchedules.Add(schedule);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/schedules/{schedule.Id}", new { schedule.Id, schedule.NextRunAt, schedule.Frequency });
        }).WithSummary("Create a one-time or recurring QBO export schedule");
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
            return Results.Ok(schedules.Select(x => new { x.Id, x.RealmId, x.Entity, x.Frequency, x.TimeZoneId, x.NextRunAt, x.Active, x.LastError }));
        }).WithSummary("List schedules for accessible QBO companies");
        group.MapPatch("/{scheduleId:guid}", async (Guid scheduleId, SetScheduleActiveRequest request,
            RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            var schedule = await db.ExportSchedules.SingleOrDefaultAsync(x => x.Id == scheduleId && x.OrganizationId == tenant.OrganizationId, ct);
            if (schedule is null || !await tenant.CanUseCompanyAsync(db, schedule.RealmId, ct)) return Results.NotFound();
            if (request.Active && !await tenant.CanStartWorkAsync(db, ct)) return Results.Json(new { error = "trial_expired" }, statusCode: 403);
            if (request.Active && schedule.Frequency == "OneTime" && schedule.NextRunAt < DateTimeOffset.UtcNow.AddMinutes(-5))
                return Results.BadRequest(new { error = "One-time schedule is already past; create a new schedule" });
            schedule.Active = request.Active;
            schedule.LastError = null;
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { schedule.Id, schedule.Active, schedule.NextRunAt });
        }).WithSummary("Pause or resume an export schedule");
    }
}

public sealed record CreateExportScheduleRequest(string RealmId, string Entity, string[]? Fields,
    string Frequency, string TimeZoneId, DateTimeOffset NextRunAt, int? LookbackDays);
public sealed record SetScheduleActiveRequest(bool Active);
