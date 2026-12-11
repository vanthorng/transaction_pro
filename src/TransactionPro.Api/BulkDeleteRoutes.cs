using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static class BulkDeleteRoutes
{
    public static void MapBulkDeleteRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/deletes").RequireAuthorization().WithTags("Bulk deletion");
        group.MapPost("/preview", (DeletePreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeleteGateway gateway, BulkActionStore store, CancellationToken ct) => PreviewDeleteAsync(request, null, tenant, db, gateway, store, ct))
            .WithSummary("Preview permanent deletion of selected QuickBooks invoices or bills");
        MapJobEndpoints(group, "/api/deletes", deletion: true);
    }

    public static void MapScheduledDeleteRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/delete-schedules").RequireAuthorization().WithTags("Scheduled bulk deletion");
        group.MapPost("/preview", (ScheduledDeletePreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeleteGateway gateway, BulkActionStore store, CancellationToken ct) =>
            PreviewDeleteAsync(new(request.RealmId, request.Entity, request.Ids), request.ScheduledAt.ToUniversalTime(), tenant, db, gateway, store, ct))
            .WithSummary("Preview a one-time permanent deletion at a specified time");
        MapScheduleEndpoints(group, "/api/delete-schedules", deletion: true);
    }

    public static void MapScheduledDeactivationRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/deactivation-schedules").RequireAuthorization().WithTags("Scheduled bulk deactivation");
        group.MapPost("/preview", (ScheduledDeactivationPreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeactivationGateway gateway, BulkActionStore store, CancellationToken ct) =>
            PreviewDeactivationAsync(new(request.RealmId, request.Entity, request.Ids), request.ScheduledAt.ToUniversalTime(), tenant, db, gateway, store, ct))
            .WithSummary("Preview a one-time deactivation at a specified time");
        MapScheduleEndpoints(group, "/api/deactivation-schedules", deletion: false);
    }

    private static void MapScheduleEndpoints(RouteGroupBuilder group, string path, bool deletion)
    {
        MapJobEndpoints(group, path, deletion, scheduled: true);
        var action = deletion ? "deletion" : "deactivation";
        group.MapGet("/runs", async (string realmId, int? limit, int? offset, RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            if (!await tenant.CanViewCompanyAsync(db, realmId, ct)) return Results.NotFound();
            var pageSize = limit ?? 25;
            var start = offset ?? 0;
            if (pageSize is < 1 or > 100 || start < 0 || start > int.MaxValue - 100)
                return Results.BadRequest(new { error = "Use a limit of 1 to 100 and a valid nonnegative offset" });
            var query = db.BulkActionJobs.AsNoTracking().Where(x => x.OrganizationId == tenant.OrganizationId && x.RealmId == realmId &&
                x.ScheduledAt != null && x.ConfirmedAt != null);
            query = deletion ? query.Where(x => x.Entity == BulkEntity.Invoice || x.Entity == BulkEntity.Bill)
                : query.Where(x => x.Entity == BulkEntity.Customer || x.Entity == BulkEntity.Vendor ||
                    x.Entity == BulkEntity.Item || x.Entity == BulkEntity.Account);
            var jobs = await query
                .OrderByDescending(x => x.ConfirmedAt).ThenByDescending(x => x.Id).Skip(start).Take(pageSize + 1)
                .Select(x => new { JobId = x.Id, x.Entity, x.Status, x.ScheduledAt, x.ConfirmedAt, x.ClaimedAt, x.CompletedAt }).ToListAsync(ct);
            return Results.Ok(new
            {
                runs = jobs.Take(pageSize).Select(x => new { x.JobId, x.Status, entity = x.Entity.ToString(), x.ScheduledAt,
                    x.ConfirmedAt, x.ClaimedAt, x.CompletedAt, detailsUrl = PathFor(path, x.JobId) }),
                nextOffset = jobs.Count > pageSize ? start + pageSize : (int?)null
            });
        }).WithSummary($"List confirmed scheduled {action} runs and their statuses");

        group.MapDelete("/{jobId:guid}", async (Guid jobId, RequestTenant tenant, ImportDbContext db, BulkActionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            if (!Matches(job, deletion, scheduled: true) || !await tenant.CanViewCompanyAsync(db, job.RealmId, ct)) return Results.NotFound();
            if (job.Status == "Cancelled" || await store.CancelScheduledAsync(job, userId, ct)) return Results.NoContent();
            var current = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            return current?.Status == "Cancelled" ? Results.NoContent() : Results.Conflict(new { error = "schedule_not_cancellable" });
        }).WithSummary($"Cancel a confirmed {action} before the worker claims it");
    }

    private static async Task<IResult> PreviewDeleteAsync(DeletePreviewRequest request, DateTimeOffset? scheduledAt, RequestTenant tenant,
        ImportDbContext db, IBulkDeleteGateway gateway, BulkActionStore store, CancellationToken ct)
    {
        if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
        var entity = request.Entity?.ToUpperInvariant() switch { "INVOICE" => BulkEntity.Invoice, "BILL" => BulkEntity.Bill, _ => (BulkEntity?)null };
        if (entity is null || !BulkAction.TryValidateIds(request.Ids)) return InvalidSelection(deletion: true);
        if (!ValidScheduleTime(scheduledAt))
            return Results.BadRequest(new { error = "ScheduledAt must be a valid future time" });
        if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
        try
        {
            var ids = request.Ids!;
            var records = (await gateway.ReadAsync(request.RealmId, entity.Value, ids, ct)).ToDictionary(x => x.Id);
            var candidates = ids.Select(id => BulkDelete.Preview(id, records.GetValueOrDefault(id))).ToArray();
            if (scheduledAt <= DateTimeOffset.UtcNow) return Results.Conflict(new { error = "scheduled_time_passed" });
            var job = await store.SavePreviewAsync(tenant.OrganizationId, userId, request.RealmId, entity.Value, candidates, ct, scheduledAt);
            return Results.Created(PathFor(scheduledAt is null ? "/api/deletes" : "/api/delete-schedules", job.Id), Response(job));
        }
        catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
        { return Results.Problem("Could not read transactions from QuickBooks Online.", statusCode: 502); }
    }

    public static void MapBulkDeactivationRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/deactivations").RequireAuthorization().WithTags("Bulk deactivation");
        group.MapPost("/preview", (DeactivationPreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeactivationGateway gateway, BulkActionStore store, CancellationToken ct) =>
            PreviewDeactivationAsync(request, null, tenant, db, gateway, store, ct))
            .WithSummary("Preview deactivation of selected QuickBooks customers, vendors, items, or accounts");
        MapJobEndpoints(group, "/api/deactivations", deletion: false);
    }

    private static async Task<IResult> PreviewDeactivationAsync(DeactivationPreviewRequest request, DateTimeOffset? scheduledAt,
        RequestTenant tenant, ImportDbContext db, IBulkDeactivationGateway gateway, BulkActionStore store, CancellationToken ct)
    {
        if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
        var entity = request.Entity?.ToUpperInvariant() switch
        {
            "CUSTOMER" => BulkEntity.Customer, "VENDOR" => BulkEntity.Vendor, "ITEM" => BulkEntity.Item,
            "ACCOUNT" => BulkEntity.Account, _ => (BulkEntity?)null
        };
        if (entity is null || !BulkAction.TryValidateIds(request.Ids)) return InvalidSelection(deletion: false);
        if (!ValidScheduleTime(scheduledAt)) return Results.BadRequest(new { error = "ScheduledAt must be a valid future time" });
        if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
        try
        {
            var ids = request.Ids!;
            var records = (await gateway.ReadAsync(request.RealmId, entity.Value, ids, ct)).ToDictionary(x => x.Id);
            var candidates = ids.Select(id => BulkDeactivation.Preview(id, records.GetValueOrDefault(id))).ToArray();
            if (scheduledAt <= DateTimeOffset.UtcNow) return Results.Conflict(new { error = "scheduled_time_passed" });
            var job = await store.SavePreviewAsync(tenant.OrganizationId, userId, request.RealmId, entity.Value, candidates, ct, scheduledAt);
            return Results.Created(PathFor(scheduledAt is null ? "/api/deactivations" : "/api/deactivation-schedules", job.Id), Response(job));
        }
        catch (InvalidDataException)
        { return Results.UnprocessableEntity(new { error = "qbo_validation_limit" }); }
        catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
        { return Results.Problem("Could not read records from QuickBooks Online.", statusCode: 502); }
    }

    private static bool ValidScheduleTime(DateTimeOffset? scheduledAt) =>
        scheduledAt is null || (scheduledAt > DateTimeOffset.UtcNow && scheduledAt <= DateTimeOffset.MaxValue.AddMinutes(-15));

    private static void MapJobEndpoints(RouteGroupBuilder group, string path, bool deletion, bool scheduled = false)
    {
        var phrase = deletion ? BulkDelete.ConfirmationPhrase : BulkDeactivation.ConfirmationPhrase;
        group.MapPost("/{jobId:guid}/confirm", async (Guid jobId, DeleteConfirmRequest request, RequestTenant tenant,
            ImportDbContext db, BulkActionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not { } userId || !tenant.CanManageCompanies) return Results.Forbid();
            if (request.Confirmation != phrase) return Results.BadRequest(new { error = "confirmation_required" });
            if (!BulkAction.TryValidateIds(request.Ids)) return InvalidSelection(deletion);
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            if (!Matches(job, deletion, scheduled) || job!.UserId != userId || job.RealmId != request.RealmId ||
                !await tenant.CanUseCompanyAsync(db, job.RealmId, ct))
                return Results.NotFound();

            var selectedIds = request.Ids!.ToHashSet(StringComparer.Ordinal);
            var candidates = job.ReadCandidates();
            if (job.ConfirmedAt is not null) return RepeatedConfirmation(path, job, selectedIds);
            if (job.ExpiresAt <= DateTimeOffset.UtcNow) return Results.Conflict(new { error = "preview_expired" });
            var selected = candidates.Where(x => selectedIds.Contains(x.Row.Id)).ToArray();
            if (selected.Length != selectedIds.Count || selected.Any(x => x.Row.Status != "Eligible"))
                return Results.BadRequest(new { error = "select_only_eligible_preview_ids" });
            if (await store.ConfirmAsync(job, selected, ct)) return Accepted(path, job.Id);

            job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            return job?.ConfirmedAt is not null ? RepeatedConfirmation(path, job, selectedIds) : Results.Conflict(new { error = "preview_expired" });
        }).WithSummary(scheduled ? $"Confirm {(deletion ? "deletion" : "deactivation")} at the previewed time with {phrase}" : deletion
            ? "Confirm the exact subset to queue for permanent deletion" : "Confirm the exact subset to queue for deactivation with DEACTIVATE");

        group.MapGet("/{jobId:guid}", async (Guid jobId, RequestTenant tenant, ImportDbContext db,
            BulkActionStore store, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            return Matches(job, deletion, scheduled) && await tenant.CanViewCompanyAsync(db, job!.RealmId, ct)
                ? Results.Ok(Response(job)) : Results.NotFound();
        }).WithSummary(deletion ? "Get deletion preview, status, and per-transaction outcomes" : "Get deactivation preview, status, and per-record outcomes");
    }

    private static bool Matches([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] BulkActionJob? job, bool deletion, bool scheduled) =>
        job is not null && BulkAction.IsDelete(job.Entity) == deletion && (job.ScheduledAt != null) == scheduled;

    private static string PathFor(string path, Guid id) => $"{path}/{id}";
    private static IResult Accepted(string path, Guid id) => Results.Accepted(PathFor(path, id), new { jobId = id });
    private static IResult InvalidSelection(bool deletion) => Results.BadRequest(new
    {
        error = $"Provide {(deletion ? "Invoice or Bill" : "Customer, Vendor, Item, or Account")} and 1 to 25 unique numeric QuickBooks IDs as strings"
    });
    private static IResult RepeatedConfirmation(string path, BulkActionJob job, HashSet<string> selectedIds) =>
        selectedIds.SetEquals(job.ReadCandidates().Select(x => x.Row.Id)) ? Accepted(path, job.Id)
            : Results.Conflict(new { error = "already_confirmed_with_different_ids" });

    private static object Response(BulkActionJob job) => new
    {
        jobId = job.Id, job.RealmId, entity = job.Entity.ToString(),
        status = job.Status == "Preview" && job.ExpiresAt <= DateTimeOffset.UtcNow ? "Expired" : job.Status,
        job.CreatedAt, job.ExpiresAt, job.ConfirmedAt, job.ScheduledAt, job.ClaimedAt, job.CompletedAt, rows = job.ReadCandidates().Select(x => x.Row)
    };
}

public sealed record DeletePreviewRequest(string RealmId, string Entity, string[]? Ids);
public sealed record ScheduledDeletePreviewRequest(string RealmId, string Entity, string[]? Ids, DateTimeOffset ScheduledAt);
public sealed record DeleteConfirmRequest(string RealmId, string[]? Ids, string? Confirmation);
public sealed record DeactivationPreviewRequest(string RealmId, string Entity, string[]? Ids);
public sealed record ScheduledDeactivationPreviewRequest(string RealmId, string Entity, string[]? Ids, DateTimeOffset ScheduledAt);
