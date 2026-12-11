using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static class BulkDeleteRoutes
{
    public static void MapBulkDeleteRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/deletes").RequireAuthorization().WithTags("Bulk deletion");
        group.MapPost("/preview", async (DeletePreviewRequest request, RequestTenant tenant, ImportDbContext db,
            IBulkDeleteGateway gateway, BulkDeleteStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not { } userId || !tenant.CanManageCompanies) return Results.Forbid();
            var entity = request.Entity?.ToUpperInvariant() switch { "INVOICE" => DeleteEntity.Invoice, "BILL" => DeleteEntity.Bill, _ => (DeleteEntity?)null };
            if (entity is null || !BulkDelete.TryValidateIds(request.Ids)) return InvalidSelection();
            if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
            try
            {
                var ids = request.Ids!;
                var records = (await gateway.ReadAsync(request.RealmId, entity.Value, ids, ct)).ToDictionary(x => x.Id);
                var candidates = ids.Select(id => BulkDelete.Preview(id, records.GetValueOrDefault(id))).ToArray();
                var job = await store.SavePreviewAsync(tenant.OrganizationId, userId, request.RealmId, entity.Value, candidates, ct);
                return Results.Created(PathFor(job.Id), Response(job));
            }
            catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
            { return Results.Problem("Could not read transactions from QuickBooks Online.", statusCode: 502); }
        }).WithSummary("Preview permanent deletion of selected QuickBooks invoices or bills");

        group.MapPost("/{jobId:guid}/confirm", async (Guid jobId, DeleteConfirmRequest request, RequestTenant tenant,
            ImportDbContext db, BulkDeleteStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not { } userId || !tenant.CanManageCompanies) return Results.Forbid();
            if (request.Confirmation != BulkDelete.ConfirmationPhrase) return Results.BadRequest(new { error = "confirmation_required" });
            if (!BulkDelete.TryValidateIds(request.Ids)) return InvalidSelection();
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            if (job is null || job.UserId != userId || job.RealmId != request.RealmId || !await tenant.CanUseCompanyAsync(db, job.RealmId, ct))
                return Results.NotFound();

            var selectedIds = request.Ids!.ToHashSet(StringComparer.Ordinal);
            var candidates = job.ReadCandidates();
            if (job.ConfirmedAt is not null) return RepeatedConfirmation(job, selectedIds);
            if (job.ExpiresAt <= DateTimeOffset.UtcNow) return Results.Conflict(new { error = "preview_expired" });
            var selected = candidates.Where(x => selectedIds.Contains(x.Row.Id)).ToArray();
            if (selected.Length != selectedIds.Count || selected.Any(x => x.Row.Status != "Eligible"))
                return Results.BadRequest(new { error = "select_only_eligible_preview_ids" });
            if (await store.ConfirmAsync(job, selected, ct)) return Accepted(job.Id);

            job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            return job?.ConfirmedAt is not null ? RepeatedConfirmation(job, selectedIds) : Results.Conflict(new { error = "preview_expired" });
        }).WithSummary("Confirm the exact subset to queue for permanent deletion");

        group.MapGet("/{jobId:guid}", async (Guid jobId, RequestTenant tenant, ImportDbContext db,
            BulkDeleteStore store, CancellationToken ct) =>
        {
            if (!tenant.CanManageCompanies) return Results.Forbid();
            var job = await store.FindAsync(tenant.OrganizationId, jobId, ct);
            return job is not null && await tenant.CanViewCompanyAsync(db, job.RealmId, ct)
                ? Results.Ok(Response(job)) : Results.NotFound();
        }).WithSummary("Get deletion preview, status, and per-transaction outcomes");
    }

    private static string PathFor(Guid id) => $"/api/deletes/{id}";
    private static IResult Accepted(Guid id) => Results.Accepted(PathFor(id), new { jobId = id });
    private static IResult InvalidSelection() => Results.BadRequest(new { error = "Provide Invoice or Bill and 1 to 25 unique numeric QuickBooks IDs as strings" });
    private static IResult RepeatedConfirmation(BulkDeleteJob job, HashSet<string> selectedIds) =>
        selectedIds.SetEquals(job.ReadCandidates().Select(x => x.Row.Id)) ? Accepted(job.Id)
            : Results.Conflict(new { error = "already_confirmed_with_different_ids" });

    private static object Response(BulkDeleteJob job) => new
    {
        jobId = job.Id, job.RealmId, entity = job.Entity.ToString(),
        status = job.Status == "Preview" && job.ExpiresAt <= DateTimeOffset.UtcNow ? "Expired" : job.Status,
        job.CreatedAt, job.ExpiresAt, job.ConfirmedAt, job.CompletedAt, rows = job.ReadCandidates().Select(x => x.Row)
    };
}

public sealed record DeletePreviewRequest(string RealmId, string Entity, string[]? Ids);
public sealed record DeleteConfirmRequest(string RealmId, string[]? Ids, string? Confirmation);
