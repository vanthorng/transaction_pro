using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Core;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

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
        app.MapGet("/api/connections", async (ImportDbContext db, CancellationToken ct) =>
            await db.RealmConnections.Where(x => x.OperatorId == "admin")
                .Select(x => new { x.RealmId, x.IsSandbox, x.AccessExpiresAt }).ToListAsync(ct));
        app.MapGet("/api/connections/start", async (OAuthService oauth, CancellationToken ct) =>
            Results.Ok(new { authorizationUrl = (await oauth.BeginAsync("admin", ct)).ToString() }));
        app.MapGet("/oauth/callback", async (string? state, string? code, string? realmId, string? error, OAuthService oauth, CancellationToken ct) =>
        {
            if (error is not null || state is null || code is null || realmId is null) return Results.BadRequest(new { error = "OAuth was not completed" });
            try { await oauth.CompleteAsync(state, code, realmId, ct); return Results.Ok(new { realmId, connected = true }); }
            catch (InvalidOperationException) { return Results.BadRequest(new { error = "Invalid or expired OAuth state" }); }
        });
    }

    private static void MapImports(WebApplication app)
    {
        app.MapPost("/api/imports/preview", Preview).DisableAntiforgery();
        app.MapPost("/api/imports/{jobId:guid}/submit", Submit);
        app.MapPost("/api/imports/{jobId:guid}/retry/{refNumber}", async (Guid jobId, string refNumber, string realmId, ImportService service, CancellationToken ct) =>
        {
            try { await service.RetryAsync("admin", realmId, jobId, refNumber, ct); return Results.Accepted(); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });
        app.MapGet("/api/imports/{jobId:guid}", Status);
        app.MapGet("/api/imports/{jobId:guid}/results.csv", ResultsCsv);
        app.MapGet("/api/mappings", async (string realmId, ImportDbContext db, CancellationToken ct) =>
        {
            if (!await RealmAllowed(db, realmId, ct)) return Results.NotFound();
            return Results.Ok(await db.MappingPresets.Where(x => x.RealmId == realmId).Select(x => new { x.Id, x.Name, x.Region, x.FieldsJson }).ToListAsync(ct));
        });
        app.MapPost("/api/mappings", async (MappingRequest body, ImportDbContext db, CancellationToken ct) =>
        {
            if (!await RealmAllowed(db, body.RealmId, ct)) return Results.NotFound();
            var preset = new MappingPreset { RealmId = body.RealmId, Name = body.Name, Region = body.Region, FieldsJson = JsonSerializer.Serialize(body.Fields) };
            db.MappingPresets.Add(preset);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { preset.Id });
        });
    }

    private static async Task<IResult> Preview(HttpRequest request, ImportDbContext db, IQboGateway qbo, CancellationToken ct)
    {
        if (!request.HasFormContentType) return Results.BadRequest(new { error = "Use multipart form data" });
        var form = await request.ReadFormAsync(ct);
        var realmId = form["realmId"].ToString();
        if (!await RealmAllowed(db, realmId, ct)) return Results.NotFound();
        if (!Enum.TryParse<Region>(form["region"], true, out var region)) return Results.BadRequest(new { error = "region must be US or NonUS" });
        var file = form.Files.GetFile("file");
        if (file is null || file.Length == 0 || file.Length > 10 * 1024 * 1024) return Results.BadRequest(new { error = "File must be 1 byte to 10 MB" });
        try
        {
            await using var fileStream = file.OpenReadStream();
            using var memory = new MemoryStream();
            await fileStream.CopyToAsync(memory, ct);
            var hash = Convert.ToHexString(SHA256.HashData(memory.ToArray()));
            memory.Position = 0;
            var sheetName = form["sheetName"].ToString();
            var document = TabularReader.Read(memory, file.FileName, sheetName.Length > 0 ? sheetName : null);
            var mappingJson = form["mappingJson"].ToString();
            var presetId = form["presetId"].ToString();
            InvoiceMap map;
            if (mappingJson.Length > 0) map = new InvoiceMap(JsonSerializer.Deserialize<Dictionary<string,string>>(mappingJson) ?? []);
            else if (Guid.TryParse(presetId, out var id))
            {
                var preset = await db.MappingPresets.SingleOrDefaultAsync(x => x.Id == id && x.RealmId == realmId && x.Region == region.ToString(), ct);
                if (preset is null) return Results.BadRequest(new { error = "Mapping preset not found for this realm and region" });
                map = new InvoiceMap(JsonSerializer.Deserialize<Dictionary<string,string>>(preset.FieldsJson) ?? []);
            }
            else map = InvoiceMap.FromMatchingHeaders(document);
            var supportedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "RefNumber", "Customer", "TxnDate", "AmountsInclTax", "LineItem", "LineDesc", "LineQty", "LineUnitPrice", "LineAmount", "LineTaxCode", "LineTaxable" };
            var consumedHeaders = map.Fields.Where(x => supportedTargets.Contains(x.Key)).Select(x => x.Value);
            var ignoredHeaders = document.Headers.Except(consumedHeaders, StringComparer.OrdinalIgnoreCase).ToArray();
            var candidates = InvoiceNormalizer.Normalize(map.Apply(document), region);
            var prepared = new List<PreparedInvoice>();
            foreach (var candidate in candidates) prepared.Add(await InvoicePreflight.CheckAsync(realmId, candidate, qbo, ct));
            var job = new ImportJob { RealmId = realmId, OperatorId = "admin", Region = region.ToString(), FileName = Path.GetFileName(file.FileName), FileSha256 = hash, PayloadJson = JsonSerializer.Serialize(prepared) };
            db.ImportJobs.Add(job);
            db.AuditEvents.Add(new AuditEvent { RealmId = realmId, OperatorId = "admin", JobId = job.Id, Action = "PreviewCreated" });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { jobId = job.Id, previewVersion = job.PreviewVersion, sheetNames = document.SheetNames, headers = document.Headers, mapping = map.Fields, ignoredHeaders, invoices = prepared });
        }
        catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (JsonException) { return Results.BadRequest(new { error = "Invalid mapping JSON" }); }
    }

    private static async Task<IResult> Submit(Guid jobId, SubmitRequest body, ImportService service, CancellationToken ct)
    {
        try { var job = await service.SubmitAsync("admin", body.RealmId, jobId, body.PreviewVersion, body.RefNumbers, ct); return Results.Accepted($"/api/imports/{jobId}?realmId={Uri.EscapeDataString(body.RealmId)}", new { job.Id, job.Status }); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    }

    private static async Task<IResult> Status(Guid jobId, string realmId, ImportDbContext db, CancellationToken ct)
    {
        var job = await db.ImportJobs.AsNoTracking().Include(x => x.Attempts).SingleOrDefaultAsync(x => x.Id == jobId && x.RealmId == realmId && x.OperatorId == "admin", ct);
        return job is null ? Results.NotFound() : Results.Ok(new { job.Id, job.Status, job.PreviewVersion, attempts = job.Attempts.Select(a => new { a.RefNumber, a.State, a.QboId, a.ErrorCode, a.ErrorMessage }) });
    }

    private static async Task<IResult> ResultsCsv(Guid jobId, string realmId, ImportDbContext db, CancellationToken ct)
    {
        var job = await db.ImportJobs.AsNoTracking().Include(x => x.Attempts).SingleOrDefaultAsync(x => x.Id == jobId && x.RealmId == realmId && x.OperatorId == "admin", ct);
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

    private static Task<bool> RealmAllowed(ImportDbContext db, string realmId, CancellationToken ct) =>
        db.RealmConnections.AnyAsync(x => x.RealmId == realmId && x.OperatorId == "admin", ct);
}

public sealed record SubmitRequest(string RealmId, int PreviewVersion, string[] RefNumbers);
public sealed record MappingRequest(string RealmId, string Name, string Region, Dictionary<string,string> Fields);

