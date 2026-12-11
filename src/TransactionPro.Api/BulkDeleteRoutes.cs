using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static class BulkDeleteRoutes
{
    public static void MapBulkDeleteRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/deletes").RequireAuthorization().WithTags("Bulk deletion");
        group.MapPost("/preview", async (DeletePreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeleteGateway gateway, BulkActionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not { } userId || !tenant.CanManageCompanies) return Results.Forbid();
            var entity = request.Entity?.ToUpperInvariant() switch { "INVOICE" => BulkEntity.Invoice, "BILL" => BulkEntity.Bill, _ => (BulkEntity?)null };
            if (entity is null || !BulkAction.TryValidateIds(request.Ids)) return InvalidSelection(deletion: true);
            if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
            try
            {
                var ids = request.Ids!;
                var records = (await gateway.ReadAsync(request.RealmId, entity.Value, ids, ct)).ToDictionary(x => x.Id);
                var candidates = ids.Select(id => BulkDelete.Preview(id, records.GetValueOrDefault(id))).ToArray();
                var job = await store.SavePreviewAsync(tenant.OrganizationId, userId, request.RealmId, entity.Value, candidates, ct);
                return Results.Created(PathFor("/api/deletes", job.Id), Response(job));
            }
            catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
            { return Results.Problem("Could not read transactions from QuickBooks Online.", statusCode: 502); }
        }).WithSummary("Preview permanent deletion of selected QuickBooks invoices or bills");
        MapJobEndpoints(group, "/api/deletes", deletion: true);
    }

    public static void MapBulkDeactivationRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/deactivations").RequireAuthorization().WithTags("Bulk deactivation");
        group.MapPost("/preview", async (DeactivationPreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeactivationGateway gateway, BulkActionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not { } userId || !tenant.CanManageCompanies) return Results.Forbid();
            var entity = request.Entity?.ToUpperInvariant() switch
            {
                "CUSTOMER" => BulkEntity.Customer, "VENDOR" => BulkEntity.Vendor, "ITEM" => BulkEntity.Item,
                "ACCOUNT" => BulkEntity.Account, _ => (BulkEntity?)null
            };
            if (entity is null || !BulkAction.TryValidateIds(request.Ids)) return InvalidSelection(deletion: false);
            if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
            try
            {
                var ids = request.Ids!;
                var records = (await gateway.ReadAsync(request.RealmId, entity.Value, ids, ct)).ToDictionary(x => x.Id);
                var candidates = ids.Select(id => BulkDeactivation.Preview(id, records.GetValueOrDefault(id))).ToArray();
                var job = await store.SavePreviewAsync(tenant.OrganizationId, userId, request.RealmId, entity.Value, candidates, ct);
                return Results.Created(PathFor("/api/deactivations", job.Id), Response(job));
            }
            catch (InvalidDataException)
            { return Results.UnprocessableEntity(new { error = "qbo_validation_limit" }); }
            catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
            { return Results.Problem("Could not read records from QuickBooks Online.", statusCode: 502); }
        }).WithSummary("Preview deactivation of selected QuickBooks customers, vendors, items, or accounts");
        MapJobEndpoints(group, "/api/deactivations", deletion: false);
    }

    private static void MapJobEndpoints(RouteGroupBuilder group, string path, bool deletion)
    {
        var phrase = deletion ? BulkDelete.ConfirmationPhrase : BulkDeactivation.ConfirmationPhrase;
        group.MapPost("/{jobId:guid}/confirm", async (Guid jobId, DeleteConfirmRequest request, RequestTenant tenant,
            ImportDbContext db, BulkActionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not { } userId || !tenant.CanManageCompanies) return Results.Forbid();
            if (request.Confirmation != phrase) return Results.BadRequest(new { error = "confirmation_required" });
            if (!BulkAction.TryValidateIds(request.Ids)) return InvalidSelection(deletion);
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            if (job is null || BulkAction.IsDelete(job.Entity) != deletion || job.UserId != userId || job.RealmId != request.RealmId ||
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
        }).WithSummary(deletion ? "Confirm the exact subset to queue for permanent deletion" : "Confirm the exact subset to queue for deactivation with DEACTIVATE");

        group.MapGet("/{jobId:guid}", async (Guid jobId, RequestTenant tenant, ImportDbContext db,
            BulkActionStore store, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            return job is not null && BulkAction.IsDelete(job.Entity) == deletion && await tenant.CanViewCompanyAsync(db, job.RealmId, ct)
                ? Results.Ok(Response(job)) : Results.NotFound();
        }).WithSummary(deletion ? "Get deletion preview, status, and per-transaction outcomes" : "Get deactivation preview, status, and per-record outcomes");
    }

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
        job.CreatedAt, job.ExpiresAt, job.ConfirmedAt, job.CompletedAt, rows = job.ReadCandidates().Select(x => x.Row)
    };
}

public sealed record DeletePreviewRequest(string RealmId, string Entity, string[]? Ids);
public sealed record DeleteConfirmRequest(string RealmId, string[]? Ids, string? Confirmation);
public sealed record DeactivationPreviewRequest(string RealmId, string Entity, string[]? Ids);
