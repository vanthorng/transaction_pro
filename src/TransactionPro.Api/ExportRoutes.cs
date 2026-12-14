using System.Text;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static class ExportRoutes
{
    public static void MapExportRoutes(this WebApplication app)
    {
        var group = app.MapGroup("/api/exports").WithTags("Exports");
        group.MapGet("/capabilities", () => Results.Ok(ExportSpec.Supported))
            .WithSummary("List supported export entities and fields");
        group.MapGet("/capabilities/{entity}", (string entity) =>
        {
            if (!ExportSpec.TryCreate(entity, null, out var spec)) return Results.NotFound();
            return Results.Ok(new { spec!.Entity, spec.Fields, spec.SupportsTransactionDate, supportsScheduling = true });
        }).WithSummary("Get export fields and date filtering support for an entity");
        group.MapPost("/preview", async (ExportRequest request, RequestTenant tenant, ImportDbContext db,
            IExportGateway gateway, CancellationToken ct) =>
        {
            var error = await ValidateAsync(request, tenant, db, ct);
            if (error is not null) return error;
            ExportSpec.TryCreate(request.Entity, request.Fields, out var spec);
            IReadOnlyList<IReadOnlyDictionary<string, string>> rows;
            try { rows = await gateway.QueryAsync(request.RealmId, spec!, request.From, request.To, ct); }
            catch (ExportRowLimitException ex) { return RowLimit(ex); }
            var fields = spec!.Fields;
            return Results.Ok(new { fields, totalRows = rows.Count, rows = rows.Take(25).Select(row =>
                fields.ToDictionary(field => field, field => row.TryGetValue(field, out var value) ? value : "")) });
        }).WithSummary("Preview up to 25 rows of a QBO export")
            .WithDescription("Invoice, Bill, SalesReceipt, CreditMemo, Estimate, PurchaseOrder, Payment, and BillPayment accept inclusive from and to filters on the QuickBooks transaction date.");
        group.MapPost("/", async (ExportRequest request, RequestTenant tenant, ImportDbContext db,
            ExportWorkflow workflow, CancellationToken ct) =>
        {
            var error = await ValidateAsync(request, tenant, db, ct);
            if (error is not null) return error;
            ExportSpec.TryCreate(request.Entity, request.Fields, out var spec);
            try
            {
                var jobId = await workflow.RunAsync(new ExportCommand(tenant.OrganizationId, request.RealmId, spec!, request.From, request.To), ct);
                return Results.Created($"/api/exports/{jobId}", new { jobId });
            }
            catch (ExportRowLimitException ex) { return RowLimit(ex); }
        }).WithSummary("Export QBO records to a private CSV artifact");
        group.MapGet("/", async (RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            var jobs = await db.ExportJobs.AsNoTracking().Where(x => x.OrganizationId == tenant.OrganizationId)
                .OrderByDescending(x => x.CreatedAt).Take(100)
                .Select(x => new { x.Id, x.RealmId, x.Entity, x.Status, x.CreatedAt, x.CompletedAt, x.ExpiresAt })
                .ToListAsync(ct);
            if (tenant.UserId is not null && !tenant.CanManageCompanies)
            {
                var grants = await db.CompanyGrants.Where(x => x.OrganizationId == tenant.OrganizationId && x.UserId == tenant.UserId)
                    .Select(x => x.RealmId).ToListAsync(ct);
                return Results.Ok(jobs.Where(x => grants.Contains(x.RealmId)));
            }
            return Results.Ok(jobs);
        }).WithSummary("List export history for permitted companies");
        group.MapGet("/{jobId:guid}", async (Guid jobId, RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            var job = await db.ExportJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == jobId && x.OrganizationId == tenant.OrganizationId, ct);
            if (job is null || !await tenant.CanViewCompanyAsync(db, job.RealmId, ct)) return Results.NotFound();
            return Results.Ok(new { job.Id, job.RealmId, job.Entity, job.Status, job.Error, job.CreatedAt, job.CompletedAt, job.ExpiresAt });
        }).WithSummary("Get export job status");
        group.MapGet("/{jobId:guid}/download", async (Guid jobId, RequestTenant tenant, ImportDbContext db, CancellationToken ct) =>
        {
            var job = await db.ExportJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == jobId && x.OrganizationId == tenant.OrganizationId, ct);
            if (job is null || !await tenant.CanViewCompanyAsync(db, job.RealmId, ct)) return Results.NotFound();
            if (job.Status != "Completed" || job.CsvData is null) return Results.Conflict(new { error = "Export is not complete" });
            if (job.ExpiresAt <= DateTimeOffset.UtcNow) return Results.NotFound();
            return Results.File(Encoding.UTF8.GetBytes(job.CsvData), "text/csv; charset=utf-8", $"export-{job.Id}.csv");
        }).WithSummary("Download a completed export CSV");
    }

    private static async Task<IResult?> ValidateAsync(ExportRequest request, RequestTenant tenant, ImportDbContext db, CancellationToken ct)
    {
        if (!ExportSpec.TryCreate(request.Entity, request.Fields, out var spec))
            return Results.BadRequest(new { error = "Unsupported entity or field selection" });
        if (!spec!.AcceptsDateRange(request.From, request.To))
            return Results.BadRequest(new { error = "Invalid date range for this entity" });
        if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
        return null;
    }

    private static IResult RowLimit(ExportRowLimitException ex) =>
        Results.UnprocessableEntity(new { error = "export_row_limit", limit = ex.Limit });
}

public sealed record ExportRequest(string RealmId, string Entity, string[]? Fields, DateOnly? From, DateOnly? To);
