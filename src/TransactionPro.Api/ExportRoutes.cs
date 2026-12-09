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
        group.MapPost("/preview", async (ExportRequest request, RequestTenant tenant, ImportDbContext db,
            IExportGateway gateway, CancellationToken ct) =>
        {
            var error = await ValidateAsync(request, tenant, db, ct);
            if (error is not null) return error;
            ExportSpec.TryCreate(request.Entity, request.Fields, out var spec);
            var rows = await gateway.QueryAsync(request.RealmId, spec!, request.From, request.To, ct);
            return Results.Ok(new { fields = spec!.Fields, totalRows = rows.Count, rows = rows.Take(25) });
        }).WithSummary("Preview up to 25 rows of a QBO export");
        group.MapPost("/", async (ExportRequest request, RequestTenant tenant, ImportDbContext db,
            ExportWorkflow workflow, CancellationToken ct) =>
        {
            var error = await ValidateAsync(request, tenant, db, ct);
            if (error is not null) return error;
            ExportSpec.TryCreate(request.Entity, request.Fields, out var spec);
            var jobId = await workflow.RunAsync(new ExportCommand(tenant.OrganizationId, request.RealmId, spec!, request.From, request.To), ct);
            return Results.Created($"/api/exports/{jobId}", new { jobId });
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
        if (request.From > request.To || (spec!.Entity == "Customer" && (request.From is not null || request.To is not null)))
            return Results.BadRequest(new { error = "Invalid date range for this entity" });
        if (!await tenant.CanUseCompanyAsync(db, request.RealmId, ct)) return Results.NotFound();
        return null;
    }
}

public sealed record ExportRequest(string RealmId, string Entity, string[]? Fields, DateOnly? From, DateOnly? To);
