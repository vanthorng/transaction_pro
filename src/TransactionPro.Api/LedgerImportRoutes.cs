using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static partial class ApiRoutes
{
    private static void MapLedgerImport(WebApplication app, LedgerImportEntity entity, string path, string label)
    {
        var group = app.MapGroup($"/api/imports/{path}").WithTags($"{label} imports");
        var columns = entity == LedgerImportEntity.JournalEntry
            ? "Required columns are RefNumber, TxnDate, AccountId, PostingType, and Amount. Optional columns are EntityType, EntityId, Description, and PrivateNote."
            : "Required columns are RefNumber, TxnDate, AccountId, DepositToAccountId, and Amount. Optional columns are Description and PrivateNote.";
        group.MapPost("/preview", (HttpRequest request, PreviewLedgerImports preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) => PreviewImportUploadAsync(request, db, tenant,
                (realm, name, stream, sheet) => preview.ExecuteAsync(tenant.OperatorId, realm, entity, name, stream, sheet, ct),
                "Could not validate the transaction against QuickBooks Online.", ct))
            .Accepts<PaymentUploadForm>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(PreviewLedgerImports.MaxBytes + 64 * 1024))
            .Produces<LedgerImportPreview>()
            .WithSummary($"Preview and validate a CSV or XLSX {label} file")
            .WithDescription("Send realmId, file, and optionally sheetName. Lines with the same RefNumber form one document. " + columns);
        group.MapPost("/{jobId:guid}/submit", (Guid jobId, SubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) => Queue(jobId, body, service, db, tenant, entity.ToString(), ct))
            .WithSummary($"Submit selected validated {label} records");
    }
}
