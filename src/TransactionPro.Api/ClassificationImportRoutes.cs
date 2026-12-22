using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static partial class ApiRoutes
{
    private static void MapClassificationImports(WebApplication app, ClassificationEntity entity, string path)
    {
        var group = app.MapGroup($"/api/imports/{path}").WithTags($"{entity} imports");
        group.MapPost("/preview", (HttpRequest request, PreviewClassifications preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) => PreviewImportUploadAsync(request, db, tenant,
                (realm, name, stream, sheet) => preview.ExecuteAsync(tenant.OperatorId, realm, entity, name, stream, sheet, ct),
                "Could not validate the classification against QuickBooks Online.", ct))
            .Accepts<PaymentUploadForm>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(PreviewLedgerImports.MaxBytes + 64 * 1024))
            .Produces<ClassificationPreview>()
            .WithSummary($"Preview a CSV or XLSX of {entity} records")
            .WithDescription("Send realmId, file, and optionally sheetName. Use Name and optional ParentId from the destination company.");
        group.MapPost("/{jobId:guid}/submit", (Guid jobId, SubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
                Queue(jobId, body, service, db, tenant, entity.ToString(), ct))
            .WithSummary($"Submit selected {entity} records by their preview references");
    }
}
