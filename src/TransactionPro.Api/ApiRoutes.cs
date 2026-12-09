using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TransactionPro.Application;
using TransactionPro.Domain;

public static class ApiRoutes
{
    public static void MapTransactionProRoutes(this WebApplication app, IConfiguration configuration)
    {
        var apiKey = configuration["Operator:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey)) throw new InvalidOperationException("Operator:ApiKey is required");
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                var a = Encoding.UTF8.GetBytes(context.Request.Headers["X-Api-Key"].ToString());
                var b = Encoding.UTF8.GetBytes(apiKey);
                if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
                { context.Response.StatusCode = 401; return; }
            }
            await next(context);
        });
        MapConnections(app);
        MapImports(app);
    }

    private static void MapConnections(WebApplication app)
    {
        app.MapGet("/api/connections", async (IImportStore store, CancellationToken ct) =>
            await store.GetConnectionsAsync("admin", ct))
            .WithTags("QBO connections").WithSummary("List connected QBO companies");
        app.MapGet("/api/connections/start", async (IConnectionService oauth, CancellationToken ct) =>
            Results.Ok(new { authorizationUrl = (await oauth.BeginAsync("admin", ct)).ToString() }))
            .WithTags("QBO connections").WithSummary("Start QBO authorization")
            .WithDescription("Open the returned authorizationUrl in your browser. After approval, return here and list connections to get the realmId.");
        app.MapGet("/oauth/callback", async (string? state, string? code, string? realmId, string? error, IConnectionService oauth, CancellationToken ct) =>
        {
            if (error is not null || state is null || code is null || realmId is null) return Results.BadRequest(new { error = "OAuth was not completed" });
            try { await oauth.CompleteAsync(state, code, realmId, ct); return Results.Ok(new { realmId, connected = true }); }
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
        app.MapPost("/api/imports/{jobId:guid}/retry/{refNumber}", async (Guid jobId, string refNumber, string realmId, ImportWorkflow service, CancellationToken ct) =>
        {
            try { await service.RetryAsync("admin", realmId, jobId, refNumber, ct); return Results.Accepted(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        }).WithTags("Invoice imports").WithSummary("Retry an invoice after QBO reconciliation");
        app.MapGet("/api/imports/{jobId:guid}", Status)
            .WithTags("Invoice imports").WithSummary("Get import status and invoice results");
        app.MapGet("/api/imports/{jobId:guid}/results.csv", ResultsCsv)
            .WithTags("Invoice imports").WithSummary("Download invoice results as CSV");
        app.MapGet("/api/mappings", async (string realmId, IImportStore store, CancellationToken ct) =>
        {
            var mappings = await store.GetMappingsAsync("admin", realmId, ct);
            return mappings is null ? Results.NotFound() : Results.Ok(mappings);
        }).WithTags("Mappings").WithSummary("List saved mapping presets");
        app.MapPost("/api/mappings", async (MappingRequest body, IImportStore store, CancellationToken ct) =>
        {
            var id = await store.SaveMappingAsync("admin", body.RealmId, body.Name, body.Region, body.Fields, ct);
            return id is null ? Results.NotFound() : Results.Ok(new { Id = id.Value });
        }).WithTags("Mappings").WithSummary("Save a mapping preset");
    }

    private static async Task<IResult> Preview(HttpRequest request, PreviewInvoices preview, IImportStore store, CancellationToken ct)
    {
        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart form data" });
        var form = await request.ReadFormAsync(ct);
        var realmId = form["realmId"].ToString();
        if (!await store.RealmAllowedAsync("admin", realmId, ct)) return Results.NotFound();
        if (!Enum.TryParse<Region>(form["region"], true, out var region)) return Results.BadRequest(new { error = "region must be US or NonUS" });
        var file = form.Files.GetFile("file");
        if (file is null || file.Length == 0 || file.Length > 10 * 1024 * 1024) return Results.BadRequest(new { error = "File must be 1 byte to 10 MB" });
        try
        {
            await using var fileStream = file.OpenReadStream();
            var sheetName = form["sheetName"].ToString();
            var mappingJson = form["mappingJson"].ToString();
            var presetId = form["presetId"].ToString();
            var result = await preview.ExecuteAsync(new PreviewCommand("admin", realmId, region, file.FileName, fileStream,
                sheetName.Length > 0 ? sheetName : null, mappingJson.Length > 0 ? mappingJson : null,
                Guid.TryParse(presetId, out var id) ? id : null), ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (JsonException) { return Results.BadRequest(new { error = "Invalid mapping JSON" }); }
    }

    private static async Task<IResult> Submit(Guid jobId, SubmitRequest body, ImportWorkflow service, CancellationToken ct)
    {
        try { var job = await service.SubmitAsync("admin", body.RealmId, jobId, body.PreviewVersion, body.RefNumbers, ct); return Results.Accepted($"/api/imports/{jobId}?realmId={Uri.EscapeDataString(body.RealmId)}", new { job.Id, job.Status }); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    }

    private static async Task<IResult> Status(Guid jobId, string realmId, IImportStore store, CancellationToken ct)
    {
        var job = await store.GetStatusAsync("admin", realmId, jobId, ct);
        return job is null ? Results.NotFound() : Results.Ok(new { job.Id, job.Status, job.PreviewVersion, attempts = job.Attempts });
    }

    private static async Task<IResult> ResultsCsv(Guid jobId, string realmId, IImportStore store, CancellationToken ct)
    {
        var job = await store.GetStatusAsync("admin", realmId, jobId, ct);
        if (job is null) return Results.NotFound();
        static string Cell(string? value)
        {
            var safe = value ?? "";
            if (safe.Length > 0 && "=+-@".Contains(safe[0])) safe = "'" + safe;
            return "\"" + safe.Replace("\"", "\"\"") + "\"";
        }
        var sourceRows = (JsonSerializer.Deserialize<List<PreparedInvoice>>(job.PayloadJson) ?? [])
            .ToDictionary(x => x.RefNumber, x => string.Join(';', x.SourceRows), StringComparer.OrdinalIgnoreCase);
        var rows = new[] { "RefNumber,SourceRows,State,QboId,ErrorCode,ErrorMessage" }.Concat(job.Attempts.OrderBy(a => a.RefNumber)
            .Select(a => string.Join(',', new[] { a.RefNumber, sourceRows.GetValueOrDefault(a.RefNumber), a.State, a.QboId, a.ErrorCode, a.ErrorMessage }.Select(Cell))));
        return Results.File(Encoding.UTF8.GetBytes(string.Join("\r\n", rows)), "text/csv", $"import-{jobId}.csv");
    }

}

public sealed record SubmitRequest(string RealmId, int PreviewVersion, string[] RefNumbers);
public sealed record MappingRequest(string RealmId, string Name, string Region, Dictionary<string,string> Fields);
public sealed record PreviewUploadForm(string RealmId, string Region, IFormFile File,
    string? SheetName, string? MappingJson, Guid? PresetId);


