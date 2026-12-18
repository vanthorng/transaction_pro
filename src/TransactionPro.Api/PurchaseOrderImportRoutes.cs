using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static partial class ApiRoutes
{
    private static void MapPurchaseDocumentImport(WebApplication app, PurchaseDocumentEntity entity, string path, string label)
    {
        var group = app.MapGroup($"/api/imports/{path}").WithTags($"{label} imports");
        group.MapPost("/preview", (HttpRequest request, PreviewBills preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) => BillPreview(request, preview, db, tenant, ct, entity))
            .Accepts<BillUploadForm>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(PreviewSalesDocuments.MaxBytes + 64 * 1024))
            .Produces(StatusCodes.Status200OK, entity == PurchaseDocumentEntity.VendorCredit
                ? typeof(VendorCreditPreviewResult) : typeof(PurchaseOrderPreviewResult))
            .WithSummary($"Preview and validate a CSV or XLSX {label} file")
            .WithDescription("Provide realmId, region (US or NonUS), file, and optionally sheetName. Review issues before submitting.");
        group.MapPost("/{jobId:guid}/submit", (Guid jobId, SubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) => Queue(jobId, body, service, db, tenant, entity.ToString(), ct))
            .WithSummary($"Submit selected validated {label} records");
    }
}

public sealed record PurchaseOrderPreviewResult(Guid JobId, int PreviewVersion, string[] SheetNames, string[] Headers,
    string[] IgnoredHeaders, IReadOnlyList<PreparedBill> PurchaseOrders);

public sealed record VendorCreditPreviewResult(Guid JobId, int PreviewVersion, string[] SheetNames, string[] Headers,
    string[] IgnoredHeaders, IReadOnlyList<PreparedBill> VendorCredits);
