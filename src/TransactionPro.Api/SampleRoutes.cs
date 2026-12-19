using System.Text;
using Microsoft.OpenApi;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static class SampleRoutes
{
    public const string Prefix = "/api/samples";
    private const string ExcelContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string CsvContentType = "text/csv";
    private const string OriginalGuidance = "This reference workbook includes worksheets that the API may not support.";
    private const string ExportGuidance = "This example shows the export's default columns with fictional values.";

    private static readonly Dictionary<string, string> OriginalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["us"] = "Transaction_Pro_Importer_Online_Sample_Import_Files_-_US_Version.xlsx",
        ["non-us"] = "Transaction_Pro_Importer_Online_Sample_Import_Files_-_Non-US_Version.xlsx"
    };

    public static void MapSampleRoutes(this WebApplication app)
    {
        var group = app.MapGroup(Prefix).RequireAuthorization().WithTags("Sample downloads");
        group.MapGet("", List)
            .WithSummary("List original workbooks, import templates, and export samples")
            .WithDescription("Download samples with your bearer session before choosing an organization or connecting QuickBooks.");

        group.MapGet("/originals/{region}", DownloadOriginal)
            .WithSummary("Download an original sample workbook")
            .WithDescription("Use us or non-us. Browse the catalog to see which original workbooks are available.")
            .DescribeDownload(ExcelContentType);

        group.MapGet("/imports/{entity}/{region}", DownloadImport)
            .WithSummary("Download a generated XLSX import template")
            .WithDescription("Use a record and region from the catalog. Region is any for records that share one template.")
            .DescribeDownload(ExcelContentType);

        group.MapGet("/exports/{entity}", DownloadExport)
            .WithSummary("Download a generated CSV export sample")
            .WithDescription("Use a record from the catalog. The CSV uses the default export columns.")
            .DescribeDownload(CsvContentType);
    }

    private static SampleDownload[] List(IConfiguration configuration) =>
    [
        .. OriginalNames.Select(original => new SampleDownload("original", null, original.Key, original.Value,
            File.Exists(OriginalPath(configuration, original.Value)), $"{Prefix}/originals/{original.Key}", OriginalGuidance)),
        .. ImportSamples.All.Select(sample => new SampleDownload("import", sample.Entity, sample.Region, sample.FileName,
            true, $"{Prefix}/imports/{sample.Entity}/{sample.Region}", sample.Guidance)),
        .. ExportSpec.Supported.Keys.Select(entity => new SampleDownload("export", entity, null, ExportFileName(entity),
            true, $"{Prefix}/exports/{entity}", ExportGuidance))
    ];

    private static IResult DownloadOriginal(string region, IConfiguration configuration, HttpContext context)
    {
        if (!OriginalNames.TryGetValue(region, out var name) || OriginalPath(configuration, name) is not { } path)
            return Results.NotFound();

        try
        {
            var stream = File.OpenRead(path);
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.File(stream, ExcelContentType, name);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return Results.NotFound();
        }
    }

    private static IResult DownloadImport(string entity, string region)
    {
        var sample = ImportSamples.All.FirstOrDefault(candidate =>
            candidate.Entity.Equals(entity, StringComparison.OrdinalIgnoreCase) &&
            candidate.Region.Equals(region, StringComparison.OrdinalIgnoreCase));
        return sample is null
            ? Results.NotFound()
            : Results.File(ImportSampleWorkbook.Write(sample), ExcelContentType, sample.FileName);
    }

    private static IResult DownloadExport(string entity)
    {
        if (!ExportSpec.TryCreate(entity, null, out var spec) || spec is null) return Results.NotFound();
        var bytes = Encoding.UTF8.GetBytes(ExportSamples.Write(spec));
        return Results.File(bytes, $"{CsvContentType}; charset=utf-8", ExportFileName(spec.Entity));
    }

    private static string? OriginalPath(IConfiguration configuration, string name)
    {
        var directory = configuration["Samples:OriginalsDirectory"];
        return directory is not null && Path.IsPathFullyQualified(directory) ? Path.Combine(directory, name) : null;
    }

    private static string ExportFileName(string entity) => $"export-{entity}.csv";

    private static RouteHandlerBuilder DescribeDownload(this RouteHandlerBuilder route, string contentType) =>
        route.Produces(StatusCodes.Status200OK, typeof(byte[]), contentType)
            .Produces(StatusCodes.Status404NotFound)
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                if (operation.Responses?.TryGetValue("200", out var response) == true &&
                    response.Content?.TryGetValue(contentType, out var media) == true)
                    media.Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" };
                return Task.CompletedTask;
            });

    private sealed record SampleDownload(string Kind, string? Entity, string? Region, string FileName,
        bool Available, string DownloadPath, string Guidance);
}
