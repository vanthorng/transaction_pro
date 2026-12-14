using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class ContactImportApiTests
{
    [Theory]
    [InlineData("customers", "Customer", false)]
    [InlineData("vendors", "Vendor", true)]
    public async Task ValidatesAndCreatesOnlySelectedContacts(string resource, string entity, bool xlsx)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var gateway = new FakeContacts();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services =>
            {
                services.RemoveAll<IContactGateway>();
                services.AddSingleton<IContactGateway>(gateway);
            })
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, $"{resource}@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Contacts workspace" });
        created.EnsureSuccessStatusCode();
        using var org = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = org.RootElement.GetProperty("id").GetGuid();
        const string realmId = "contact-realm";
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realmId, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var rows = new[]
        {
            new[] { "DisplayName", "CompanyName", xlsx ? "PrimaryEmail" : "Email", "Currency" },
            ["", "New contact", "new@example.test", ""],
            ["Existing employee", "", "", ""],
            ["Same name", "", "", ""],
            ["same NAME", "", "", ""],
            ["Bad email", "", "broken", ""],
            ["Late conflict", "", "", ""],
            ["Has currency", "", "", "USD"]
        };
        using var content = new MultipartFormDataContent();
        content.Add(new StringContent(realmId), "realmId");
        if (xlsx)
        {
            using var book = new XLWorkbook();
            book.AddWorksheet("Instructions");
            var sheet = book.AddWorksheet("Vendors");
            for (var row = 0; row < rows.Length; row++)
                for (var column = 0; column < rows[row].Length; column++)
                    sheet.Cell(row + 1, column + 1).Value = rows[row][column];
            using var stream = new MemoryStream();
            book.SaveAs(stream);
            content.Add(new StringContent("Vendors"), "sheetName");
            content.Add(new ByteArrayContent(stream.ToArray()), "file", "contacts.xlsx");
        }
        else
            content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(string.Join("\n", rows.Select(row => string.Join(',', row))))),
                "file", "contacts.csv");

        using var preview = await client.PostAsync($"/api/imports/{resource}/preview", content);
        preview.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await preview.Content.ReadAsStringAsync());
        var result = json.RootElement;
        var jobId = result.GetProperty("jobId").GetGuid();
        var version = result.GetProperty("previewVersion").GetInt32();
        var contacts = result.GetProperty("contacts").EnumerateArray().ToDictionary(x => x.GetProperty("displayName").GetString()!);
        Assert.Equal(entity, result.GetProperty("entity").GetString());
        Assert.Equal(6, contacts.Count);
        Assert.Equal(new[] { 4, 5 }, contacts["Same name"].GetProperty("sourceRows").EnumerateArray().Select(x => x.GetInt32()));
        AssertIssue("Same name", "DUPLICATE_NAME_IN_FILE");
        AssertIssue("Existing employee", "DUPLICATE_NAME_IN_QBO");
        AssertIssue("Bad email", "EMAIL_INVALID");
        AssertIssue("Has currency", "UNSUPPORTED_ACCOUNTING_FIELD");
        Assert.Empty(gateway.Created);

        void AssertIssue(string name, string code) => Assert.Contains(contacts[name].GetProperty("issues").EnumerateArray(),
            issue => issue.GetProperty("code").GetString() == code);

        var other = resource == "customers" ? "vendors" : "customers";
        var request = new ContactSubmitRequest(realmId, version, ["New contact", "Same name"]);
        using var wrongEntity = await client.PostAsJsonAsync($"/api/imports/{other}/{jobId}/submit", request);
        Assert.Equal(HttpStatusCode.NotFound, wrongEntity.StatusCode);
        using var invalid = await client.PostAsJsonAsync($"/api/imports/{resource}/{jobId}/submit", request);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        gateway.LateConflict = true;
        using var submitted = await client.PostAsJsonAsync($"/api/imports/{resource}/{jobId}/submit",
            request with { DisplayNames = ["new CONTACT", "Late conflict"] });
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);

        string? status = null;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(300);
            using var job = JsonDocument.Parse(await client.GetStringAsync(submitted.Headers.Location));
            status = job.RootElement.GetProperty("status").GetString();
            if (status == "Completed") break;
        }
        Assert.Equal("Completed", status);
        var contact = Assert.Single(gateway.Created);
        Assert.Equal(entity, contact.Type.ToString());
        Assert.Equal("New contact", contact.Details.DisplayName);
        Assert.Equal("new@example.test", contact.Details.Email);
        var results = await client.GetStringAsync($"/api/imports/{jobId}/results.csv?realmId={realmId}");
        Assert.Contains("\"New contact\",\"2\",\"Succeeded\",\"qbo-contact\"", results);
        Assert.Contains("\"Late conflict\",\"7\",\"NeedsReview\",\"\",\"DUPLICATE_NAME_IN_QBO\"", results);

        using var second = new MultipartFormDataContent();
        second.Add(new StringContent(realmId), "realmId");
        second.Add(new StringContent("true"), "ignoreUnsupportedFields");
        second.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("DisplayName,Currency\nNew contact,USD\n")), "file", "new.csv");
        using var otherPreview = await client.PostAsync($"/api/imports/{other}/preview", second);
        otherPreview.EnsureSuccessStatusCode();
        using var otherJson = JsonDocument.Parse(await otherPreview.Content.ReadAsStringAsync());
        var otherBody = otherJson.RootElement;
        Assert.Equal(0, otherBody.GetProperty("contacts")[0].GetProperty("issues")[0].GetProperty("severity").GetInt32());
        using var reserved = await client.PostAsJsonAsync($"/api/imports/{other}/{otherBody.GetProperty("jobId").GetGuid()}/submit",
            request with { DisplayNames = ["New contact"], PreviewVersion = otherBody.GetProperty("previewVersion").GetInt32() });
        Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);
        Assert.Contains("already reserved", await reserved.Content.ReadAsStringAsync());
        Assert.Single(gateway.Created);
    }

    private sealed class FakeContacts : IContactGateway
    {
        public volatile bool LateConflict;
        public ConcurrentBag<(ContactEntity Type, ContactDetails Details)> Created { get; } = [];

        public Task<IReadOnlyList<ContactConflict>> FindConflictsAsync(string realmId, IReadOnlyList<string> displayNames,
            CancellationToken ct) => Task.FromResult<IReadOnlyList<ContactConflict>>(displayNames.SelectMany(name => name switch
            {
                "Existing employee" => new[] { new ContactConflict("Employee", name) },
                "Late conflict" when LateConflict => [new ContactConflict("Vendor", name)],
                _ => []
            }).ToArray());

        public Task<string> CreateContactAsync(string realmId, ContactEntity entity, ContactDetails details, CancellationToken ct)
        {
            Created.Add((entity, details));
            return Task.FromResult("qbo-contact");
        }
    }
}
