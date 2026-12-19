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

public sealed class LedgerImportApiTests
{
    [Theory]
    [InlineData(LedgerImportEntity.JournalEntry, false)]
    [InlineData(LedgerImportEntity.Deposit, true)]
    public async Task PreviewsGroupedLinesAndOnlyWritesSelectedStillEligibleDocuments(LedgerImportEntity entity, bool workbook)
    {
        const string realm = "ledger-import-realm";
        var journal = entity == LedgerImportEntity.JournalEntry;
        var root = journal ? "/api/imports/journal-entries" : "/api/imports/deposits";
        var otherRoot = journal ? "/api/imports/deposits" : "/api/imports/journal-entries";
        var gateway = new FakeLedger();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<ILedgerImportGateway>().AddSingleton<ILedgerImportGateway>(gateway))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "ledger-importer@example.test");
        using var organization = await client.PostAsJsonAsync("/api/organizations", new { name = "Ledger Imports" });
        organization.EnsureSuccessStatusCode();
        var orgId = (await organization.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        string[] headers = journal
            ? ["RefNumber", "AccountId", "TxnDate", "PostingType", "Amount", "EntityType", "EntityId", "Description", "PrivateNote"]
            : ["RefNumber", "AccountId", "TxnDate", "DepositToAccountId", "Amount", "Description", "PrivateNote"];
        var good = Lines("GOOD", journal ? "4" : "2", contact: journal);
        using var invalid = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook,
            [[.. headers, "LinkedTxn"], [.. good[0], "123"]]);
        using var invalidUpload = await client.PostAsync(root + "/preview", invalid);
        Assert.Equal(HttpStatusCode.BadRequest, invalidUpload.StatusCode);

        var preview = await PreviewAsync([headers, ..good, ..Lines("STALE", "3"), ..Lines("DUP", "2"), ..Lines("LATE-DUP", "2"),
            ..Lines("PRECISION", "2", amount: "25.125"), ..Lines("MISSING", "99"), ..Lines("SKIP", "2"),
            ..Lines("INVALID", journal ? "4" : "2", destination: "2"),
            ..(journal ? Lines("UNBALANCED", "2", secondAmount: "1") : [..Lines("UNDEPOSITED", "6"), ..Lines("NONBANK", "2", destination: "4")])]);
        Assert.Equal(entity.ToString(), Text(preview, "entity"));
        var document = Document(preview, "GOOD");
        Assert.Empty(document.GetProperty("issues").EnumerateArray());
        Assert.Equal(journal ? 25.50m : 51m, document.GetProperty("total").GetDecimal());
        Assert.Equal(new[] { 2, 3 }, document.GetProperty("sourceRows").EnumerateArray().Select(x => x.GetInt32()).ToArray());
        AssertIssue(preview, "DUP", "DUPLICATE_REFERENCE");
        AssertIssue(preview, "PRECISION", "INVALID_AMOUNT");
        AssertIssue(preview, "MISSING", "INVALID_ACCOUNT");
        AssertIssue(preview, "INVALID", journal ? "ENTITY_REQUIRED" : "SAME_DEPOSIT_ACCOUNT");
        AssertIssue(preview, journal ? "UNBALANCED" : "UNDEPOSITED", journal ? "UNBALANCED_JOURNAL" : "UNSUPPORTED_DEPOSIT_ACCOUNT");
        if (!journal) AssertIssue(preview, "NONBANK", "INVALID_DESTINATION");
        Assert.Empty(gateway.Created);

        var jobId = preview.GetProperty("jobId").GetGuid();
        var submit = new SubmitRequest(realm, preview.GetProperty("previewVersion").GetInt32(), ["GOOD", "INVALID"]);
        using var wrongRoute = await client.PostAsJsonAsync($"{otherRoot}/{jobId}/submit", submit);
        Assert.Equal(HttpStatusCode.NotFound, wrongRoute.StatusCode);
        using var blocked = await client.PostAsJsonAsync($"{root}/{jobId}/submit", submit);
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        gateway.Changed = true;
        using var accepted = await client.PostAsJsonAsync($"{root}/{jobId}/submit",
            submit with { RefNumbers = ["good", "STALE", "LATE-DUP"] });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        JsonElement status;
        do
        {
            status = await client.GetFromJsonAsync<JsonElement>(accepted.Headers.Location!, deadline.Token);
            if (Text(status, "status") != "Completed") await Task.Delay(250, deadline.Token);
        } while (Text(status, "status") != "Completed");

        var attempts = status.GetProperty("attempts").EnumerateArray().ToDictionary(row => Text(row, "refNumber")!);
        Assert.Equal("Succeeded", Text(attempts["GOOD"], "state"));
        Assert.Equal("INVALID_ACCOUNT", Text(attempts["STALE"], "errorCode"));
        Assert.Equal("NeedsReview", Text(attempts["LATE-DUP"], "state"));
        Assert.Equal("DUPLICATE_REFERENCE_IN_QBO", Text(attempts["LATE-DUP"], "errorCode"));
        Assert.DoesNotContain("SKIP", attempts.Keys);
        var written = Assert.Single(gateway.Created);
        Assert.Equal(entity, written.Entity);
        Assert.Equal(2, written.Document.Lines.Length);
        Assert.Equal(journal ? "5" : "1", journal ? written.Document.Lines[0].EntityId : written.Document.DepositToAccountId);
        Assert.Contains("\"GOOD\",\"2;3\",\"Succeeded\"", await client.GetStringAsync($"/api/imports/{jobId}/results.csv?realmId={realm}"));

        var duplicate = await PreviewAsync([headers, ..good]);
        using var repeated = await client.PostAsJsonAsync($"{root}/{duplicate.GetProperty("jobId").GetGuid()}/submit",
            new SubmitRequest(realm, duplicate.GetProperty("previewVersion").GetInt32(), ["GOOD"]));
        Assert.Equal(HttpStatusCode.BadRequest, repeated.StatusCode);
        Assert.Contains("already reserved", await repeated.Content.ReadAsStringAsync());

        string[][] Lines(string reference, string account, bool contact = false, string destination = "1", string amount = "25.50", string secondAmount = "25.50") =>
            journal
                ? [[reference, account, "2026-12-14", "Debit", amount, contact ? "Customer" : "", contact ? "5" : "", "First", "Batch memo"],
                    [reference, "2", "", "Credit", secondAmount, "", "", "Second", ""]]
                : [[reference, account, "2026-12-14", destination, amount, "First", "Bank receipt"],
                    [reference, "2", "", "", secondAmount, "Second", ""]];

        async Task<JsonElement> PreviewAsync(string[][] rows)
        {
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook, rows);
            using var response = await client.PostAsync(root + "/preview", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    [Theory]
    [InlineData(LedgerImportEntity.JournalEntry, false)]
    [InlineData(LedgerImportEntity.Deposit, true)]
    public async Task ScheduledLedgerImportUsesSavedMappingAndStopsTheBatchOnValidationErrors(LedgerImportEntity entity, bool workbook)
    {
        const string realm = "scheduled-ledger-realm";
        var journal = entity == LedgerImportEntity.JournalEntry;
        var gateway = new FakeLedger();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<ILedgerImportGateway>().AddSingleton<ILedgerImportGateway>(gateway))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        db.RealmConnections.Add(new RealmConnection { RealmId = realm, OperatorId = "admin" });
        await db.SaveChangesAsync();
        await IntuitTestSession.UseImportOrganizationAsync(factory, client);

        var fields = new Dictionary<string, string>
        {
            ["RefNumber"] = "Batch reference", ["AccountId"] = "Line account", ["TxnDate"] = "Date",
            [journal ? "PostingType" : "DepositToAccountId"] = "Posting or bank", ["Amount"] = "Line amount"
        };
        using var mapping = await client.PostAsJsonAsync("/api/mappings", new MappingRequest(
            realm, "Ledger sheet", fields, Entity: entity.ToString()));
        mapping.EnsureSuccessStatusCode();
        var preset = (await mapping.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var now = DateTimeOffset.UtcNow;
        using var created = await client.PostAsJsonAsync("/api/import-schedules", new CreateImportScheduleRequest(
            "Daily ledger", realm, entity.ToString(), preset, "Daily", "UTC", now.AddHours(1)));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var scheduleId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var path = $"/api/import-schedules/{scheduleId}";

        var headers = fields.Values.ToArray();
        string[] first = ["READY", "2", "2026-12-14", journal ? "Debit" : "1", "25.50"];
        string[] second = ["READY", "2", "", journal ? "Credit" : "", "25.50"];
        string[] invalid = ["INVALID", "99", "2026-12-14", journal ? "Debit" : "1", "25.50"];
        using var mixedFile = await UploadAsync([headers, first, second, invalid]);
        mixedFile.EnsureSuccessStatusCode();
        await MakeDueAsync(now.AddMinutes(-2));
        var failed = await WaitAsync("ValidationFailed");
        var failureId = failed.GetProperty("id").GetGuid();
        var details = await client.GetFromJsonAsync<JsonElement>($"{path}/runs/{failureId}");
        var failure = Assert.Single(details.GetProperty("validation").EnumerateArray());
        Assert.Equal("INVALID", Text(failure, "refNumber"));
        Assert.Empty(gateway.Created);

        using var validFile = await UploadAsync([headers, first, second]);
        validFile.EnsureSuccessStatusCode();
        await MakeDueAsync(now.AddMinutes(-1));
        var completed = await WaitAsync("Completed");
        Assert.Equal(1, completed.GetProperty("succeeded").GetInt32());
        var posted = Assert.Single(gateway.Created);
        Assert.Equal(entity, posted.Entity);
        Assert.Equal("READY", posted.Document.RefNumber);
        Assert.Equal(journal ? 25.50m : 51m, posted.Document.Total);
        Assert.Contains("\"READY\",\"2;3\",\"Succeeded\"", await client.GetStringAsync(Text(completed, "resultsUrl")));

        async Task<HttpResponseMessage> UploadAsync(string[][] rows)
        {
            using var file = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook, rows);
            return await client.PutAsync($"{path}/source", file);
        }

        Task<int> MakeDueAsync(DateTimeOffset at) => db.ImportSchedules.Where(x => x.Id == scheduleId)
            .ExecuteUpdateAsync(x => x.SetProperty(s => s.NextRunAt, at));

        async Task<JsonElement> WaitAsync(string status)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (true)
            {
                var history = await client.GetFromJsonAsync<JsonElement>($"{path}/runs", deadline.Token);
                foreach (var run in history.GetProperty("runs").EnumerateArray())
                    if (Text(run, "status") == status) return run;
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedDepositPreviewsGroupsAndReservesSourcesAcrossSubmissions(bool workbook)
    {
        const string realm = "linked-deposit-realm";
        const string root = "/api/imports/deposits";
        var gateway = new FakeLedger();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<ILedgerImportGateway>().AddSingleton<ILedgerImportGateway>(gateway))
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
            ["BATCH", "Payment", "2026-12-14", "1", "71", "25.50"],
            ["BATCH", "SalesReceipt", "", "", "71", "10.00"],
            ["STALE", "Payment", "2026-12-14", "1", "72", "25.50"],
            ["LATE-DUP", "Payment", "2026-12-14", "1", "78", "25.50"],
            ["USED", "Payment", "2026-12-14", "1", "73", "25.50"],
            ["AMOUNT", "Payment", "2026-12-14", "1", "74", "11.00"],
            ["DUP-1", "Payment", "2026-12-14", "1", "75", "25.50"],
            ["DUP-2", "Payment", "2026-12-14", "1", "75", "25.50"]);
        var batch = Document(preview, "BATCH");
        Assert.Empty(batch.GetProperty("issues").EnumerateArray());
        Assert.Equal(35.50m, batch.GetProperty("total").GetDecimal());
        Assert.Equal(new[] { "Payment", "SalesReceipt" }, batch.GetProperty("lines").EnumerateArray()
            .Select(line => Text(line.GetProperty("linkedTxn"), "type")));
        AssertIssue(preview, "USED", "ALREADY_DEPOSITED");
        AssertIssue(preview, "AMOUNT", "LINKED_AMOUNT_CHANGED");
        AssertIssue(preview, "DUP-1", "DUPLICATE_LINKED_TRANSACTION");
        AssertIssue(preview, "DUP-2", "DUPLICATE_LINKED_TRANSACTION");
        Assert.Empty(gateway.Created);

        var competing = await PreviewAsync(["OTHER", "Payment", "2026-12-14", "1", "71", "25.50"]);
        gateway.Changed = true;
        using var first = await SubmitAsync(preview, "BATCH", "STALE", "LATE-DUP");
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        using var conflict = await SubmitAsync(competing, "OTHER");
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Contains("already reserved", await conflict.Content.ReadAsStringAsync());
        var status = await CompletedAsync(first.Headers.Location!);
        var results = status.GetProperty("attempts").EnumerateArray().ToDictionary(row => Text(row, "refNumber")!);
        Assert.Equal("Succeeded", Text(results["BATCH"], "state"));
        Assert.Equal("ALREADY_DEPOSITED", Text(results["STALE"], "errorCode"));
        Assert.Equal("Failed", Text(results["LATE-DUP"], "state"));
        Assert.Equal("DUPLICATE_REFERENCE_IN_QBO", Text(results["LATE-DUP"], "errorCode"));
        Assert.Single(gateway.Created);

        gateway.Changed = false;
        var retry = await PreviewAsync(["RETRY", "Payment", "2026-12-14", "1", "72", "25.50"],
            ["RETRY", "Payment", "", "", "78", "25.50"]);
        using var accepted = await SubmitAsync(retry, "RETRY");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        await CompletedAsync(accepted.Headers.Location!);
        Assert.Equal(2, gateway.Created.Count);

        var raceA = await PreviewAsync(["RACE-A", "Payment", "2026-12-14", "1", "76", "25.50"]);
        var raceB = await PreviewAsync(["RACE-B", "Payment", "2026-12-14", "1", "76", "25.50"]);
        var race = await Task.WhenAll(SubmitAsync(raceA, "RACE-A"), SubmitAsync(raceB, "RACE-B"));
        try
        {
            var winner = Assert.Single(race, response => response.StatusCode == HttpStatusCode.Accepted);
            Assert.Single(race, response => response.StatusCode == HttpStatusCode.BadRequest);
            await CompletedAsync(winner.Headers.Location!);
            Assert.Equal(3, gateway.Created.Count);
        }
        finally
        {
            foreach (var response in race) response.Dispose();
        }

        var uncertain = await PreviewAsync(["UNCERTAIN", "Payment", "2026-12-14", "1", "77", "25.50"]);
        using var uncertainSubmit = await SubmitAsync(uncertain, "UNCERTAIN");
        Assert.Equal(HttpStatusCode.Accepted, uncertainSubmit.StatusCode);
        var uncertainStatus = await CompletedAsync(uncertainSubmit.Headers.Location!);
        Assert.Equal("NeedsReview", Text(Assert.Single(uncertainStatus.GetProperty("attempts").EnumerateArray()), "state"));
        var uncertainRetry = await PreviewAsync(["UNCERTAIN-RETRY", "Payment", "2026-12-14", "1", "77", "25.50"]);
        using var uncertainConflict = await SubmitAsync(uncertainRetry, "UNCERTAIN-RETRY");
        Assert.Equal(HttpStatusCode.BadRequest, uncertainConflict.StatusCode);
        Assert.Equal(4, gateway.Created.Count);

        async Task<JsonElement> PreviewAsync(params string[][] rows)
        {
            string[] headers = ["RefNumber", "LinkedTxnType", "TxnDate", "DepositToAccountId", "LinkedTxnId", "Amount"];
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook, [headers, .. rows]);
            using var result = await client.PostAsync(root + "/preview", form);
            Assert.True(result.IsSuccessStatusCode, await result.Content.ReadAsStringAsync());
            return await result.Content.ReadFromJsonAsync<JsonElement>();
        }

        Task<HttpResponseMessage> SubmitAsync(JsonElement job, params string[] references) =>
            client.PostAsJsonAsync($"{root}/{job.GetProperty("jobId").GetGuid()}/submit",
                new SubmitRequest(realm, job.GetProperty("previewVersion").GetInt32(), references));

        async Task<JsonElement> CompletedAsync(Uri location)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            while (true)
            {
                var status = await client.GetFromJsonAsync<JsonElement>(location, timeout.Token);
                if (Text(status, "status") == "Completed") return status;
                await Task.Delay(250, timeout.Token);
            }
        }
    }

    private static string? Text(JsonElement value, string key) => value.GetProperty(key).GetString();

    private static JsonElement Document(JsonElement preview, string reference) =>
        preview.GetProperty("documents").EnumerateArray().Single(row => Text(row, "refNumber") == reference);

    private static void AssertIssue(JsonElement preview, string reference, string issue) =>
        Assert.Contains(Document(preview, reference).GetProperty("issues").EnumerateArray(), row => Text(row, "code") == issue);

    private sealed class FakeLedger : ILedgerImportGateway
    {
        public volatile bool Changed;
        public ConcurrentBag<(LedgerImportEntity Entity, PreparedLedgerDocument Document)> Created { get; } = [];

        public Task<string> GetCountryAsync(string realmId, CancellationToken ct) => Task.FromResult("US");

        public Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct) => Task.FromResult(true);

        public Task<IReadOnlyDictionary<string, CatalogAccount>> ReadLedgerAccountsAsync(string realmId, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, CatalogAccount>>(ids.Where(id => id != "99" && (!Changed || id != "3"))
                .ToDictionary(id => id, id => new CatalogAccount(id, "Account " + id, "Account " + id,
                    id switch { "1" => "Bank", "4" => "AccountsReceivable", "6" => "OtherCurrentAsset", _ => "Income" },
                    id == "6" ? "UndepositedFunds" : null)));

        public Task<IReadOnlySet<string>> ReadActiveLedgerContactsAsync(string realmId, ContactEntity entity, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(ids.Where(id => entity == ContactEntity.Customer && id == "5").ToHashSet());

        public Task<IReadOnlyDictionary<DepositSourceLink, DepositSourceState>> ReadDepositSourcesAsync(string realmId,
            IReadOnlySet<DepositSourceLink> links, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<DepositSourceLink, DepositSourceState>>(links.ToDictionary(link => link,
                link => new DepositSourceState(new(2026, 12, 12), link.Type == DepositSourceType.Payment ? 25.50m : 10m,
                    true, link.Id == "73" || (Changed && link.Id == "72"), false)));

        public Task<IReadOnlySet<string>> FindLedgerReferencesAsync(string realmId, LedgerImportEntity entity,
            IReadOnlyList<PreparedLedgerDocument> documents, CancellationToken ct) =>
            Task.FromResult<IReadOnlySet<string>>(documents.Select(x => x.RefNumber)
                .Where(reference => reference == "DUP" || (Changed && reference == "LATE-DUP")).ToHashSet());

        public Task<string> CreateLedgerDocumentAsync(string realmId, LedgerImportEntity entity, PreparedLedgerDocument document, bool useGlobalTax, CancellationToken ct)
        {
            Created.Add((entity, document));
            if (document.Lines.Any(line => line.LinkedTxn?.Id == "77"))
                throw new TimeoutException("QuickBooks did not confirm the create.");
            return Task.FromResult("444");
        }
    }
}
