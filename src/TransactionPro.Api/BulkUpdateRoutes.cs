using System.Globalization;
using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

public static partial class BulkDeleteRoutes
{
    private const string UpdatePath = "/api/updates";
    private const string UpdateSchedulePath = "/api/update-schedules";
    private const string UpdateColumns = "Use Id and entity-specific columns. Invoice/Bill: DueDate, PrivateNote. Customer/Vendor: PrimaryEmail, PhoneNumber. Item: SKU, SalesDescription. Account: Description. SalesReceipt/CreditMemo: PrivateNote, CustomerMemo. Estimate: PrivateNote, CustomerMemo, ExpirationDate. PurchaseOrder/Payment/BillPayment: PrivateNote.";
    private static readonly string[] ScheduleFormats = ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"];

    public static void MapBulkUpdateRoutes(this WebApplication app)
    {
        var group = app.MapGroup(UpdatePath).RequireAuthorization().WithTags("Bulk updates");
        group.MapPost("/preview", (HttpRequest request, RequestTenant tenant, ImportDbContext db,
            ITabularReader reader, IBulkUpdateGateway gateway, BulkActionStore store, CancellationToken ct) =>
            PreviewUpdateAsync(request, tenant, db, reader, gateway, store, scheduled: false, ct))
            .Accepts<BulkUpdateUpload>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(BulkUpdate.MaxBytes + 64 * 1024))
            .WithSummary("Preview QuickBooks bulk updates from CSV or XLSX")
            .WithDescription(UpdateColumns + " RefundReceipt: PrivateNote, CustomerMemo. VendorCredit/Transfer: PrivateNote.");
        MapJobEndpoints(group, UpdatePath, BulkOperation.Update);
        MapRunHistory(group, UpdatePath, BulkOperation.Update, scheduled: false);
    }

    public static void MapScheduledUpdateRoutes(this WebApplication app)
    {
        var group = app.MapGroup(UpdateSchedulePath).RequireAuthorization().WithTags("Scheduled bulk updates");
        group.MapPost("/preview", (HttpRequest request, RequestTenant tenant, ImportDbContext db,
            ITabularReader reader, IBulkUpdateGateway gateway, BulkActionStore store, CancellationToken ct) =>
            PreviewUpdateAsync(request, tenant, db, reader, gateway, store, scheduled: true, ct))
            .Accepts<ScheduledBulkUpdateUpload>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(BulkUpdate.MaxBytes + 64 * 1024))
            .WithSummary("Preview one-time QuickBooks bulk updates from CSV or XLSX")
            .WithDescription("Provide a future scheduledAt with a UTC offset. " + UpdateColumns);
        MapScheduleEndpoints(group, UpdateSchedulePath, BulkOperation.Update);
    }

    private static async Task<IResult> PreviewUpdateAsync(HttpRequest request, RequestTenant tenant, ImportDbContext db,
        ITabularReader reader, IBulkUpdateGateway gateway, BulkActionStore store, bool scheduled, CancellationToken ct)
    {
        if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart/form-data" });
        IFormCollection form;
        try { form = await request.ReadFormAsync(ct); }
        catch (InvalidDataException) { return Results.BadRequest(new { error = "invalid_multipart_form" }); }
        DateTimeOffset? scheduledAt = null;
        if (scheduled)
        {
            if (!DateTimeOffset.TryParseExact(form["scheduledAt"].ToString().Trim(), ScheduleFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) || !ValidScheduleTime(parsed))
                return Results.BadRequest(new { error = "Provide a future scheduledAt timestamp in ISO 8601 format with a UTC offset" });
            scheduledAt = parsed;
        }
        else if (form.ContainsKey("scheduledAt"))
        {
            return Results.BadRequest(new { error = "Use /api/update-schedules/preview to schedule an update" });
        }

        var realmId = form["realmId"].ToString().Trim();
        var entityName = form["entity"].ToString().Trim();
        var entity = entityName.ToUpperInvariant() switch
        {
            "INVOICE" => BulkEntity.Invoice,
            "BILL" => BulkEntity.Bill,
            "SALESRECEIPT" => BulkEntity.SalesReceipt,
            "CREDITMEMO" => BulkEntity.CreditMemo,
            "ESTIMATE" => BulkEntity.Estimate,
            "PURCHASEORDER" => BulkEntity.PurchaseOrder,
            "PAYMENT" => BulkEntity.Payment,
            "BILLPAYMENT" => BulkEntity.BillPayment,
            "REFUNDRECEIPT" when !scheduled => BulkEntity.RefundReceipt,
            "VENDORCREDIT" when !scheduled => BulkEntity.VendorCredit,
            "TRANSFER" when !scheduled => BulkEntity.Transfer,
            _ => ParseListEntity(entityName)
        };
        var file = form.Files.GetFile("file");
        if (realmId.Length == 0 || entity is null || form.Files.Count != 1 || file is null ||
            file.Length is <= 0 or > BulkUpdate.MaxBytes)
            return Results.BadRequest(new
            {
                error = "Provide realmId, a supported entity, and one CSV or XLSX file up to 10 MB"
            });
        if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();

        TabularDocument document;
        string[] ids;
        try
        {
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, ct);
            buffer.Position = 0;
            var sheet = form["sheetName"].ToString().Trim();
            document = reader.Read(buffer, file.FileName, sheet.Length == 0 ? null : sheet, BulkAction.Limit);
            ids = BulkUpdate.ReadIds(document, entity.Value);
        }
        catch (InvalidDataException ex)
        {
            return Results.BadRequest(new { error = "invalid_update_file", detail = ex.Message });
        }
        catch (Exception ex) when (ex is Microsoft.VisualBasic.FileIO.MalformedLineException or
            DocumentFormat.OpenXml.Packaging.OpenXmlPackageException or System.Xml.XmlException or FormatException)
        {
            return Results.BadRequest(new { error = "invalid_update_file" });
        }

        try
        {
            var records = (await gateway.ReadAsync(realmId, entity.Value, ids, ct)).ToDictionary(x => x.Id);
            var candidates = document.Rows.Select((row, i) => BulkUpdate.Preview(row, entity.Value, records.GetValueOrDefault(ids[i]))).ToArray();
            if (scheduledAt <= DateTimeOffset.UtcNow)
                return Results.Conflict(new { error = "scheduled_time_passed" });
            var job = await store.SavePreviewAsync(tenant.OrganizationId, userId, realmId, entity.Value, candidates, ct, scheduledAt, update: true);
            return Results.Created(PathFor(scheduled ? UpdateSchedulePath : UpdatePath, job.Id), Response(job));
        }
        catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
        {
            return Results.Problem("Could not read records from QuickBooks Online.", statusCode: 502);
        }
    }
}

public sealed record BulkUpdateUpload(string RealmId, string Entity, IFormFile File, string? SheetName = null);
public sealed record ScheduledBulkUpdateUpload(string RealmId, string Entity, IFormFile File, DateTimeOffset ScheduledAt, string? SheetName = null);
