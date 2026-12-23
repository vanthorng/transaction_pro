using Microsoft.AspNetCore.Mvc;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static partial class ApiRoutes
{
    private static void MapPaymentImport(WebApplication app, PaymentImportEntity entity, string path, string label)
    {
        var group = app.MapGroup($"/api/imports/{path}").WithTags($"{label} imports");
        group.MapPost("/preview", (HttpRequest request, PreviewPaymentImports preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) => PreviewPaymentAsync(request, entity, preview, db, tenant, ct))
            .Accepts<PaymentUploadForm>("multipart/form-data")
            .WithMetadata(new RequestSizeLimitAttribute(PreviewPaymentImports.MaxBytes + 64 * 1024))
            .Produces<PaymentImportPreview>()
            .WithSummary($"Preview a CSV or XLSX of already-made {label} records")
            .WithDescription(entity == PaymentImportEntity.Payment
                ? "Send realmId, file, and optionally sheetName. Rows sharing RefNumber form one customer Payment. Use one invoice and allocated amount per row. Preview returns the allocations and the total."
                : "Send realmId, file, and optionally sheetName. Use one row per bill. Amount is the total applied to the bill. Optional PayType is Check (default when blank or omitted) or CreditCard. AccountId must identify an active bank account for Check or credit card account for CreditCard. Supply VendorCreditId and CreditAmount together to apply an existing credit with either PayType. Preview shows payType, funding account, amount applied to the bill, availableCredit, creditAmount, and fundedAmount (Amount minus CreditAmount). Only Check-credit rows also expose checkAmount. Equal amounts create a credit-only application; an active account of the selected funding type is still required. Card responses, including zero-remainder responses, must confirm the requested card details and exact bill/credit allocations or the result stays in NeedsReview with both sources reserved. Download XLSX samples BillPaymentCreditCard and BillPaymentCreditCardWithVendorCredit from /api/samples/imports/{sample}/any. These imports record payments already made and do not charge a card.");
        group.MapPost("/{jobId:guid}/submit", (Guid jobId, SubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) => Queue(jobId, body, service, db, tenant, entity.ToString(), ct))
            .WithSummary($"Submit selected validated {label} records");
    }

    private static Task<IResult> PreviewPaymentAsync(HttpRequest request, PaymentImportEntity entity,
        PreviewPaymentImports preview, ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        PreviewImportUploadAsync(request, db, tenant,
            (realm, name, stream, sheet) => preview.ExecuteAsync(tenant.OperatorId, realm, entity, name, stream, sheet, ct),
            "Could not validate the payment against QuickBooks Online.", ct);

    private static async Task<IResult> PreviewImportUploadAsync<T>(HttpRequest request, ImportDbContext db, RequestTenant tenant,
        Func<string, string, Stream, string?, Task<T>> preview, string gatewayError, CancellationToken ct)
    {
        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart form data." });
        try
        {
            var form = await request.ReadFormAsync(ct);
            var realmId = form["realmId"].ToString().Trim();
            if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
            var file = form.Files.GetFile("file");
            if (form.Files.Count != 1 || file is null || file.Length is <= 0 or > PreviewPaymentImports.MaxBytes)
                return Results.BadRequest(new { error = "Supply one CSV or XLSX file up to 10 MB." });
            var sheet = form["sheetName"].ToString().Trim();
            await using var stream = file.OpenReadStream();
            return Results.Ok(await preview(realmId, file.FileName, stream, sheet.Length == 0 ? null : sheet));
        }
        catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Exception ex) when (ex is Microsoft.VisualBasic.FileIO.MalformedLineException or
            DocumentFormat.OpenXml.Packaging.OpenXmlPackageException or System.Xml.XmlException or FormatException)
        { return Results.BadRequest(new { error = "Malformed CSV or XLSX file." }); }
        catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
        { return Results.Problem(gatewayError, statusCode: 502); }
    }
}

public sealed record PaymentUploadForm(string RealmId, IFormFile File, string? SheetName);
