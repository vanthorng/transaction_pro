using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static partial class ApiRoutes
{
    private static void MapLedgerImport(WebApplication app, LedgerImportEntity entity, string path, string label)
    {
        var group = app.MapGroup($"/api/imports/{path}").WithTags($"{label} imports");
        var (supported, required) = PreviewLedgerImports.MappingSchema(entity);
        var layout = entity switch
        {
            LedgerImportEntity.Transfer => "Use one row per transfer and a unique RefNumber.",
            LedgerImportEntity.Expense => "Group lines by RefNumber. Use positive amounts and Cash, Check, or CreditCard for PaymentType.",
            LedgerImportEntity.CreditCardCredit => "Group lines by RefNumber. Use positive amounts and an active credit card payment account.",
            _ => "Lines with the same RefNumber form one document."
        };
        var columnDescription = $"Required columns: {string.Join(", ", required)}. Optional columns: {string.Join(", ", supported.Except(required))}.";
        if (entity == LedgerImportEntity.Deposit)
        {
            var (_, linkedRequired) = LinkedDeposits.MappingSchema();
            columnDescription = $"Direct deposit. {columnDescription} Linked deposit. Required columns: {string.Join(", ", linkedRequired)}. Optional: PrivateNote. Enter the full QuickBooks amount for each Payment or SalesReceipt.";
        }
        group.MapPost("/preview", (HttpRequest request, PreviewLedgerImports preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) => PreviewImportUploadAsync(request, db, tenant,
                (realm, name, stream, sheet) => preview.ExecuteAsync(tenant.OperatorId, realm, entity, name, stream, sheet, ct),
                "Could not validate the transaction against QuickBooks Online.", ct))
            .Accepts<PaymentUploadForm>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(PreviewLedgerImports.MaxBytes + 64 * 1024))
            .Produces<LedgerImportPreview>()
            .WithSummary($"Preview and validate a CSV or XLSX {label} file")
            .WithDescription($"Send realmId, file, and optionally sheetName. {layout} {columnDescription}");
        group.MapPost("/{jobId:guid}/submit", (Guid jobId, SubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) => Queue(jobId, body, service, db, tenant, entity.ToString(), ct))
            .WithSummary($"Submit selected validated {label} records");
    }
}
