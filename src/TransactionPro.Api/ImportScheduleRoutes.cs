using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static class ImportScheduleRoutes
{
    public static void MapImportScheduleRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/import-schedules").RequireAuthorization().WithTags("Import schedules");
        group.MapPost("/", CreateAsync).WithSummary("Schedule recurring or one-time imports with a saved mapping")
            .WithDescription("Supports Invoice, Bill, SalesReceipt, CreditMemo, Estimate, PurchaseOrder, Payment, BillPayment, Customer, Vendor, Item, and Account. Create a matching preset via POST /api/mappings, then upload a source file.");
        group.MapPut("/{scheduleId:guid}/source", UploadAsync).Accepts<ScheduledImportSource>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(ImportScheduleMapping.MaxBytes + 64 * 1024))
            .WithSummary("Upload or replace the file for the next occurrence");
        group.MapDelete("/{scheduleId:guid}/source", async (Guid scheduleId, ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            var schedule = await FindAsync(db, tenant, scheduleId, ct);
            if (schedule is null || !await tenant.CanViewCompanyAsync(db, schedule.RealmId, ct)) return Results.NotFound();
            await db.ImportSchedules.Where(x => x.Id == scheduleId && x.OrganizationId == tenant.OrganizationId)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.SourceBytes, (byte[]?)null).SetProperty(s => s.SourceName, (string?)null)
                    .SetProperty(s => s.SourceSheet, (string?)null).SetProperty(s => s.SourceUploadedAt, (DateTimeOffset?)null), ct);
            return Results.NoContent();
        }).WithSummary("Remove the pending source file");

        group.MapGet("/", async (RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            var allowed = VisibleSchedules(db, tenant);
            var schedules = await Metadata(allowed.OrderBy(x => x.NextRunAt)).ToListAsync(ct);
            return Results.Ok(schedules);
        }).WithSummary("List import schedules for accessible companies");
        group.MapGet("/{scheduleId:guid}", async (Guid scheduleId, RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            var schedule = await Metadata(VisibleSchedules(db, tenant).Where(x => x.Id == scheduleId)).SingleOrDefaultAsync(ct);
            return schedule is null ? Results.NotFound() : Results.Ok(schedule);
        }).WithSummary("Get import schedule and pending file metadata");
        group.MapPatch("/{scheduleId:guid}", async (Guid scheduleId, SetScheduleActiveRequest request, RequestTenant tenant,
            ImportDbContext db, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            var schedule = await FindAsync(db, tenant, scheduleId, ct);
            if (schedule is null || !await tenant.CanViewCompanyAsync(db, schedule.RealmId, ct)) return Results.NotFound();
            if (request.Active)
            {
                if (!await tenant.CanStartWorkAsync(db, ct)) return Results.Json(new { error = "trial_expired" }, statusCode: 403);
                if (await ImportScheduleAccess.BlockReasonAsync(db, schedule, ct) is { } blocked)
                    return Results.Conflict(new { error = blocked });
                if (schedule.Frequency == "OneTime" && (schedule.NextRunAt <= DateTimeOffset.UtcNow ||
                    await db.ImportScheduleRuns.AnyAsync(x => x.ScheduleId == scheduleId, ct)))
                    return Results.Conflict(new { error = "one_time_schedule_already_due" });
            }
            var updated = await db.ImportSchedules.Where(x => x.Id == scheduleId && x.NextRunAt == schedule.NextRunAt && x.Active == schedule.Active)
                .ExecuteUpdateAsync(x => x.SetProperty(s => s.Active, request.Active), ct);
            return updated == 1 ? Results.Ok(new { Id = scheduleId, request.Active }) : Results.Conflict(new { error = "schedule_changed" });
        }).WithSummary("Pause or resume future import occurrences");

        group.MapGet("/{scheduleId:guid}/runs", async (Guid scheduleId, DateTimeOffset? before, int? limit,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        {
            var schedule = await FindAsync(db, tenant, scheduleId, ct);
            if (schedule is null) return Results.NotFound();
            var pageSize = limit ?? 25;
            if (pageSize is < 1 or > 100) return Results.BadRequest(new { error = "limit must be between 1 and 100" });
            var until = before?.ToUniversalTime();
            var query = db.ImportScheduleRuns.Where(x => x.ScheduleId == scheduleId && (until == null || x.ScheduledAt < until))
                .OrderByDescending(x => x.ScheduledAt).Take(pageSize + 1);
            var runs = await History(query, includeValidation: false).ToListAsync(ct);
            var page = runs.Take(pageSize).ToArray();
            return Results.Ok(new { runs = page.Select(x => DescribeRun(x, schedule.RealmId)), nextBefore = runs.Count > pageSize ? page[^1].ScheduledAt : (DateTimeOffset?)null });
        }).WithSummary("List import schedule run history");
        group.MapGet("/{scheduleId:guid}/runs/{runId:guid}", async (Guid scheduleId, Guid runId, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) =>
        {
            var schedule = await FindAsync(db, tenant, scheduleId, ct);
            if (schedule is null) return Results.NotFound();
            var run = await History(db.ImportScheduleRuns.Where(x => x.ScheduleId == scheduleId && x.Id == runId), includeValidation: true).SingleOrDefaultAsync(ct);
            return run is null ? Results.NotFound() : Results.Ok(DescribeRun(run, schedule.RealmId));
        }).WithSummary("Get a run with validation details and its import job links");
    }

    private static async Task<IResult> CreateAsync(CreateImportScheduleRequest request, RequestTenant tenant, ImportDbContext db, CancellationToken ct)
    {
        if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
        if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
        var entity = ImportScheduleMapping.NormalizeEntity(request.Entity);
        if (entity is null || request.Name?.Trim() is not { Length: > 0 and <= 120 } name ||
            request.Frequency is not ("OneTime" or "Daily" or "Weekly" or "Monthly"))
            return Results.BadRequest(new { error = "Provide a schedule name, Invoice, Bill, SalesReceipt, CreditMemo, Estimate, PurchaseOrder, Payment, BillPayment, Customer, Vendor, Item, or Account, and OneTime, Daily, Weekly, or Monthly" });
        var preset = await db.MappingPresets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.PresetId &&
            x.OrganizationId == tenant.OrganizationId && x.RealmId == request.RealmId && x.Entity == entity, ct);
        if (preset is null) return Results.NotFound(new { error = "mapping_preset_not_found" });
        if (ImportScheduleMapping.RequiresRegion(entity) && preset.Region is not ("US" or "NonUS"))
            return Results.BadRequest(new { error = "Mapping region must be US or NonUS" });
        var due = request.NextRunAt.ToUniversalTime();
        if (due <= DateTimeOffset.UtcNow) return Results.BadRequest(new { error = "NextRunAt must be in the future" });
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(request.TimeZoneId ?? "");
            var day = TimeZoneInfo.ConvertTime(due, zone).Day;
            _ = ExportScheduleTime.Next(due, request.Frequency, zone.Id, day);
            var mapping = ImportScheduleMapping.Parse(entity, preset.FieldsJson);
            var schedule = new ImportSchedule
            {
                OrganizationId = tenant.OrganizationId, CreatedByUserId = userId, Name = name, RealmId = request.RealmId,
                Entity = entity, Region = preset.Region, PresetId = preset.Id, MappingJson = JsonSerializer.Serialize(mapping),
                Frequency = request.Frequency, TimeZoneId = zone.Id, DayOfMonth = day, NextRunAt = due
            };
            db.ImportSchedules.Add(schedule);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/import-schedules/{schedule.Id}", new { schedule.Id, schedule.NextRunAt });
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentOutOfRangeException)
        { return Results.BadRequest(new { error = "Invalid timezone or schedule date" }); }
        catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (JsonException) { return Results.BadRequest(new { error = "Invalid saved mapping" }); }
    }

    private static async Task<IResult> UploadAsync(Guid scheduleId, HttpRequest request, RequestTenant tenant,
        ImportDbContext db, ITabularReader reader, CancellationToken ct)
    {
        if (!tenant.CanManageCompanies) return Results.Forbid();
        var schedule = await FindAsync(db, tenant, scheduleId, ct);
        if (schedule is null || !await tenant.CanUseCompanyAsync(db, schedule.RealmId, ct)) return Results.NotFound();
        if (schedule.Frequency == "OneTime" && (schedule.NextRunAt <= DateTimeOffset.UtcNow ||
            await db.ImportScheduleRuns.AnyAsync(x => x.ScheduleId == scheduleId, ct)))
            return Results.Conflict(new { error = "one_time_schedule_already_due" });
        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart form data" });
        try
        {
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (form.Files.Count != 1 || file is null || file.Length is <= 0 or > ImportScheduleMapping.MaxBytes)
                return Results.BadRequest(new { error = "Provide one CSV or XLSX file up to 10 MB" });
            var fileName = Path.GetFileName(file.FileName.Replace('\\', '/'));
            var sheet = form["sheetName"].ToString().Trim();
            if (fileName.Length is 0 or > 240 || sheet.Length > 31)
                return Results.BadRequest(new { error = "Invalid file name or worksheet name" });
            using var fileData = new MemoryStream((int)file.Length);
            await file.CopyToAsync(fileData, ct);
            fileData.Position = 0;
            var sheetName = sheet.Length == 0 ? null : sheet;
            var document = reader.Read(fileData, fileName, sheetName, ImportScheduleMapping.RowLimit(schedule.Entity));
            ImportScheduleMapping.ValidateDocument(schedule.Entity, document, ImportScheduleMapping.Parse(schedule.Entity, schedule.MappingJson));
            var uploadedAt = DateTimeOffset.UtcNow;
            var bytes = fileData.ToArray();
            var updated = await db.ImportSchedules.Where(x => x.Id == scheduleId && x.OrganizationId == tenant.OrganizationId &&
                x.NextRunAt == schedule.NextRunAt && x.Active == schedule.Active &&
                (x.Frequency != "OneTime" || x.NextRunAt > uploadedAt)).ExecuteUpdateAsync(x => x
                    .SetProperty(s => s.SourceName, fileName).SetProperty(s => s.SourceSheet, sheetName)
                    .SetProperty(s => s.SourceBytes, bytes).SetProperty(s => s.SourceUploadedAt, uploadedAt), ct);
            return updated == 1 ? Results.Ok(new { fileName, sheetName, uploadedAt, schedule.NextRunAt })
                : Results.Conflict(new { error = "schedule_changed" });
        }
        catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Exception ex) when (ex is Microsoft.VisualBasic.FileIO.MalformedLineException or System.Xml.XmlException
            or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException or JsonException)
        { return Results.BadRequest(new { error = "Invalid import file or saved mapping" }); }
    }

    private static IQueryable<ImportSchedule> VisibleSchedules(ImportDbContext db, RequestTenant tenant) => db.ImportSchedules.AsNoTracking()
        .Where(x => x.OrganizationId == tenant.OrganizationId && (tenant.CanManageCompanies || db.CompanyGrants.Any(g =>
            g.OrganizationId == tenant.OrganizationId && g.UserId == tenant.UserId && g.RealmId == x.RealmId)));

    private static Task<ImportSchedule?> FindAsync(ImportDbContext db, RequestTenant tenant, Guid id, CancellationToken ct) =>
        VisibleSchedules(db, tenant).Where(x => x.Id == id).Select(x => new ImportSchedule
        {
            Id = x.Id, OrganizationId = x.OrganizationId, CreatedByUserId = x.CreatedByUserId, RealmId = x.RealmId,
            NextRunAt = x.NextRunAt, Active = x.Active, Frequency = x.Frequency, Entity = x.Entity, MappingJson = x.MappingJson
        }).SingleOrDefaultAsync(ct);

    private static IQueryable<ImportScheduleMetadata> Metadata(IQueryable<ImportSchedule> query) => query.Select(x =>
        new ImportScheduleMetadata(x.Id, x.Name, x.RealmId, x.Entity, x.Region, x.PresetId, x.Frequency, x.TimeZoneId,
            x.NextRunAt, x.Active, x.SourceName, x.SourceSheet, x.SourceUploadedAt));

    private static IQueryable<ImportRunMetadata> History(IQueryable<ImportScheduleRun> query, bool includeValidation) => query.Select(x =>
        new ImportRunMetadata(x.Id, x.ScheduledAt, x.StartedAt, x.CompletedAt, x.Status, x.Error, x.SourceName, x.SourceSheet,
            x.ImportJobId, includeValidation ? x.ValidationJson : null,
            x.ImportJob!.Attempts.Count(a => a.State == "Succeeded"), x.ImportJob!.Attempts.Count(a => a.State == "Failed"),
            x.ImportJob!.Attempts.Count(a => a.State == "NeedsReview")));

    private static object DescribeRun(ImportRunMetadata run, string realmId) => new
    {
        run.Id, run.ScheduledAt, run.StartedAt, run.CompletedAt, run.Status, run.Error, run.SourceName, run.SourceSheet, run.ImportJobId,
        jobUrl = run.ImportJobId is Guid jobId ? $"/api/imports/{jobId}?realmId={Uri.EscapeDataString(realmId)}" : null,
        resultsUrl = run.ImportJobId is Guid id ? $"/api/imports/{id}/results.csv?realmId={Uri.EscapeDataString(realmId)}" : null,
        run.Succeeded, run.Failed, run.NeedsReview,
        validation = run.ValidationJson is null ? null : JsonSerializer.Deserialize<ScheduledValidationIssue[]>(run.ValidationJson)
    };

    private sealed record ImportScheduleMetadata(Guid Id, string Name, string RealmId, string Entity, string Region, Guid PresetId,
        string Frequency, string TimeZoneId, DateTimeOffset NextRunAt, bool Active, string? SourceName, string? SourceSheet, DateTimeOffset? SourceUploadedAt);
    private sealed record ImportRunMetadata(Guid Id, DateTimeOffset ScheduledAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt,
        string Status, string? Error, string? SourceName, string? SourceSheet, Guid? ImportJobId, string? ValidationJson,
        int Succeeded, int Failed, int NeedsReview);
}

public sealed record CreateImportScheduleRequest(string Name, string RealmId, string Entity, Guid PresetId,
    string Frequency, string TimeZoneId, DateTimeOffset NextRunAt);
public sealed record ScheduledImportSource(IFormFile File, string? SheetName = null);
