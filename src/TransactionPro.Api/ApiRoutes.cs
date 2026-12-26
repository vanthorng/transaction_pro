using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Infrastructure;
using TransactionPro.Application;
using TransactionPro.Domain;

public static partial class ApiRoutes
{
    public static void MapTransactionProRoutes(this WebApplication app)
    {
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.Use(RequestTenant.ResolveAsync);
        MapConnections(app);
        MapImports(app);
    }

    private static void MapConnections(WebApplication app)
    {
        app.MapGet("/api/connections", async (IImportStore store, ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        {
            var connections = await store.GetConnectionsAsync(tenant.OperatorId, ct);
            if (tenant.UserId is null || tenant.CanManageCompanies) return Results.Ok(connections);
            var allowed = await db.CompanyGrants.Where(x => x.OrganizationId == tenant.OrganizationId && x.UserId == tenant.UserId)
                .Select(x => x.RealmId).ToListAsync(ct);
            return Results.Ok(connections.Where(x => allowed.Contains(x.RealmId)));
        })
            .WithTags("QBO connections").WithSummary("List connected QBO companies");
        app.MapGet("/api/connections/start", async (IConnectionService oauth, RequestTenant tenant, CancellationToken ct) =>
            tenant.CanManageCompanies
                ? Results.Ok(new { authorizationUrl = (await oauth.BeginAsync(tenant.OperatorId, tenant.UserId, ct)).ToString() })
                : Results.Forbid())
            .WithTags("QBO connections").WithSummary("Start QBO authorization")
            .WithDescription("Open the returned authorizationUrl in your browser. After approval, return here and list connections to get the realmId.");
        app.MapGet("/oauth/callback", async (string? state, string? code, string? realmId, string? error, IConnectionService oauth, CancellationToken ct) =>
        {
            if (error is not null || state is null || code is null || realmId is null) return Results.BadRequest(new { error = "OAuth was not completed" });
            try { await oauth.CompleteAsync(state, code, realmId, ct); return Results.Ok(new { realmId, connected = true }); }
            catch (SubscriptionException ex) { return Results.Conflict(new { error = ex.Code }); }
            catch (InvalidOperationException) { return Results.BadRequest(new { error = "Invalid or expired OAuth state" }); }
        });
    }

    private static void MapImports(WebApplication app)
    {
        app.MapPost("/api/imports/preview", Preview)
            .Accepts<PreviewUploadForm>("multipart/form-data")
            .DisableAntiforgery()
            .WithTags("Invoice imports").WithSummary("Preview a CSV or XLSX invoice file")
            .WithDescription("Provide realmId, region (US or NonUS), file, and sheetName=Invoices for the supplied multi-sheet samples. Review issues and ignoredHeaders before submitting.")
            .Produces<PreviewResult>();
        app.MapPost("/api/imports/{jobId:guid}/submit", Submit)
            .WithTags("Invoice imports").WithSummary("Submit selected preview invoices")
            .WithDescription("Send the preview's realmId, previewVersion, and selected refNumbers. The background worker processes accepted invoices.");
        MapSalesDocumentImport(app, SalesDocumentEntity.SalesReceipt, "sales-receipts", "Sales Receipt");
        MapSalesDocumentImport(app, SalesDocumentEntity.CreditMemo, "credit-memos", "Credit Memo");
        MapSalesDocumentImport(app, SalesDocumentEntity.Estimate, "estimates", "Estimate");
        MapSalesDocumentImport(app, SalesDocumentEntity.RefundReceipt, "refund-receipts", "Refund Receipt");
        MapPurchaseDocumentImport(app, PurchaseDocumentEntity.PurchaseOrder, "purchase-orders", "Purchase Order");
        MapPurchaseDocumentImport(app, PurchaseDocumentEntity.VendorCredit, "vendor-credits", "Vendor Credit");
        MapPaymentImport(app, PaymentImportEntity.Payment, "payments", "Payment");
        MapPaymentImport(app, PaymentImportEntity.BillPayment, "bill-payments", "Bill Payment");
        MapLedgerImport(app, LedgerImportEntity.JournalEntry, "journal-entries", "Journal Entry");
        MapLedgerImport(app, LedgerImportEntity.Deposit, "deposits", "Deposit");
        MapLedgerImport(app, LedgerImportEntity.Transfer, "transfers", "Transfer");
        MapLedgerImport(app, LedgerImportEntity.Expense, "expenses", "Expense");
        MapLedgerImport(app, LedgerImportEntity.CreditCardCredit, "credit-card-credits", "Credit Card Credit");
        MapTimeActivityImports(app);
        MapClassificationImports(app, ClassificationEntity.Class, "classes");
        MapClassificationImports(app, ClassificationEntity.Location, "locations");
        app.MapPost("/api/imports/bills/preview",
            (HttpRequest request, PreviewBills preview, ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
                BillPreview(request, preview, db, tenant, ct))
            .Accepts<BillUploadForm>("multipart/form-data")
            .DisableAntiforgery()
            .WithTags("Bill imports").WithSummary("Validate a CSV or XLSX Bill file without writing to QBO")
            .WithDescription("Provide realmId, region (US or NonUS), file, and sheetName=Bills for the supplied workbooks.")
            .Produces<BillPreviewResult>();
        app.MapPost("/api/imports/bills/{jobId:guid}/submit", SubmitBill)
            .WithTags("Bill imports").WithSummary("Queue selected validated QBO bills");
        app.MapPost("/api/imports/bills/{jobId:guid}/retry/{refNumber}", async (Guid jobId, string refNumber,
            string realmId, ImportWorkflow service, ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        {
            if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
            try { await service.RetryBillAsync(tenant.OperatorId, realmId, jobId, refNumber, ct); return Results.Accepted(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
            { return Results.Problem("Could not reconcile the bill against QuickBooks Online.", statusCode: 502); }
        }).WithTags("Bill imports").WithSummary("Retry a bill after checking QBO for an existing document");
        MapContactImports(app, ContactEntity.Customer, "customers", "Customers");
        MapContactImports(app, ContactEntity.Vendor, "vendors", "Vendors");
        MapCatalogImports(app, CatalogEntity.Item, "items", "Products and Services");
        MapCatalogImports(app, CatalogEntity.Account, "accounts", "Accounts");
        app.MapPost("/api/imports/{jobId:guid}/retry/{refNumber}", async (Guid jobId, string refNumber, string realmId, ImportWorkflow service, ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        {
            if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
            try { await service.RetryAsync(tenant.OperatorId, realmId, jobId, refNumber, ct); return Results.Accepted(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        }).WithTags("Invoice imports").WithSummary("Retry an invoice after QBO reconciliation");
        app.MapGet("/api/imports/{jobId:guid}", Status)
            .WithTags("Imports").WithSummary("Get import status and row results");
        app.MapGet("/api/imports/{jobId:guid}/results.csv", ResultsCsv)
            .WithTags("Imports").WithSummary("Download import results as CSV");
        app.MapGet("/api/mappings", async (string realmId, IImportStore store, ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        {
            if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
            var mappings = await store.GetMappingsAsync(tenant.OperatorId, realmId, ct);
            return mappings is null ? Results.NotFound() : Results.Ok(mappings);
        }).WithTags("Mappings").WithSummary("List saved mapping presets");
        app.MapPost("/api/mappings", async (MappingRequest body, IImportStore store, ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        {
            if (!await tenant.CanUseCompanyAsync(db, body.RealmId, ct)) return Results.NotFound();
            var entity = ImportScheduleMapping.NormalizeEntity(body.Entity ?? "Invoice");
            if (entity is null || string.IsNullOrWhiteSpace(body.Name) || body.Fields is null)
                return Results.BadRequest(new { error = "Provide a name, mapping fields, and a supported import entity" });
            var region = ImportScheduleMapping.RequiresRegion(entity)
                ? body.Region?.ToUpperInvariant() switch { "US" => "US", "NONUS" => "NonUS", _ => null }
                : body.Region?.ToUpperInvariant() switch { null or "ANY" => ImportScheduleMapping.AnyRegion, _ => null };
            if (region is null)
                return Results.BadRequest(new { error = "Use US or NonUS for Invoice, Bill, SalesReceipt, CreditMemo, Estimate, PurchaseOrder, RefundReceipt, and VendorCredit mappings. Omit the region or use Any for other entities." });
            try
            {
                if (entity != "Invoice") _ = ImportScheduleMapping.Parse(entity, JsonSerializer.Serialize(body.Fields));
                var id = await store.SaveMappingAsync(tenant.OperatorId, body.RealmId, body.Name, region, body.Fields, ct, entity);
                return id is null ? Results.NotFound() : Results.Ok(new { Id = id.Value });
            }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            { return Results.Conflict(new { error = "mapping_name_already_used" }); }
        }).WithTags("Mappings").WithSummary("Save a mapping preset");
    }

    private static void MapCatalogImports(WebApplication app, CatalogEntity entity, string path, string worksheet)
    {
        var group = app.MapGroup($"/api/imports/{path}").WithTags($"{entity} imports");
        group.MapPost("/preview", async (HttpRequest request, PreviewCatalog preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart form data" });
            try
            {
                var form = await request.ReadFormAsync(ct);
                var realmId = form["realmId"].ToString();
                if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
                var ignoreText = form["ignoreUnsupportedFields"].ToString();
                var ignore = false;
                if (ignoreText.Length > 0 && !bool.TryParse(ignoreText, out ignore))
                    return Results.BadRequest(new { error = "ignoreUnsupportedFields must be true or false" });
                var file = form.Files.GetFile("file");
                if (file is null || file.Length is 0 or > 10 * 1024 * 1024)
                    return Results.BadRequest(new { error = "File must be 1 byte to 10 MB" });
                await using var stream = file.OpenReadStream();
                var sheet = form["sheetName"].ToString();
                return Results.Ok(await preview.ExecuteAsync(tenant.OperatorId, realmId, entity, file.FileName,
                    stream, sheet.Length == 0 ? null : sheet, ignore, ct));
            }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Microsoft.VisualBasic.FileIO.MalformedLineException)
            { return Results.BadRequest(new { error = "Malformed CSV row" }); }
            catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
            { return Results.Problem("Could not validate these records in QuickBooks Online.", statusCode: 502); }
        }).Accepts<ContactUploadForm>("multipart/form-data").DisableAntiforgery().Produces<CatalogPreviewResult>()
            .WithSummary($"Preview and validate a CSV or XLSX {entity} file")
            .WithDescription($"Supply realmId and file. Use sheetName={worksheet} for the supplied workbooks.");

        group.MapPost("/{jobId:guid}/submit", (Guid jobId, CatalogSubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
            Queue(jobId, new SubmitRequest(body.RealmId, body.PreviewVersion, body.Names), service, db, tenant, entity.ToString(), ct))
            .WithSummary($"Queue selected validated {path}");

        group.MapPost("/{jobId:guid}/retry", async (Guid jobId, CatalogRetryRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        {
            if (!await tenant.CanUseCompanyAsync(db, body.RealmId, ct)) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(body.Name)) return Results.BadRequest(new { error = "Name is required" });
            try
            {
                await service.RetryCatalogAsync(tenant.OperatorId, body.RealmId, jobId, body.Name, entity, ct);
                return Results.Accepted();
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or Intuit.Ipp.Exception.IdsException)
            { return Results.Problem("Could not reconcile this record in QuickBooks Online.", statusCode: 502); }
        }).WithSummary($"Recheck QBO before retrying an uncertain {entity} import");
    }

    private static void MapContactImports(WebApplication app, ContactEntity entity, string path, string worksheet)
    {
        var group = app.MapGroup($"/api/imports/{path}").WithTags($"{entity} imports");
        group.MapPost("/preview", async (HttpRequest request, PreviewContacts preview, ImportDbContext db,
            RequestTenant tenant, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart form data" });
            try
            {
                var form = await request.ReadFormAsync(ct);
                var realmId = form["realmId"].ToString();
                if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
                var ignoreText = form["ignoreUnsupportedFields"].ToString();
                var ignore = false;
                if (ignoreText.Length > 0 && !bool.TryParse(ignoreText, out ignore))
                    return Results.BadRequest(new { error = "ignoreUnsupportedFields must be true or false" });
                var file = form.Files.GetFile("file");
                if (file is null || file.Length == 0 || file.Length > 10 * 1024 * 1024)
                    return Results.BadRequest(new { error = "File must be 1 byte to 10 MB" });
                await using var stream = file.OpenReadStream();
                var sheet = form["sheetName"].ToString();
                return Results.Ok(await preview.ExecuteAsync(tenant.OperatorId, realmId, entity, file.FileName,
                    stream, sheet.Length == 0 ? null : sheet, ignore, ct));
            }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Microsoft.VisualBasic.FileIO.MalformedLineException)
            { return Results.BadRequest(new { error = "Malformed CSV row" }); }
            catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
            { return Results.Problem("Could not validate display names in QuickBooks Online.", statusCode: 502); }
        }).Accepts<ContactUploadForm>("multipart/form-data").DisableAntiforgery().Produces<ContactPreviewResult>()
            .WithSummary($"Preview a CSV or XLSX {entity} file and check for duplicates")
            .WithDescription($"Supply realmId and file. Use sheetName={worksheet} for the supplied workbooks.");

        group.MapPost("/{jobId:guid}/submit", (Guid jobId, ContactSubmitRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
            Queue(jobId, new SubmitRequest(body.RealmId, body.PreviewVersion, body.DisplayNames), service, db, tenant, entity.ToString(), ct))
            .WithSummary($"Queue selected validated {path}");

        group.MapPost("/{jobId:guid}/retry", async (Guid jobId, ContactRetryRequest body, ImportWorkflow service,
            ImportDbContext db, RequestTenant tenant, CancellationToken ct) =>
        {
            if (!await tenant.CanUseCompanyAsync(db, body.RealmId, ct)) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(body.DisplayName)) return Results.BadRequest(new { error = "DisplayName is required" });
            try
            {
                await service.RetryContactAsync(tenant.OperatorId, body.RealmId, jobId, body.DisplayName, entity, ct);
                return Results.Accepted();
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
            { return Results.Problem("Could not reconcile this display name in QuickBooks Online.", statusCode: 502); }
        }).WithSummary($"Recheck QBO before retrying an uncertain {entity} import");
    }

    private static async Task<IResult> Preview(HttpRequest request, PreviewInvoices preview, IImportStore store, ImportDbContext db, RequestTenant tenant, CancellationToken ct)
    {
        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart form data" });
        var form = await request.ReadFormAsync(ct);
        var realmId = form["realmId"].ToString();
        if (!await tenant.CanUseCompanyAsync(db, realmId, ct) || !await store.RealmAllowedAsync(tenant.OperatorId, realmId, ct)) return Results.NotFound();
        if (!Enum.TryParse<Region>(form["region"], true, out var region)) return Results.BadRequest(new { error = "region must be US or NonUS" });
        var file = form.Files.GetFile("file");
        if (file is null || file.Length == 0 || file.Length > 10 * 1024 * 1024) return Results.BadRequest(new { error = "File must be 1 byte to 10 MB" });
        try
        {
            await using var fileStream = file.OpenReadStream();
            var sheetName = form["sheetName"].ToString();
            var mappingJson = form["mappingJson"].ToString();
            var presetId = form["presetId"].ToString();
            var result = await preview.ExecuteAsync(new PreviewCommand(tenant.OperatorId, realmId, region, file.FileName, fileStream,
                sheetName.Length > 0 ? sheetName : null, mappingJson.Length > 0 ? mappingJson : null,
                Guid.TryParse(presetId, out var id) ? id : null), ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (JsonException) { return Results.BadRequest(new { error = "Invalid mapping JSON" }); }
    }

    private static async Task<IResult> Submit(Guid jobId, SubmitRequest body, ImportWorkflow service, ImportDbContext db, RequestTenant tenant, CancellationToken ct)
        => await Queue(jobId, body, service, db, tenant, "Invoice", ct);

    private static async Task<IResult> SubmitBill(Guid jobId, SubmitRequest body, ImportWorkflow service, ImportDbContext db, RequestTenant tenant, CancellationToken ct)
        => await Queue(jobId, body, service, db, tenant, "Bill", ct);

    private static async Task<IResult> Queue(Guid jobId, SubmitRequest body, ImportWorkflow service, ImportDbContext db,
        RequestTenant tenant, string entity, CancellationToken ct)
    {
        if (!await tenant.CanUseCompanyAsync(db, body.RealmId, ct)) return Results.NotFound();
        try { var job = await service.SubmitAsync(tenant.OperatorId, body.RealmId, jobId, body.PreviewVersion, body.RefNumbers, ct, entity); return Results.Accepted($"/api/imports/{jobId}?realmId={Uri.EscapeDataString(body.RealmId)}", new { job.Id, job.Status }); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    }

    private static async Task<IResult> BillPreview(HttpRequest request, PreviewBills preview, ImportDbContext db,
        RequestTenant tenant, CancellationToken ct, PurchaseDocumentEntity entity = PurchaseDocumentEntity.Bill)
    {
        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart form data" });
        try
        {
            var form = await request.ReadFormAsync(ct);
            var realmId = form["realmId"].ToString();
            if (!await tenant.CanUseCompanyAsync(db, realmId, ct)) return Results.NotFound();
            var regionText = form["region"].ToString();
            if (!regionText.Equals("US", StringComparison.OrdinalIgnoreCase) &&
                !regionText.Equals("NonUS", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "region must be US or NonUS" });
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0 || file.Length > 10 * 1024 * 1024 ||
                (entity != PurchaseDocumentEntity.Bill && form.Files.Count != 1))
                return Results.BadRequest(new { error = "File must be 1 byte to 10 MB" });
            await using var stream = file.OpenReadStream();
            var sheet = form["sheetName"].ToString();
            var result = await preview.ExecuteAsync(tenant.OperatorId, realmId, Enum.Parse<Region>(regionText, true),
                file.FileName, stream, sheet.Length == 0 ? null : sheet, ct, entity: entity);
            return entity switch
            {
                PurchaseDocumentEntity.PurchaseOrder => Results.Ok(new PurchaseOrderPreviewResult(result.JobId, result.PreviewVersion,
                    result.SheetNames, result.Headers, result.IgnoredHeaders, result.Bills)),
                PurchaseDocumentEntity.VendorCredit => Results.Ok(new VendorCreditPreviewResult(result.JobId, result.PreviewVersion,
                    result.SheetNames, result.Headers, result.IgnoredHeaders, result.Bills)),
                _ => Results.Ok(result)
            };
        }
        catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Microsoft.VisualBasic.FileIO.MalformedLineException)
        { return Results.BadRequest(new { error = "Malformed CSV row" }); }
        catch (Exception ex) when (entity != PurchaseDocumentEntity.Bill && ex is
            (DocumentFormat.OpenXml.Packaging.OpenXmlPackageException or System.Xml.XmlException or FormatException))
        { return Results.BadRequest(new { error = "Malformed XLSX file." }); }
        catch (Exception ex) when (ex is HttpRequestException or Intuit.Ipp.Exception.IdsException)
        { return Results.Problem("Could not validate the document against QuickBooks Online.", statusCode: 502); }
    }

    private static async Task<IResult> Status(Guid jobId, string realmId, IImportStore store, ImportDbContext db, RequestTenant tenant, CancellationToken ct)
    {
        if (!await tenant.CanViewCompanyAsync(db, realmId, ct)) return Results.NotFound();
        var job = await store.GetStatusAsync(tenant.OperatorId, realmId, jobId, ct);
        return job is null ? Results.NotFound() : Results.Ok(new { job.Id, job.Status, job.PreviewVersion, job.Entity, attempts = job.Attempts });
    }

    private static async Task<IResult> ResultsCsv(Guid jobId, string realmId, IImportStore store, ImportDbContext db, RequestTenant tenant, CancellationToken ct)
    {
        if (!await tenant.CanViewCompanyAsync(db, realmId, ct)) return Results.NotFound();
        var job = await store.GetStatusAsync(tenant.OperatorId, realmId, jobId, ct);
        if (job is null) return Results.NotFound();
        static string Cell(string? value)
        {
            var safe = value ?? "";
            if (safe.Length > 0 && "=+-@".Contains(safe[0])) safe = "'" + safe;
            return "\"" + safe.Replace("\"", "\"\"") + "\"";
        }
        var references = job.Entity switch
        {
            "Payment" or "BillPayment" => (JsonSerializer.Deserialize<PreparedPayment[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.SourceRows)),
            "JournalEntry" or "Deposit" or "Transfer" or "Expense" or "CreditCardCredit" => (JsonSerializer.Deserialize<PreparedLedgerDocument[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.SourceRows)),
            PreviewTimeActivities.Entity => (JsonSerializer.Deserialize<PreparedTimeActivity[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.SourceRows)),
            "Class" or "Location" => (JsonSerializer.Deserialize<PreparedClassification[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.SourceRows)),
            "Bill" or "PurchaseOrder" or "VendorCredit" => (JsonSerializer.Deserialize<PreparedBill[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.SourceRows)),
            "SalesReceipt" or "CreditMemo" or "Estimate" or "RefundReceipt" => (JsonSerializer.Deserialize<PreparedSalesDocument[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.SourceRows)),
            "Customer" or "Vendor" => (JsonSerializer.Deserialize<PreparedContact[]>(job.PayloadJson) ?? []).Select(x => (RefNumber: x.DisplayName, x.SourceRows)),
            "Item" or "Account" => (JsonSerializer.Deserialize<PreparedCatalogEntry[]>(job.PayloadJson) ?? []).Select(x => (RefNumber: x.Name, x.SourceRows)),
            _ => (JsonSerializer.Deserialize<PreparedInvoice[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.SourceRows))
        };
        var sourceRows = references.ToDictionary(x => x.RefNumber, x => string.Join(';', x.SourceRows), StringComparer.OrdinalIgnoreCase);
        var rows = new[] { "RefNumber,SourceRows,State,QboId,ErrorCode,ErrorMessage" }.Concat(job.Attempts.OrderBy(a => a.RefNumber)
            .Select(a => string.Join(',', new[] { a.RefNumber, sourceRows.GetValueOrDefault(a.RefNumber), a.State, a.QboId, a.ErrorCode, a.ErrorMessage }.Select(Cell))));
        return Results.File(Encoding.UTF8.GetBytes(string.Join("\r\n", rows)), "text/csv", $"import-{jobId}.csv");
    }

}

public sealed record SubmitRequest(string RealmId, int PreviewVersion, string[] RefNumbers);
public sealed record MappingRequest(string RealmId, string Name, Dictionary<string, string> Fields, string? Region = null, string? Entity = null);
public sealed record PreviewUploadForm(string RealmId, string Region, IFormFile File,
    string? SheetName, string? MappingJson, Guid? PresetId);
public sealed record BillUploadForm(string RealmId, string Region, IFormFile File, string? SheetName);
public sealed record ContactUploadForm(string RealmId, IFormFile File, string? SheetName, bool? IgnoreUnsupportedFields);
public sealed record ContactSubmitRequest(string RealmId, int PreviewVersion, string[] DisplayNames);
public sealed record ContactRetryRequest(string RealmId, string DisplayName);
public sealed record CatalogSubmitRequest(string RealmId, int PreviewVersion, string[] Names);
public sealed record CatalogRetryRequest(string RealmId, string Name);


