using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static partial class ApiRoutes
{
    private static void MapTimeActivityImports(WebApplication app)
    {
        var group = app.MapGroup("/api/imports/time-activities").WithTags("Time Activity imports");
        group.MapPost("/preview", (HttpRequest request, PreviewTimeActivities preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) => PreviewImportUploadAsync(request, db, tenant,
                (realm, name, stream, sheet) => preview.ExecuteAsync(tenant.OperatorId, realm, name, stream, sheet, ct),
                "Could not validate the time activity against QuickBooks Online.", ct))
            .Accepts<PaymentUploadForm>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(PreviewLedgerImports.MaxBytes + 64 * 1024))
            .Produces<TimeActivityPreview>()
            .WithSummary("Preview a CSV or XLSX of employee and vendor time")
            .WithDescription("Send realmId, file, and optionally sheetName. Use RefNumber, NameOf, TxnDate, WorkerId, Hours, Minutes, and optional Description.");
        group.MapPost("/{jobId:guid}/submit", (Guid jobId, SubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
                Queue(jobId, body, service, db, tenant, PreviewTimeActivities.Entity, ct))
            .WithSummary("Submit selected non-billable time activities");
    }
}
