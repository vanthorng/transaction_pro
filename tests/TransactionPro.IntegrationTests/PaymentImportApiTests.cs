using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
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

    private static string? Text(JsonElement row, string field) => row.GetProperty(field).GetString();
    private static JsonElement Document(JsonElement preview, string reference) =>
        preview.GetProperty("documents").EnumerateArray().Single(row => Text(row, "refNumber") == reference);
    private static void AssertIssue(JsonElement preview, string reference, string code) =>
        Assert.Contains(Document(preview, reference).GetProperty("issues").EnumerateArray(), issue => Text(issue, "code") == code);

    private sealed class FakePayments : IPaymentImportGateway
    {
        public volatile bool Changed;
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
            Task.FromResult(reference == "DUP" || (Changed && reference == "LATE-DUP"));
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
