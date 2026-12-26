using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class ClassificationImportApiTests
{
    private const string LongParentId = "5000000000000013171";

    [Theory]
    [InlineData("Class", "classes", false)]
    [InlineData("Class", "classes", true)]
    [InlineData("Location", "locations", false)]
    [InlineData("Location", "locations", true)]
    public async Task PreviewsAndSubmitsOnlySelectedValidClassifications(string entity, string resource, bool workbook)
    {
        const string realm = "classification-realm";
        var root = $"/api/imports/{resource}";
        var gateway = new FakeClassifications();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => services.RemoveAll<IClassificationImportGateway>().AddSingleton<IClassificationImportGateway>(gateway))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.UseImportOrganizationAsync(factory, client);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OperatorId = TenantIds.Legacy.ToString() });
            await db.SaveChangesAsync();
        }
        var preview = await PreviewAsync(["New root", ""], ["Retail", "51"], ["Retail", LongParentId], ["Existing", "51"],
            ["Existing", LongParentId], ["Child", "53"], ["Too deep", "54"], ["Lost parent", "55"],
            ["Late duplicate", ""], ["Unconfirmed", ""], ["Twice", ""], ["twice", ""], ["Invalid:Name", ""], ["Wrong ID", "North"]);
        Assert.Equal(entity, Text(preview, "entity"));
        var rows = preview.GetProperty("documents").EnumerateArray().ToDictionary(row => Text(row, "refNumber")!);
        Assert.Equal("North:Retail", Text(rows["51:Retail"], "qualifiedName"));
        Assert.Equal("South:Retail", Text(rows[$"{LongParentId}:Retail"], "qualifiedName"));
        Assert.Empty(rows[$"{LongParentId}:Existing"].GetProperty("issues").EnumerateArray());
        AssertIssue("51:Existing", "DUPLICATE_NAME_IN_QBO", 5);
        AssertIssue("53:Child", "PARENT_NOT_AVAILABLE", 7);
        AssertIssue("54:Too deep", "PARENT_TOO_DEEP", 8);
        AssertIssue("Twice", "DUPLICATE_NAME_IN_FILE", 12);
        AssertIssue("invalid:14", "INVALID_NAME", 14);
        AssertIssue("invalid:15", "INVALID_PARENT_ID", 15);
        Assert.Empty(gateway.Created);

        using var invalid = await SubmitAsync(preview, "53:Child");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var other = resource == "classes" ? "locations" : "classes";
        using var wrongRoute = await client.PostAsJsonAsync($"/api/imports/{other}/{preview.GetProperty("jobId").GetGuid()}/submit",
            new SubmitRequest(realm, preview.GetProperty("previewVersion").GetInt32(), ["New root"]));
        Assert.Equal(HttpStatusCode.NotFound, wrongRoute.StatusCode);
        gateway.Changed = true;
        gateway.ReadClaimState = async () =>
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            return await db.InvoiceAttempts.Where(x => x.RealmId == realm && x.RefNumber == "New root").Select(x => x.State).SingleAsync();
        };
        using var accepted = await SubmitAsync(preview, "New root", "51:retail", $"{LongParentId}:Retail", "55:Lost parent", "Late duplicate", "Unconfirmed");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        JsonElement status;
        do
        {
            status = await client.GetFromJsonAsync<JsonElement>(accepted.Headers.Location!, deadline.Token);
            if (Text(status, "status") != "Completed") await Task.Delay(250, deadline.Token);
        } while (Text(status, "status") != "Completed");
        var attempts = status.GetProperty("attempts").EnumerateArray().ToDictionary(row => Text(row, "refNumber")!);
        Assert.Equal("PARENT_PREVIEW_STALE", Text(attempts["55:Lost parent"], "errorCode"));
        Assert.Equal("DUPLICATE_NAME_IN_QBO", Text(attempts["Late duplicate"], "errorCode"));
        Assert.Equal("NeedsReview", Text(attempts["Unconfirmed"], "state"));
        Assert.Equal("unconfirmed-id", Text(attempts["Unconfirmed"], "qboId"));
        Assert.Equal("WorkingClassificationImport", gateway.StateBeforeCreate);
        Assert.Equal(new[] { $"{LongParentId}:Retail", "51:Retail", "New root" }, gateway.Created.Select(x => x.Entry.RefNumber).Order());
        Assert.All(gateway.Created, x => Assert.Equal(entity, x.Entity.ToString()));
        var results = await client.GetStringAsync($"/api/imports/{preview.GetProperty("jobId").GetGuid()}/results.csv?realmId={realm}");
        Assert.Contains("\"51:Retail\",\"3\",\"Succeeded\"", results);

        var repeated = await PreviewAsync(["Unconfirmed", ""]);
        using var reserved = await SubmitAsync(repeated, "unconfirmed");
        Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);
        Assert.Contains("already reserved", await reserved.Content.ReadAsStringAsync());

        async Task<JsonElement> PreviewAsync(params string[][] entries)
        {
            string[][] input = [["Name", "ParentId"], ..entries];
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(realm), "realmId");
            if (workbook)
            {
                using var book = new XLWorkbook();
                book.AddWorksheet("Instructions");
                var sheet = book.AddWorksheet("Import");
                sheet.Cell("A1").InsertData(input);
                using var file = new MemoryStream();
                book.SaveAs(file);
                form.Add(new ByteArrayContent(file.ToArray()), "file", "classifications.xlsx");
                form.Add(new StringContent("Import"), "sheetName");
            }
            else
            {
                var csv = Encoding.UTF8.GetBytes(string.Join('\n', input.Select(row => string.Join(',', row))));
                form.Add(new ByteArrayContent(csv), "file", "classifications.csv");
            }
            using var response = await client.PostAsync(root + "/preview", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        Task<HttpResponseMessage> SubmitAsync(JsonElement job, params string[] refs) => client.PostAsJsonAsync(
            $"{root}/{job.GetProperty("jobId").GetGuid()}/submit", new SubmitRequest(realm, job.GetProperty("previewVersion").GetInt32(), refs));

        void AssertIssue(string reference, string code, int sourceRow)
        {
            var issue = Assert.Single(rows[reference].GetProperty("issues").EnumerateArray());
            Assert.Equal(code, Text(issue, "code"));
            Assert.Contains(sourceRow, issue.GetProperty("rows").EnumerateArray().Select(x => x.GetInt32()));
        }
    }

    private static string? Text(JsonElement row, string name) => row.GetProperty(name).GetString();

    private sealed class FakeClassifications : IClassificationImportGateway
    {
        public volatile bool Changed;
        public Func<Task<string>>? ReadClaimState { get; set; }
        public string? StateBeforeCreate { get; private set; }
        public ConcurrentQueue<(ClassificationEntity Entity, PreparedClassification Entry)> Created { get; } = new();

        public Task<IReadOnlyList<ClassificationRecord>> ReadClassificationsAsync(string realmId, ClassificationEntity entity,
            IReadOnlyList<PreparedClassification> candidates, CancellationToken ct)
        {
            ClassificationRecord[] records =
            [
                new("51", "North", null, "North", true), new(LongParentId, "South", null, "South", true),
                new("53", "Inactive", null, "Inactive", false), new("54", "E", "50", "A:B:C:D:E", true),
                new("55", "Old name", null, Changed ? "New name" : "Old name", true),
                new("56", "Existing", "51", "North:Existing", false),
                new("57", "Late duplicate", null, "Late duplicate", Changed)
            ];
            return Task.FromResult<IReadOnlyList<ClassificationRecord>>(records
                .Where(x => (x.Id != "57" || Changed) && candidates.Any(candidate =>
                    candidate.ParentId == x.Id || (candidate.ParentId == x.ParentId &&
                        candidate.Name.Equals(x.Name, StringComparison.OrdinalIgnoreCase))))
                .ToArray());
        }

        public async Task<string> CreateClassificationAsync(string realmId, ClassificationEntity entity, PreparedClassification entry, CancellationToken ct)
        {
            if (entry.Name == "Unconfirmed") throw new QboUnconfirmedCreateException("unconfirmed-id", "Unconfirmed");
            if (entry.Name == "New root" && ReadClaimState is { } readState) StateBeforeCreate = await readState();
            Created.Enqueue((entity, entry));
            return "qbo-" + entry.RefNumber;
        }
    }
}
