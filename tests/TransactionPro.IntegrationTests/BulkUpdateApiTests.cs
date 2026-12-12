using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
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

public sealed class BulkUpdateApiTests
{
    [Theory]
    [InlineData(BulkEntity.Invoice)]
    [InlineData(BulkEntity.Bill)]
    public async Task PreviewsConfirmsAndTracksSelectedChanges(BulkEntity entity)
    {
        const string realm = "update-test-realm";
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var qbo = new FakeQbo();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IBulkUpdateGateway>().AddSingleton<IBulkUpdateGateway>(qbo))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "update-owner@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Bulk update tests" });
        created.EnsureSuccessStatusCode();
        var orgId = (await JsonAsync(created)).GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            db.BulkActionJobs.Add(new BulkActionJob { OrganizationId = orgId, RealmId = realm, Entity = entity,
                Status = "Completed", CandidatesJson = "[]", ConfirmedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        using var invalidUpload = MakeUpload(realm, entity, new StringContent("Id,TotalAmt\n1,10"), "invalid.csv");
        using var invalidFile = await client.PostAsync("/api/updates/preview", invalidUpload);
        Assert.Equal(HttpStatusCode.BadRequest, invalidFile.StatusCode);
        using var duplicateUpload = MakeUpload(realm, entity, new StringContent("Id,PrivateNote\n1,first\n1,second"), "duplicate.csv");
        using var duplicateFile = await client.PostAsync("/api/updates/preview", duplicateUpload);
        Assert.Equal(HttpStatusCode.BadRequest, duplicateFile.StatusCode);

        using var upload = MakeChangesUpload(realm, entity);
        using var response = await client.PostAsync("/api/updates/preview", upload);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var preview = await JsonAsync(response);
        var jobId = preview.GetProperty("jobId").GetGuid();
        var path = $"/api/updates/{jobId}";
        var changes = Row(preview, "1").GetProperty("changes");
        Assert.Equal("2027-01-01", changes.GetProperty("dueDate").GetProperty("before").GetString());
        Assert.Equal("2027-01-31", changes.GetProperty("dueDate").GetProperty("after").GetString());
        Assert.Equal(2, Row(preview, "1").GetProperty("sourceRow").GetInt32());
        Assert.Equal("invalid_due_date", Field(Row(preview, "4"), "code"));
        Assert.Equal("no_changes", Field(Row(preview, "5"), "code"));
        Assert.Equal("not_found", Field(Row(preview, "9"), "code"));
        Assert.DoesNotContain("syncToken", preview.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(qbo.Attempts);

        var confirmation = new DeleteConfirmRequest(realm, ["1", "2", "3"], "UPDATE");
        using var wrongPhrase = await client.PostAsJsonAsync(path + "/confirm", confirmation with { Confirmation = "DELETE" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongPhrase.StatusCode);
        using var wrongOperation = await client.PostAsJsonAsync($"/api/deletes/{jobId}/confirm", confirmation with { Confirmation = "DELETE" });
        Assert.Equal(HttpStatusCode.NotFound, wrongOperation.StatusCode);
        using var blocked = await client.PostAsJsonAsync(path + "/confirm", confirmation with { Ids = ["4"] });
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        var historyUrl = $"/api/updates/runs?realmId={realm}";
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>(historyUrl)).GetProperty("runs").EnumerateArray());

        qbo.ChangeSecondRecord();
        using var accepted = await client.PostAsJsonAsync(path + "/confirm", confirmation);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var repeated = await client.PostAsJsonAsync(path + "/confirm", confirmation);
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        JsonElement result;
        do
        {
            result = await client.GetFromJsonAsync<JsonElement>(path, deadline.Token);
            if (Field(result, "status") != "Completed") await Task.Delay(250, deadline.Token);
        } while (Field(result, "status") != "Completed");

        Assert.Equal("Updated", Field(Row(result, "1"), "status"));
        Assert.Equal("changed_since_preview", Field(Row(result, "2"), "code"));
        Assert.Equal("NeedsReview", Field(Row(result, "3"), "status"));
        Assert.Equal("update_outcome_unknown", Field(Row(result, "3"), "code"));
        Assert.Collection(qbo.Attempts, update =>
        {
            Assert.Equal((realm, entity, "1", "5"), (update.Realm, update.Entity, update.Id, update.Version));
            Assert.Equal(new DateOnly(2027, 1, 31), update.Changes.DueDate?.After);
            if (entity == BulkEntity.Bill)
                Assert.Null(update.Changes.PrivateNote);
            else
                Assert.Equal("Agreed extension", update.Changes.PrivateNote?.After);
        }, update =>
        {
            Assert.Equal("3", update.Id);
            Assert.Null(update.Changes.DueDate);
            Assert.Equal("Revised note", update.Changes.PrivateNote?.After);
        });
        var runs = (await client.GetFromJsonAsync<JsonElement>(historyUrl)).GetProperty("runs").EnumerateArray();
        Assert.Equal(jobId, Assert.Single(runs).GetProperty("jobId").GetGuid());
    }

    private static MultipartFormDataContent MakeChangesUpload(string realm, BulkEntity entity)
    {
        if (entity == BulkEntity.Invoice)
            return MakeUpload(realm, entity, new StringContent("Id,DueDate,PrivateNote\n1,2027-01-31,Agreed extension\n" +
                "2,,New note\n3,,Revised note\n4,later,\n5,,Old note\n9,,New note"), "updates.csv");

        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("Instructions");
        var sheet = workbook.AddWorksheet("Updates");
        sheet.Cell("A1").InsertData(new[]
        {
            new[] { "Id", "DueDate", "PrivateNote" }, new[] { "1", "", "" }, new[] { "2", "", "New note" },
            new[] { "3", "", "Revised note" }, new[] { "4", "later", "" }, new[] { "5", "", "Old note" }, new[] { "9", "", "New note" }
        });
        sheet.Cell("B2").Value = new DateTime(2027, 1, 31);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        var upload = MakeUpload(realm, entity, new ByteArrayContent(stream.ToArray()), "updates.xlsx");
        upload.Add(new StringContent("Updates"), "sheetName");
        return upload;
    }

    private static MultipartFormDataContent MakeUpload(string realm, BulkEntity entity, HttpContent file, string name)
    {
        var content = new MultipartFormDataContent();
        content.Add(new StringContent(realm), "realmId");
        content.Add(new StringContent(entity.ToString()), "entity");
        content.Add(file, "file", name);
        return content;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private static string? Field(JsonElement row, string field) => row.GetProperty(field).GetString();
    private static JsonElement Row(JsonElement doc, string id) =>
        doc.GetProperty("rows").EnumerateArray().Single(row => Field(row, "id") == id);

    private sealed class FakeQbo : IBulkUpdateGateway
    {
        private volatile bool secondRecordChanged;
        public ConcurrentQueue<(string Realm, BulkEntity Entity, string Id, string Version, BulkUpdateChanges Changes)> Attempts { get; } = new();

        public void ChangeSecondRecord() => secondRecordChanged = true;

        public Task<IReadOnlyList<UpdateTransaction>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<UpdateTransaction>>(ids.Where(id => id != "9")
                .Select(id => new UpdateTransaction(id, id == "2" && secondRecordChanged ? "6" : "5",
                    "Ref-" + id, new DateOnly(2026, 12, 1), "Test payee", new DateOnly(2027, 1, 1), "Old note")).ToArray());

        public Task UpdateAsync(string realmId, BulkEntity entity, string id, string syncToken, BulkUpdateChanges changes, CancellationToken ct)
        {
            Attempts.Enqueue((realmId, entity, id, syncToken, changes));
            return id == "3" ? Task.FromException(new HttpRequestException("Simulated uncertain outcome")) : Task.CompletedTask;
        }
    }
}
