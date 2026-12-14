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

public sealed class PaymentImportApiTests
{
    [Theory]
    [InlineData(PaymentImportEntity.Payment, false)]
    [InlineData(PaymentImportEntity.BillPayment, true)]
    public async Task ValidatesPaymentPreviewsAndRecordsOnlySelectedEligibleRows(PaymentImportEntity entity, bool workbook)
    {
        const string realm = "payment-import-realm";
        var receipt = entity == PaymentImportEntity.Payment;
        var root = receipt ? "/api/imports/payments" : "/api/imports/bill-payments";
        var other = receipt ? "/api/imports/bill-payments" : "/api/imports/payments";
        var gateway = new FakePayments();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IPaymentImportGateway>().AddSingleton<IPaymentImportGateway>(gateway))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "payment-importer@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Payment imports" });
        created.EnsureSuccessStatusCode();
        var orgId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        string[] headers = ["RefNumber", receipt ? "InvoiceId" : "BillId", "TxnDate",
            receipt ? "CustomerId" : "VendorId", "AccountId", "Amount", "PrivateNote"];
        static string[] Row(string number, string target, string party = "5", string account = "8", string amount = "25.50") =>
            [number, target, "2026-12-12", party, account, amount, "Payment made outside QuickBooks"];
        using var invalid = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook,
            [[..headers, "ProcessPayment"], [..Row("INVALID", "12"), "true"]]);
        using var rejectedFile = await client.PostAsync(root + "/preview", invalid);
        Assert.Equal(HttpStatusCode.BadRequest, rejectedFile.StatusCode);

        var preview = await PreviewAsync([headers, Row("GOOD", "12"), Row("STALE", "13"), Row("DUP", "14"),
            Row("OTHER-PAYEE", "15", party: "6"), Row("OVER", "16", amount: "101"), Row("ACCOUNT", "17", account: "9"),
            Row("TARGET1", "18"), Row("TARGET2", "18"), Row("REPEAT", "19"), Row("repeat", "20"),
            Row("MISSING", "99"), Row("PRECISION", "21", amount: "0.005"), Row("LATE-DUP", "22")]);
        Assert.Equal(entity.ToString(), Text(preview, "entity"));
        Assert.DoesNotContain("syncToken", preview.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Document(preview, "GOOD").GetProperty("issues").EnumerateArray());
        Assert.Equal(100m, Document(preview, "GOOD").GetProperty("openBalance").GetDecimal());
        AssertIssue(preview, "DUP", "DUPLICATE_PAYMENT");
        AssertIssue(preview, "OTHER-PAYEE", "PAYEE_MISMATCH");
        AssertIssue(preview, "OVER", "AMOUNT_EXCEEDS_BALANCE");
        AssertIssue(preview, "ACCOUNT", "INVALID_ACCOUNT");
        AssertIssue(preview, "TARGET1", "DUPLICATE_TARGET");
        AssertIssue(preview, "TARGET2", "DUPLICATE_TARGET");
        AssertIssue(preview, "REPEAT", "DUPLICATE_REFERENCE");
        AssertIssue(preview, "MISSING", "DOCUMENT_NOT_FOUND");
        AssertIssue(preview, "PRECISION", "INVALID_AMOUNT");
        Assert.Empty(gateway.Created);

        var competing = await PreviewAsync([headers, Row("COMPETING", "12")]);
        var id = preview.GetProperty("jobId").GetGuid();
        var version = preview.GetProperty("previewVersion").GetInt32();
        var submit = new SubmitRequest(realm, version, ["GOOD", "OVER"]);
        using var wrongType = await client.PostAsJsonAsync($"{other}/{id}/submit", submit);
        Assert.Equal(HttpStatusCode.NotFound, wrongType.StatusCode);
        using var blocked = await client.PostAsJsonAsync($"{root}/{id}/submit", submit);
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);

        gateway.Changed = true;
        using var accepted = await client.PostAsJsonAsync($"{root}/{id}/submit",
            submit with { RefNumbers = ["good", "STALE", "LATE-DUP"] });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        try
        {
            await gateway.FirstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using var conflict = await client.PostAsJsonAsync($"{root}/{competing.GetProperty("jobId").GetGuid()}/submit",
                new SubmitRequest(realm, competing.GetProperty("previewVersion").GetInt32(), ["COMPETING"]));
            Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
            Assert.Contains("already reserved", await conflict.Content.ReadAsStringAsync());
        }
        finally
        {
            gateway.ReleaseFirstWrite.TrySetResult();
        }

        var status = await WaitAsync(accepted.Headers.Location!);
        var attempts = status.GetProperty("attempts").EnumerateArray().ToDictionary(row => Text(row, "refNumber")!);
        Assert.Equal("Succeeded", Text(attempts["GOOD"], "state"));
        Assert.Equal("PAYMENT_PREVIEW_STALE", Text(attempts["STALE"], "errorCode"));
        Assert.Equal("NeedsReview", Text(attempts["LATE-DUP"], "state"));
        Assert.Equal("DUPLICATE_PAYMENT", Text(attempts["LATE-DUP"], "errorCode"));
        var first = Assert.Single(gateway.Created);
        Assert.Equal(entity, first.Entity);
        Assert.Equal("12", first.Payment.DocumentId);
        Assert.Equal(25.50m, first.Payment.Amount);
        Assert.Equal(receipt ? null : "10", first.Payment.Target!.PayableAccountId);
        Assert.Contains("\"GOOD\",\"2\",\"Succeeded\"", await client.GetStringAsync($"/api/imports/{id}/results.csv?realmId={realm}"));

        var later = await PreviewAsync([headers, Row("NEXT", "12")]);
        Assert.Equal(74.50m, Document(later, "NEXT").GetProperty("openBalance").GetDecimal());
        using var second = await client.PostAsJsonAsync($"{root}/{later.GetProperty("jobId").GetGuid()}/submit",
            new SubmitRequest(realm, later.GetProperty("previewVersion").GetInt32(), ["NEXT"]));
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
        var secondStatus = await WaitAsync(second.Headers.Location!);
        Assert.Equal("Succeeded", Text(Assert.Single(secondStatus.GetProperty("attempts").EnumerateArray()), "state"));
        Assert.Equal(2, gateway.Created.Count);

        async Task<JsonElement> PreviewAsync(string[][] rows)
        {
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook, rows);
            using var response = await client.PostAsync(root + "/preview", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task<JsonElement> WaitAsync(Uri url)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (true)
            {
                var job = await client.GetFromJsonAsync<JsonElement>(url, deadline.Token);
                if (Text(job, "status") == "Completed") return job;
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    [Theory]
    [InlineData(PaymentImportEntity.Payment, false)]
    [InlineData(PaymentImportEntity.BillPayment, true)]
    public async Task ScheduledPaymentsUseSavedMappingsAndReportValidationAndWriteOutcomes(PaymentImportEntity entity, bool workbook)
    {
        const string realm = "scheduled-payment-realm";
        var receipt = entity == PaymentImportEntity.Payment;
        var gateway = new FakePayments { DuplicateOnRecheck = true };
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IPaymentImportGateway>().AddSingleton<IPaymentImportGateway>(gateway))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "payment-scheduler@example.test");
        using var org = await client.PostAsJsonAsync("/api/organizations", new { name = "Scheduled payments" });
        org.EnsureSuccessStatusCode();
        var orgId = (await org.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
        await db.SaveChangesAsync();
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var fields = new Dictionary<string, string>
        {
            ["RefNumber"] = "Reference", [receipt ? "InvoiceId" : "BillId"] = "Document",
            ["TxnDate"] = "Paid on", [receipt ? "CustomerId" : "VendorId"] = "Party",
            ["AccountId"] = "Ledger account", ["Amount"] = "Amount paid"
        };
        var mapping = new MappingRequest(realm, "Payment spreadsheet", fields, null, entity.ToString());
        var missing = new Dictionary<string, string>(fields);
        missing.Remove("Amount");
        using var incomplete = await client.PostAsJsonAsync("/api/mappings", mapping with { Fields = missing });
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        using var unsupported = await client.PostAsJsonAsync("/api/mappings", mapping with
        {
            Fields = new(fields) { ["ProcessPayment"] = "Charge" }
        });
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        using var save = await client.PostAsJsonAsync("/api/mappings", mapping);
        save.EnsureSuccessStatusCode();
        var preset = (await save.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var now = DateTimeOffset.UtcNow;
        var create = new CreateImportScheduleRequest("Daily payments", realm, entity.ToString(), preset, "Daily", "Asia/Phnom_Penh", now.AddHours(1));
        using var wrongType = await client.PostAsJsonAsync("/api/import-schedules", create with { Entity = receipt ? "BillPayment" : "Payment" });
        Assert.Equal(HttpStatusCode.NotFound, wrongType.StatusCode);
        using var scheduled = await client.PostAsJsonAsync("/api/import-schedules", create);
        Assert.Equal(HttpStatusCode.Created, scheduled.StatusCode);
        var scheduleId = (await scheduled.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var root = $"/api/import-schedules/{scheduleId}";
        await db.MappingPresets.Where(x => x.Id == preset).ExecuteUpdateAsync(x => x.SetProperty(p => p.FieldsJson, "{}"));

        var headers = fields.Values.ToArray();
        static string[] Row(string reference, string id, string amount = "25.50") =>
            [reference, id, "2026-12-12", "5", "8", amount];
        using var unmapped = await UploadAsync([[..headers, "Unmapped"], [..Row("A", "12"), "value"]]);
        Assert.Equal(HttpStatusCode.BadRequest, unmapped.StatusCode);
        using var oversized = await UploadAsync([headers, ..Enumerable.Range(1, PreviewPaymentImports.MaxRows + 1)
            .Select(i => Row($"ROW-{i}", i.ToString()))]);
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);

        using var mixed = await UploadAsync([headers, Row("READY", "12"), Row("DUP", "13"), Row("OVER", "14", "110")]);
        mixed.EnsureSuccessStatusCode();
        Assert.Empty(gateway.Created);
        await MakeDueAsync(now.AddMinutes(-3));
        var failed = await AwaitRunAsync("ValidationFailed");
        var failureId = failed.GetProperty("id").GetGuid();
        var detail = await client.GetFromJsonAsync<JsonElement>($"{root}/runs/{failureId}");
        var errors = detail.GetProperty("validation").EnumerateArray().ToDictionary(x => Text(x, "refNumber")!);
        Assert.Equal(2, errors.Count);
        AssertValidation("DUP", "DUPLICATE_PAYMENT", 3);
        AssertValidation("OVER", "AMOUNT_EXCEEDS_BALANCE", 4);
        Assert.Empty(gateway.Created);

        var failedJob = failed.GetProperty("importJobId").GetGuid();
        var importPath = receipt ? "payments" : "bill-payments";
        using var manualSubmit = await client.PostAsJsonAsync($"/api/imports/{importPath}/{failedJob}/submit",
            new SubmitRequest(realm, 1, ["READY"]));
        Assert.Equal(HttpStatusCode.BadRequest, manualSubmit.StatusCode);

        using var ready = await UploadAsync([headers, Row("READY", "12"), Row("LATE-DUP", "15")]);
        ready.EnsureSuccessStatusCode();
        await MakeDueAsync(now.AddMinutes(-2));
        var completed = await AwaitRunAsync("CompletedWithIssues");
        Assert.Equal(1, completed.GetProperty("succeeded").GetInt32());
        Assert.Equal(1, completed.GetProperty("needsReview").GetInt32());
        var job = await client.GetFromJsonAsync<JsonElement>(Text(completed, "jobUrl"));
        Assert.Equal(entity.ToString(), Text(job, "entity"));
        var result = await client.GetStringAsync(Text(completed, "resultsUrl"));
        Assert.Contains("\"READY\",\"2\",\"Succeeded\"", result);
        Assert.Contains("\"LATE-DUP\",\"3\",\"NeedsReview\"", result);
        var written = Assert.Single(gateway.Created);
        Assert.Equal(entity, written.Entity);
        Assert.Equal("READY", written.Payment.RefNumber);
        Assert.Equal(25.50m, written.Payment.Amount);

        await MakeDueAsync(now.AddMinutes(-1));
        await AwaitRunAsync("NoSource");
        Assert.Single(gateway.Created);
        Assert.False(await db.ImportScheduleRuns.AnyAsync(x => x.ScheduleId == scheduleId && x.SourceBytes != null));

        void AssertValidation(string reference, string code, int row)
        {
            var issue = Assert.Single(errors[reference].GetProperty("issues").EnumerateArray());
            Assert.Equal(code, Text(issue, "code"));
            Assert.Equal(row, Assert.Single(issue.GetProperty("rows").EnumerateArray()).GetInt32());
        }

        async Task<HttpResponseMessage> UploadAsync(string[][] rows)
        {
            using var file = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook, rows);
            return await client.PutAsync(root + "/source", file);
        }

        async Task MakeDueAsync(DateTimeOffset at) =>
            await db.ImportSchedules.Where(x => x.Id == scheduleId).ExecuteUpdateAsync(x => x.SetProperty(s => s.NextRunAt, at));

        async Task<JsonElement> AwaitRunAsync(string status)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (true)
            {
                var history = await client.GetFromJsonAsync<JsonElement>(root + "/runs", deadline.Token);
                foreach (var run in history.GetProperty("runs").EnumerateArray())
                    if (Text(run, "status") == status) return run;
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    private static string? Text(JsonElement row, string field) => row.GetProperty(field).GetString();
    private static JsonElement Document(JsonElement preview, string reference) =>
        preview.GetProperty("documents").EnumerateArray().Single(row => Text(row, "refNumber") == reference);
    private static void AssertIssue(JsonElement preview, string reference, string code) =>
        Assert.Contains(Document(preview, reference).GetProperty("issues").EnumerateArray(), issue => Text(issue, "code") == code);

    private sealed class FakePayments : IPaymentImportGateway
    {
        public volatile bool Changed;
        public bool DuplicateOnRecheck { get; init; }
        private int lateDuplicateChecks;
        public TaskCompletionSource FirstWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<(PaymentImportEntity Entity, PreparedPayment Payment)> Created { get; } = new();

        public Task<bool> IsSingleCurrencyAsync(string realmId, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> IsPaymentAccountEligibleAsync(string realmId, PaymentImportEntity entity, string id, CancellationToken ct) =>
            Task.FromResult(id == "8");
        public Task<PaymentTarget?> ReadPaymentTargetAsync(string realmId, PaymentImportEntity entity, string id, CancellationToken ct)
        {
            var applied = Created.Where(row => row.Payment.DocumentId == id).ToArray();
            var version = id == "13" && Changed ? "changed" : applied.Length.ToString();
            return Task.FromResult<PaymentTarget?>(id == "99" ? null : new("5", version,
                100m - applied.Sum(row => row.Payment.Amount), entity == PaymentImportEntity.BillPayment ? "10" : null));
        }
        public Task<bool> PaymentReferenceExistsAsync(string realmId, PaymentImportEntity entity, string payeeId, string reference, CancellationToken ct) =>
            Task.FromResult(reference == "DUP" ||
                (reference == "LATE-DUP" && (Changed || (DuplicateOnRecheck && Interlocked.Increment(ref lateDuplicateChecks) > 1))));
        public async Task<string> CreateRecordedPaymentAsync(string realmId, PaymentImportEntity entity, PreparedPayment payment, CancellationToken ct)
        {
            if (payment.RefNumber == "GOOD")
            {
                FirstWriteStarted.TrySetResult();
                await ReleaseFirstWrite.Task.WaitAsync(ct);
            }
            Created.Enqueue((entity, payment));
            return "qbo-payment-" + Created.Count;
        }
    }
}
