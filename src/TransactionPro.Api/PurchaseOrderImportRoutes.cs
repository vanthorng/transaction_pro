using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static partial class ApiRoutes
{
    private static void MapPurchaseOrderImport(WebApplication app)
    {
        var group = app.MapGroup("/api/imports/purchase-orders").WithTags("Purchase Order imports");
        group.MapPost("/preview", (HttpRequest request, PreviewBills preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) => BillPreview(request, preview, db, tenant, ct, purchaseOrder: true))
            .Accepts<BillUploadForm>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(PreviewSalesDocuments.MaxBytes + 64 * 1024))
            .Produces<PurchaseOrderPreviewResult>()
            .WithSummary("Preview and validate a CSV or XLSX Purchase Order file")
            .WithDescription("Provide realmId, region (US or NonUS), file, and optionally sheetName. Review issues before submitting.");
        group.MapPost("/{jobId:guid}/submit", (Guid jobId, SubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) => Queue(jobId, body, service, db, tenant, "PurchaseOrder", ct))
            .WithSummary("Submit selected validated Purchase Orders");
    }
}

public sealed record PurchaseOrderPreviewResult(Guid JobId, int PreviewVersion, string[] SheetNames, string[] Headers,
    string[] IgnoredHeaders, IReadOnlyList<PreparedBill> PurchaseOrders);
