using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class TimeActivityApiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreviewAndSubmitTimeActivities(bool workbook)
    {
        const string realm = "time-activity-realm";
        const string route = "/api/imports/time-activities";
        var gateway = new FakeTimeActivities();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => services.RemoveAll<ITimeActivityGateway>().AddSingleton<ITimeActivityGateway>(gateway))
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

        var preview = await PreviewAsync(
            Row("EMP", "Employee", "7", "0", "35"),
            Row("VENDOR", "vendor", "7", "2", "0"),
            Row("SKIP", "Employee", "7", "1", "0"),
            Row("STALE", "Vendor", "8", "1", "0"),
            Row("UNCERTAIN", "Vendor", "7", "1", "0"),
            Row("BAD", "Employee", "7", "1", "60"),
            Row("MISSING", "Employee", "99", "1", "0"),
            Row("WRONG-TYPE", "Employee", "8", "1", "0"),
            Row("DUP", "Employee", "7", "1", "0"),
            Row("dup", "Employee", "7", "2", "0"),
            Row("OVER-LIMIT", "Employee", "7", "8761", "0"),
            Row("LIMIT-PLUS-MINUTE", "Employee", "7", "8760", "1"),
            Row("AT-LIMIT", "Employee", "7", "8760", "0"),
            Row("EXPIRED", "Vendor", "9", "1", "0"));
        Assert.Equal("TimeActivity", ReadText(preview, "entity"));
        var documents = preview.GetProperty("documents").EnumerateArray().ToDictionary(x => ReadText(x, "refNumber")!);
        Assert.Equal(35, documents["EMP"].GetProperty("minutes").GetInt32());
        Assert.Equal("Vendor", ReadText(documents["VENDOR"], "nameOf"));
        AssertIssue("BAD", "INVALID_DURATION", 7);
        AssertIssue("MISSING", "INACTIVE_WORKER", 8);
        AssertIssue("WRONG-TYPE", "INACTIVE_WORKER", 9);
        AssertIssue("DUP", "DUPLICATE_REFERENCE", 10);
        AssertIssue("OVER-LIMIT", "INVALID_DURATION", 12);
        AssertIssue("LIMIT-PLUS-MINUTE", "INVALID_DURATION", 13);
        Assert.Empty(documents["AT-LIMIT"].GetProperty("issues").EnumerateArray());
        Assert.Empty(gateway.Created);

        using var invalid = await SubmitAsync(preview, "EMP", "BAD");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        gateway.VendorEightInactive = true;
        gateway.ExpireClaim = async () =>
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.InvoiceAttempts.Where(attempt => attempt.RefNumber == "EXPIRED")
                .ExecuteUpdateAsync(setters => setters.SetProperty(attempt => attempt.ClaimedAt, DateTimeOffset.UtcNow.AddMinutes(-6)));
        };
        using var accepted = await SubmitAsync(preview, "emp", "VENDOR", "STALE", "UNCERTAIN", "EXPIRED");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        JsonElement status;
        do
        {
            status = await client.GetFromJsonAsync<JsonElement>(accepted.Headers.Location!, deadline.Token);
            if (ReadText(status, "status") != "Completed") await Task.Delay(250, deadline.Token);
        } while (ReadText(status, "status") != "Completed");
        var attempts = status.GetProperty("attempts").EnumerateArray().ToDictionary(x => ReadText(x, "refNumber")!);
        Assert.Equal("Succeeded", ReadText(attempts["EMP"], "state"));
        Assert.Equal("Succeeded", ReadText(attempts["VENDOR"], "state"));
        Assert.Equal("INACTIVE_WORKER", ReadText(attempts["STALE"], "errorCode"));
        Assert.Equal("NeedsReview", ReadText(attempts["UNCERTAIN"], "state"));
        Assert.Equal("unconfirmed-id", ReadText(attempts["UNCERTAIN"], "qboId"));
        Assert.Equal("WORKER_INTERRUPTED", ReadText(attempts["EXPIRED"], "errorCode"));
        Assert.Equal(new[] { "EMP", "VENDOR" }, gateway.Created.Select(x => x.RefNumber).Order());
        using var repeated = await SubmitAsync(preview, "emp", "VENDOR", "STALE", "UNCERTAIN", "EXPIRED");
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);
        Assert.Equal(2, gateway.Created.Count);
        Assert.Contains("\"EMP\",\"2\",\"Succeeded\"", await client.GetStringAsync(
            $"/api/imports/{preview.GetProperty("jobId").GetGuid()}/results.csv?realmId={realm}"));

        var duplicate = await PreviewAsync(Row("uncertain", "Vendor", "7", "1", "0"));
        using var reserved = await SubmitAsync(duplicate, "uncertain");
        Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);
        Assert.Contains("already reserved", await reserved.Content.ReadAsStringAsync());

        static string[] Row(string reference, string nameOf, string workerId, string hours, string minutes) =>
            [reference, nameOf, "2026-12-14", workerId, hours, minutes, "Site visit"];

        async Task<JsonElement> PreviewAsync(params string[][] rows)
        {
            string[] headers = ["RefNumber", "NameOf", "TxnDate", "WorkerId", "Hours", "Minutes", "Description"];
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook, [headers, ..rows]);
            using var response = await client.PostAsync(route + "/preview", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        Task<HttpResponseMessage> SubmitAsync(JsonElement job, params string[] refs) => client.PostAsJsonAsync(
            $"{route}/{job.GetProperty("jobId").GetGuid()}/submit", new SubmitRequest(realm, job.GetProperty("previewVersion").GetInt32(), refs));

        void AssertIssue(string reference, string code, int row)
        {
            var issue = Assert.Single(documents[reference].GetProperty("issues").EnumerateArray());
            Assert.Equal(code, ReadText(issue, "code"));
            Assert.Contains(row, issue.GetProperty("rows").EnumerateArray().Select(x => x.GetInt32()));
        }
    }

    private static string? ReadText(JsonElement row, string name) => row.GetProperty(name).GetString();

    private sealed class FakeTimeActivities : ITimeActivityGateway
    {
        public bool VendorEightInactive { get; set; }
        public Func<Task>? ExpireClaim { get; set; }
        public ConcurrentQueue<PreparedTimeActivity> Created { get; } = new();

        public async Task<IReadOnlySet<string>> ReadActiveWorkersAsync(string realmId, TimeWorkerType workerType, string[] ids, CancellationToken ct)
        {
            if (ids.Contains("9") && ExpireClaim is { } expire) await expire();
            return ids.Where(id => id == "7" ||
                (workerType == TimeWorkerType.Vendor && (id == "9" || (id == "8" && !VendorEightInactive)))).ToHashSet();
        }

        public Task<string> CreateTimeActivityAsync(string realmId, PreparedTimeActivity activity, CancellationToken ct)
        {
            if (activity.RefNumber == "UNCERTAIN") throw new QboUnconfirmedCreateException("unconfirmed-id", "Unconfirmed");
            Created.Enqueue(activity);
            return Task.FromResult("qbo-" + activity.RefNumber);
        }
    }
}
