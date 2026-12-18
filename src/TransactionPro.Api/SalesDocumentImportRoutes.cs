using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

public static partial class ApiRoutes
{
    private static void MapSalesDocumentImport(WebApplication app, SalesDocumentEntity entity, string path, string label)
    {
        var group = app.MapGroup($"/api/imports/{path}").WithTags($"{label} imports");
        group.MapPost("/preview", (HttpRequest request, PreviewSalesDocuments preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) => PreviewSalesDocumentAsync(request, entity, preview, db, tenant, ct))
            .Accepts<BillUploadForm>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(PreviewSalesDocuments.MaxBytes + 64 * 1024))
            .Produces<SalesDocumentPreview>()
            .WithSummary($"Preview and validate a CSV or XLSX {label} file")
            .WithDescription(entity == SalesDocumentEntity.RefundReceipt
                ? "Provide realmId, region (US or NonUS), file, and optionally sheetName. Include DepositToAccount and PaymentRefNumber for the recorded refund."
                : "Provide realmId, region (US or NonUS), file, and optionally sheetName. Review each document's issues before submitting.");
        group.MapPost("/{jobId:guid}/submit", (Guid jobId, SubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) => Queue(jobId, body, service, db, tenant, entity.ToString(), ct))
            .WithSummary($"Submit selected validated {label} documents");
    }

    private static async Task<IResult> PreviewSalesDocumentAsync(HttpRequest request, SalesDocumentEntity entity,
        PreviewSalesDocuments preview, ImportDbContext db, RequestTenant tenant, CancellationToken ct)
    {
        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart form data." });
        try
        {
            var form = await request.ReadFormAsync(ct);
            var realmId = form["realmId"].ToString();
            if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();

            var region = form["region"].ToString().Trim().ToUpperInvariant() switch
            {
                "US" => Region.US,
                "NONUS" => Region.NonUS,
                _ => (Region?)null
            };
            if (region is null) return Results.BadRequest(new { error = "region must be US or NonUS." });

            var file = form.Files.GetFile("file");
            if (form.Files.Count != 1 || file is null || file.Length is <= 0 or > PreviewSalesDocuments.MaxBytes)
                return Results.BadRequest(new { error = "Supply one CSV or XLSX file up to 10 MB." });
            var sheet = form["sheetName"].ToString().Trim();
            await using var stream = file.OpenReadStream();
            return Results.Ok(await preview.ExecuteAsync(tenant.OperatorId, realmId, region.Value, entity, file.FileName,
                stream, sheet.Length == 0 ? null : sheet, ct));
        }
        catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Exception ex) when (ex is Microsoft.VisualBasic.FileIO.MalformedLineException or
            DocumentFormat.OpenXml.Packaging.OpenXmlPackageException or System.Xml.XmlException or FormatException)
        { return Results.BadRequest(new { error = "Malformed CSV or XLSX file." }); }
        catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
        { return Results.Problem("Could not validate the sales document against QuickBooks Online.", statusCode: 502); }
    }
}
