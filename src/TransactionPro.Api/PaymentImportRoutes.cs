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
                ? "Send realmId and a CSV or XLSX file, with optional sheetName. Rows sharing RefNumber form one customer Payment. Amount is applied to the invoice on each row. Provide CreditMemoId and CreditAmount together to apply an existing customer credit. Preview shows invoice allocations, remaining credit, total credit applied, and receivedAmount after credits. Leave AccountId blank for a credit-only group. Submit eligible references using the preview job and version. Download the PaymentWithCreditMemo XLSX sample from /api/samples/imports/PaymentWithCreditMemo/any."
                : "Send realmId and a CSV or XLSX file, with optional sheetName. Use one row per bill and repeat RefNumber to record one payment across bills for the same vendor and A/P account. VendorId, AccountId, TxnDate, PrivateNote, and PayType can be supplied once per group or repeated consistently. PayType is Check by default, or CreditCard. Use an active bank or credit card account respectively, even for zero funding. Each row's Amount is applied to its bill. Supply VendorCreditId and CreditAmount together for any bill row covered by a distinct existing credit. Preview shows billAllocations for multi-bill groups and fundedAmount for each payment after subtracting all credit amounts. Submit by reference using the preview job and version. Unconfirmed writes remain in NeedsReview with all sources reserved. Download the BillPaymentGrouped XLSX sample from /api/samples/imports/BillPaymentGrouped/any, or select BillPaymentCreditCardWithVendorCredit for single-bill examples. These imports record payments already made.");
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
