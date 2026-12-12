using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

public static partial class BulkDeleteRoutes
{
    private const string UpdatePath = "/api/updates";

    public static void MapBulkUpdateRoutes(this WebApplication app)
    {
        var group = app.MapGroup(UpdatePath).RequireAuthorization().WithTags("Bulk updates");
        group.MapPost("/preview", PreviewUpdateAsync)
            .Accepts<BulkUpdateUpload>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(BulkUpdate.MaxBytes + 64 * 1024))
            .WithSummary("Preview invoice or bill due date and private note updates from CSV or XLSX");
        MapJobEndpoints(group, UpdatePath, BulkOperation.Update);
        MapRunHistory(group, UpdatePath, BulkOperation.Update, scheduled: false);
    }

    private static async Task<IResult> PreviewUpdateAsync(HttpRequest request, RequestTenant tenant, ImportDbContext db,
        ITabularReader reader, IBulkUpdateGateway gateway, BulkActionStore store, CancellationToken ct)
    {
        if (tenant.UserId is not Guid userId || !tenant.CanManageCompanies) return Results.Forbid();
        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart/form-data" });
        IFormCollection form;
        try { form = await request.ReadFormAsync(ct); }
        catch (InvalidDataException) { return Results.BadRequest(new { error = "invalid_multipart_form" }); }
        var realmId = form["realmId"].ToString().Trim();
        var entity = form["entity"].ToString().Trim().ToUpperInvariant() switch
        {
            "INVOICE" => BulkEntity.Invoice,
            "BILL" => BulkEntity.Bill,
            _ => (BulkEntity?)null
        };
        var file = form.Files.GetFile("file");
        if (realmId.Length == 0 || entity is null || form.Files.Count != 1 || file is null ||
            file.Length is <= 0 or > BulkUpdate.MaxBytes)
            return Results.BadRequest(new { error = "Provide realmId, Invoice or Bill, and one CSV or XLSX file up to 10 MB" });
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
            ids = BulkUpdate.ReadIds(document);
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
            var candidates = document.Rows.Select((row, i) => BulkUpdate.Preview(row, records.GetValueOrDefault(ids[i]))).ToArray();
            var job = await store.SavePreviewAsync(tenant.OrganizationId, userId, realmId, entity.Value, candidates, ct, update: true);
            return Results.Created(PathFor(UpdatePath, job.Id), Response(job));
        }
        catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
        {
            return Results.Problem("Could not read transactions from QuickBooks Online.", statusCode: 502);
        }
    }
}

public sealed record BulkUpdateUpload(string RealmId, string Entity, IFormFile File, string? SheetName = null);
