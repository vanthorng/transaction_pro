using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static partial class BulkDeleteRoutes
{
    public static void MapBulkDeleteRoutes(this WebApplication app)
    {
        const string path = "/api/deletes";
        var group = app.MapGroup(path).RequireAuthorization().WithTags("Bulk deletion");
        group.MapPost("/preview", (DeletePreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeleteGateway gateway, BulkActionStore store, CancellationToken ct) => PreviewDeleteAsync(request, null, tenant, db, gateway, store, ct))
            .WithSummary("Preview permanent deletion of QuickBooks transactions")
            .WithDescription("Supports Invoice, Bill, SalesReceipt, CreditMemo, Estimate, PurchaseOrder, Payment, BillPayment, RefundReceipt, VendorCredit, and Transfer.");
        MapJobEndpoints(group, path, BulkOperation.Delete);
        MapRunHistory(group, path, BulkOperation.Delete, scheduled: false);
    }

    public static void MapScheduledDeleteRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/delete-schedules").RequireAuthorization().WithTags("Scheduled bulk deletion");
        group.MapPost("/preview", (ScheduledDeletePreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeleteGateway gateway, BulkActionStore store, CancellationToken ct) =>
            PreviewDeleteAsync(new(request.RealmId, request.Entity, request.Ids), request.ScheduledAt.ToUniversalTime(), tenant, db, gateway, store, ct))
            .WithSummary("Preview one-time permanent deletion of QuickBooks invoices, bills, sales receipts, credit memos, estimates, purchase orders, payments, or bill payments");
        MapScheduleEndpoints(group, "/api/delete-schedules", BulkOperation.Delete);
    }

    public static void MapScheduledDeactivationRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/deactivation-schedules").RequireAuthorization().WithTags("Scheduled bulk deactivation");
        group.MapPost("/preview", (ScheduledDeactivationPreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeactivationGateway gateway, BulkActionStore store, CancellationToken ct) =>
            PreviewDeactivationAsync(new(request.RealmId, request.Entity, request.Ids), request.ScheduledAt.ToUniversalTime(), tenant, db, gateway, store, ct))
            .WithSummary("Preview a one-time deactivation at a specified time");
        MapScheduleEndpoints(group, "/api/deactivation-schedules", BulkOperation.Deactivate);
    }

    public static void MapScheduledReactivationRoutes(this WebApplication app)
    {
        const string path = "/api/reactivation-schedules";
        var group = app.MapGroup(path).RequireAuthorization().WithTags("Scheduled bulk reactivation");
        group.MapPost("/preview", (ScheduledReactivationPreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkReactivationGateway gateway, BulkActionStore store, CancellationToken ct) =>
            PreviewReactivationAsync(new(request.RealmId, request.Entity, request.Ids), request.ScheduledAt.ToUniversalTime(), tenant, db, gateway, store, ct))
            .WithSummary("Preview a one-time reactivation at a specified time");
        MapScheduleEndpoints(group, path, BulkOperation.Reactivate);
    }

    private static void MapScheduleEndpoints(RouteGroupBuilder group, string path, BulkOperation operation)
    {
        MapJobEndpoints(group, path, operation, scheduled: true);
        MapRunHistory(group, path, operation, scheduled: true);
        group.MapDelete("/{jobId:guid}", async (Guid jobId, RequestTenant tenant, ImportDbContext db, BulkActionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            if (!Matches(job, operation, scheduled: true) || !await tenant.CanViewCompanyAsync(db, job.RealmId, ct)) return Results.NotFound();
            if (job.Status == "Cancelled" || await store.CancelScheduledAsync(job, userId, ct)) return Results.NoContent();
            var current = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            return current?.Status == "Cancelled" ? Results.NoContent() : Results.Conflict(new { error = "schedule_not_cancellable" });
        }).WithSummary($"Cancel a confirmed {ActionName(operation)} before the worker claims it");
    }

    private static void MapRunHistory(RouteGroupBuilder group, string path, BulkOperation operation, bool scheduled)
    {
        group.MapGet("/runs", async (string realmId, int? limit, int? offset, RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            if (!await tenant.CanViewCompanyAsync(db, realmId, ct)) return Results.NotFound();
            var pageSize = limit ?? 25;
            var start = offset ?? 0;
            if (pageSize is < 1 or > 100 || start < 0 || start > int.MaxValue - 100)
                return Results.BadRequest(new { error = "Use a limit of 1 to 100 and a valid nonnegative offset" });
            var query = db.BulkActionJobs.AsNoTracking().Where(x => x.OrganizationId == tenant.OrganizationId && x.RealmId == realmId &&
                (x.ScheduledAt != null) == scheduled && x.ConfirmedAt != null);
            query = operation switch
            {
                BulkOperation.Delete => query.Where(x => !x.IsUpdate && !x.IsReactivation &&
                    (x.Entity == BulkEntity.Invoice || x.Entity == BulkEntity.Bill ||
                     x.Entity == BulkEntity.SalesReceipt || x.Entity == BulkEntity.CreditMemo ||
                     x.Entity == BulkEntity.Estimate || x.Entity == BulkEntity.PurchaseOrder ||
                     x.Entity == BulkEntity.Payment || x.Entity == BulkEntity.BillPayment ||
                     x.Entity == BulkEntity.RefundReceipt || x.Entity == BulkEntity.VendorCredit || x.Entity == BulkEntity.Transfer)),
                BulkOperation.Deactivate => query.Where(x => !x.IsReactivation && (x.Entity == BulkEntity.Customer || x.Entity == BulkEntity.Vendor ||
                    x.Entity == BulkEntity.Item || x.Entity == BulkEntity.Account)),
                BulkOperation.Update => query.Where(x => x.IsUpdate),
                _ => query.Where(x => x.IsReactivation)
            };
            var jobs = await query
                .OrderByDescending(x => x.ConfirmedAt).ThenByDescending(x => x.Id).Skip(start).Take(pageSize + 1)
                .Select(x => new { JobId = x.Id, x.Entity, x.Status, x.ScheduledAt, x.ConfirmedAt, x.ClaimedAt, x.CompletedAt }).ToListAsync(ct);
            return Results.Ok(new
            {
                runs = jobs.Take(pageSize).Select(x => new { x.JobId, status = BulkActionJob.DisplayStatus(x.Status), entity = x.Entity.ToString(), x.ScheduledAt,
                    x.ConfirmedAt, x.ClaimedAt, x.CompletedAt, detailsUrl = PathFor(path, x.JobId) }),
                nextOffset = jobs.Count > pageSize ? start + pageSize : (int?)null
            });
        }).WithSummary($"List confirmed {ActionName(operation)} runs and their statuses");
    }

    private static async Task<IResult> PreviewDeleteAsync(DeletePreviewRequest request, DateTimeOffset? scheduledAt, RequestTenant tenant,
        ImportDbContext db, IBulkDeleteGateway gateway, BulkActionStore store, CancellationToken ct)
    {
        if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
        var entity = request.Entity?.ToUpperInvariant() switch
        {
            "INVOICE" => BulkEntity.Invoice,
            "BILL" => BulkEntity.Bill,
            "SALESRECEIPT" => BulkEntity.SalesReceipt,
            "CREDITMEMO" => BulkEntity.CreditMemo,
            "ESTIMATE" => BulkEntity.Estimate,
            "PURCHASEORDER" => BulkEntity.PurchaseOrder,
            "PAYMENT" => BulkEntity.Payment,
            "BILLPAYMENT" => BulkEntity.BillPayment,
            "REFUNDRECEIPT" when scheduledAt is null => BulkEntity.RefundReceipt,
            "VENDORCREDIT" when scheduledAt is null => BulkEntity.VendorCredit,
            "TRANSFER" when scheduledAt is null => BulkEntity.Transfer,
            _ => (BulkEntity?)null
        };
        if (entity is null || !BulkAction.TryValidateIds(request.Ids))
            return InvalidSelection(scheduledAt is null
                ? "Invoice, Bill, SalesReceipt, CreditMemo, Estimate, PurchaseOrder, Payment, BillPayment, RefundReceipt, VendorCredit, or Transfer"
                : "Invoice, Bill, SalesReceipt, CreditMemo, Estimate, PurchaseOrder, Payment, or BillPayment");
        if (!ValidScheduleTime(scheduledAt))
            return Results.BadRequest(new { error = "ScheduledAt must be a valid future time" });
        if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
        try
        {
            var ids = request.Ids!;
            var records = (await gateway.ReadAsync(request.RealmId, entity.Value, ids, ct)).ToDictionary(x => x.Id);
            var candidates = ids.Select(id => BulkDelete.Preview(entity.Value, id, records.GetValueOrDefault(id))).ToArray();
            if (scheduledAt <= DateTimeOffset.UtcNow) return Results.Conflict(new { error = "scheduled_time_passed" });
            var job = await store.SavePreviewAsync(tenant.OrganizationId, userId, request.RealmId, entity.Value, candidates, ct, scheduledAt);
            return Results.Created(PathFor(scheduledAt is null ? "/api/deletes" : "/api/delete-schedules", job.Id), Response(job));
        }
        catch (InvalidDataException)
        { return Results.UnprocessableEntity(new { error = "qbo_validation_limit" }); }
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
        MapJobEndpoints(group, "/api/deactivations", BulkOperation.Deactivate);
    }

    public static void MapBulkReactivationRoutes(this WebApplication app)
    {
        const string path = "/api/reactivations";
        var group = app.MapGroup(path).RequireAuthorization().WithTags("Bulk reactivation");
        group.MapPost("/preview", (ReactivationPreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkReactivationGateway gateway, BulkActionStore store, CancellationToken ct) =>
            PreviewReactivationAsync(request, null, tenant, db, gateway, store, ct))
            .WithSummary("Preview reactivation of inactive QuickBooks customers, vendors, items, or accounts");
        MapJobEndpoints(group, path, BulkOperation.Reactivate);
        MapRunHistory(group, path, BulkOperation.Reactivate, scheduled: false);
    }

    private static async Task<IResult> PreviewReactivationAsync(ReactivationPreviewRequest request, DateTimeOffset? scheduledAt,
        RequestTenant tenant, ImportDbContext db, IBulkReactivationGateway gateway, BulkActionStore store, CancellationToken ct)
    {
        if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
        var entity = ParseListEntity(request.Entity);
        if (entity is null || !BulkAction.TryValidateIds(request.Ids)) return InvalidSelection("Customer, Vendor, Item, or Account");
        if (!ValidScheduleTime(scheduledAt)) return Results.BadRequest(new { error = "ScheduledAt must be a valid future time" });
        if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
        try
        {
            var ids = request.Ids!;
            var records = (await gateway.ReadAsync(request.RealmId, entity.Value, ids, ct)).ToDictionary(x => x.Id);
            var candidates = ids.Select(id => BulkReactivation.Preview(id, records.GetValueOrDefault(id))).ToArray();
            if (scheduledAt <= DateTimeOffset.UtcNow) return Results.Conflict(new { error = "scheduled_time_passed" });
            var job = await store.SavePreviewAsync(tenant.OrganizationId, userId, request.RealmId, entity.Value, candidates, ct, scheduledAt, reactivation: true);
            return Results.Created(PathFor(scheduledAt is null ? "/api/reactivations" : "/api/reactivation-schedules", job.Id), Response(job));
        }
        catch (InvalidDataException)
        { return Results.UnprocessableEntity(new { error = "qbo_validation_limit" }); }
        catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
        { return Results.Problem("Could not read records from QuickBooks Online.", statusCode: 502); }
    }

    private static async Task<IResult> PreviewDeactivationAsync(DeactivationPreviewRequest request, DateTimeOffset? scheduledAt,
        RequestTenant tenant, ImportDbContext db, IBulkDeactivationGateway gateway, BulkActionStore store, CancellationToken ct)
    {
        if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
        var entity = ParseListEntity(request.Entity);
        if (entity is null || !BulkAction.TryValidateIds(request.Ids)) return InvalidSelection("Customer, Vendor, Item, or Account");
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

    private static BulkEntity? ParseListEntity(string? entity) => entity?.ToUpperInvariant() switch
    {
        "CUSTOMER" => BulkEntity.Customer, "VENDOR" => BulkEntity.Vendor, "ITEM" => BulkEntity.Item,
        "ACCOUNT" => BulkEntity.Account, _ => null
    };

    private static string ActionName(BulkOperation operation) => operation switch
    {
        BulkOperation.Delete => "deletion", BulkOperation.Deactivate => "deactivation",
        BulkOperation.Update => "update", _ => "reactivation"
    };

    private static void MapJobEndpoints(RouteGroupBuilder group, string path, BulkOperation operation, bool scheduled = false)
    {
        var action = ActionName(operation);
        var phrase = operation switch
        {
            BulkOperation.Delete => BulkDelete.ConfirmationPhrase,
            BulkOperation.Deactivate => BulkDeactivation.ConfirmationPhrase,
            BulkOperation.Update => BulkUpdate.ConfirmationPhrase,
            _ => BulkReactivation.ConfirmationPhrase
        };
        group.MapPost("/{jobId:guid}/confirm", async (Guid jobId, DeleteConfirmRequest request, RequestTenant tenant,
            ImportDbContext db, BulkActionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not { } userId || !tenant.CanManageCompanies) return Results.Forbid();
            if (request.Confirmation != phrase) return Results.BadRequest(new { error = "confirmation_required" });
            if (!BulkAction.TryValidateIds(request.Ids))
                return Results.BadRequest(new { error = "Provide 1 to 25 unique numeric QuickBooks IDs as strings" });
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            if (!Matches(job, operation, scheduled) || job.UserId != userId || job.RealmId != request.RealmId ||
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
        }).WithSummary(scheduled ? $"Confirm {action} at the previewed time with {phrase}" : $"Confirm the selected records for {action} with {phrase}");

        group.MapGet("/{jobId:guid}", async (Guid jobId, RequestTenant tenant, ImportDbContext db,
            BulkActionStore store, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            return Matches(job, operation, scheduled) && await tenant.CanViewCompanyAsync(db, job.RealmId, ct)
                ? Results.Ok(Response(job)) : Results.NotFound();
        }).WithSummary($"Get {action} preview, status, and per-record outcomes");
    }

    private static bool Matches([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] BulkActionJob? job, BulkOperation operation, bool scheduled) =>
        job is not null && job.GetOperation() == operation && (job.ScheduledAt != null) == scheduled;

    private static string PathFor(string path, Guid id) => $"{path}/{id}";
    private static IResult Accepted(string path, Guid id) => Results.Accepted(PathFor(path, id), new { jobId = id });
    private static IResult InvalidSelection(string entities) => Results.BadRequest(new
    {
        error = $"Provide {entities} and 1 to 25 unique numeric QuickBooks IDs as strings"
    });
    private static IResult RepeatedConfirmation(string path, BulkActionJob job, HashSet<string> selectedIds) =>
        selectedIds.SetEquals(job.ReadCandidates().Select(x => x.Row.Id)) ? Accepted(path, job.Id)
            : Results.Conflict(new { error = "already_confirmed_with_different_ids" });

    private static object Response(BulkActionJob job) => new
    {
        jobId = job.Id, job.RealmId, entity = job.Entity.ToString(),
        status = job.DisplayStatus() == "Preview" && job.ExpiresAt <= DateTimeOffset.UtcNow ? "Expired" : job.DisplayStatus(),
        job.CreatedAt, job.ExpiresAt, job.ConfirmedAt, job.ScheduledAt, job.ClaimedAt, job.CompletedAt, rows = job.ReadCandidates().Select(x => x.Row)
    };
}

public sealed record DeletePreviewRequest(string RealmId, string Entity, string[]? Ids);
public sealed record ScheduledDeletePreviewRequest(string RealmId, string Entity, string[]? Ids, DateTimeOffset ScheduledAt);
public sealed record DeleteConfirmRequest(string RealmId, string[]? Ids, string? Confirmation);
public sealed record DeactivationPreviewRequest(string RealmId, string Entity, string[]? Ids);
public sealed record ScheduledDeactivationPreviewRequest(string RealmId, string Entity, string[]? Ids, DateTimeOffset ScheduledAt);
public sealed record ReactivationPreviewRequest(string RealmId, string Entity, string[]? Ids);
public sealed record ScheduledReactivationPreviewRequest(string RealmId, string Entity, string[]? Ids, DateTimeOffset ScheduledAt);
