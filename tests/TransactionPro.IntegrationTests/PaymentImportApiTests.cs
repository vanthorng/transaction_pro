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
    [InlineData(PaymentImportEntity.Payment, true)]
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

        var preview = await PreviewAsync([headers, Row("GOOD", "12"),
            ..(receipt ? new[] { new[] { "good", "24", "", "", "", "25.50", "" } } : []),
            Row("STALE", receipt ? "23" : "13"), ..(receipt ? new[] { Row("STALE", "13") } : []),
            Row("DUP", "14"),
            Row("OTHER-PAYEE", "15", party: "6"), Row("OVER", "16", amount: "101"), Row("ACCOUNT", "17", account: "9"),
            Row("TARGET1", "18"), Row("TARGET2", "18"), Row("REPEAT", "19"), Row("repeat", "20", party: "6"),
            Row("MISSING", "99"), Row("PRECISION", "21", amount: "0.005"), Row("LATE-DUP", "22"),
            ..(receipt ? new[] { Row("ALLOC-OVER", "25", amount: "10"), Row("ALLOC-OVER", "26", amount: "101"),
                Row("BAD-AMOUNT", "27", amount: "0"), Row("BAD-AMOUNT", "28", amount: "10") } : [])]);
        Assert.Equal(entity.ToString(), Text(preview, "entity"));
        Assert.DoesNotContain("syncToken", preview.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Document(preview, "GOOD").GetProperty("issues").EnumerateArray());
        if (receipt)
        {
            var payment = Document(preview, "GOOD");
            Assert.Equal(51m, payment.GetProperty("amount").GetDecimal());
            var allocations = payment.GetProperty("allocations").EnumerateArray().ToArray();
            Assert.Equal(new[] { "12", "24" }, allocations.Select(row => Text(row, "invoiceId")));
            Assert.All(allocations, row =>
            {
                Assert.Equal(25.50m, row.GetProperty("amount").GetDecimal());
                Assert.Equal(100m, row.GetProperty("openBalance").GetDecimal());
            });
            Assert.Equal(new[] { 2, 3 }, allocations.Select(row => row.GetProperty("sourceRow").GetInt32()));
            var over = Document(preview, "ALLOC-OVER");
            var overIssue = Assert.Single(over.GetProperty("issues").EnumerateArray());
            Assert.Equal("AMOUNT_EXCEEDS_BALANCE", Text(overIssue, "code"));
            Assert.Equal(over.GetProperty("allocations")[1].GetProperty("sourceRow").GetInt32(),
                Assert.Single(overIssue.GetProperty("rows").EnumerateArray()).GetInt32());
            var badAmount = Document(preview, "BAD-AMOUNT");
            AssertIssue(preview, "BAD-AMOUNT", "INVALID_AMOUNT");
            Assert.Equal(100m, badAmount.GetProperty("allocations")[1].GetProperty("openBalance").GetDecimal());
        }
        else Assert.Equal(100m, Document(preview, "GOOD").GetProperty("openBalance").GetDecimal());
        AssertIssue(preview, "DUP", "DUPLICATE_PAYMENT");
        AssertIssue(preview, "OTHER-PAYEE", "PAYEE_MISMATCH");
        AssertIssue(preview, "OVER", "AMOUNT_EXCEEDS_BALANCE");
        AssertIssue(preview, "ACCOUNT", "INVALID_ACCOUNT");
        AssertIssue(preview, "TARGET1", "DUPLICATE_TARGET");
        AssertIssue(preview, "TARGET2", "DUPLICATE_TARGET");
        AssertIssue(preview, "REPEAT", "CONFLICTING_HEADER");
        AssertIssue(preview, "MISSING", "DOCUMENT_NOT_FOUND");
        AssertIssue(preview, "PRECISION", "INVALID_AMOUNT");
        Assert.Empty(gateway.Created);

        var competing = await PreviewAsync([headers, Row("COMPETING", receipt ? "24" : "12")]);
        var id = preview.GetProperty("jobId").GetGuid();
        var version = preview.GetProperty("previewVersion").GetInt32();
        var submit = new SubmitRequest(realm, version, ["GOOD", receipt ? "ALLOC-OVER" : "OVER"]);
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
        if (!receipt)
        {
            Assert.Equal("12", first.Payment.DocumentId);
            Assert.Equal("10", first.Payment.Target!.PayableAccountId);
        }
        Assert.Equal(receipt ? 51m : 25.50m, first.Payment.Amount);
        Assert.Contains(receipt ? "\"GOOD\",\"2;3\",\"Succeeded\"" : "\"GOOD\",\"2\",\"Succeeded\"",
            await client.GetStringAsync($"/api/imports/{id}/results.csv?realmId={realm}"));

        var later = await PreviewAsync([headers, Row("NEXT", receipt ? "24" : "12")]);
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
        if (!receipt)
        {
            fields["PayType"] = "Funding";
            fields["VendorCreditId"] = "Credit ID";
            fields["CreditAmount"] = "Credit used";
        }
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
        string[] Row(string reference, string id, string amount = "25.50") =>
            [reference, id, "2026-12-12", "5", receipt ? "8" : "9", amount, ..(receipt ? Array.Empty<string>() : ["CreditCard", id == "12" ? "71" : "7" + id, "10"])];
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

        using var ready = await UploadAsync([headers, Row("READY", "12"),
            ..(receipt ? new[] { new[] { "READY", "16", "", "", "", "20.00" } } : []),
            Row("LATE-DUP", "15")]);
        ready.EnsureSuccessStatusCode();
        await MakeDueAsync(now.AddMinutes(-2));
        var completed = await AwaitRunAsync("CompletedWithIssues");
        Assert.Equal(1, completed.GetProperty("succeeded").GetInt32());
        Assert.Equal(receipt ? 1 : 0, completed.GetProperty("needsReview").GetInt32());
        var job = await client.GetFromJsonAsync<JsonElement>(Text(completed, "jobUrl"));
        Assert.Equal(entity.ToString(), Text(job, "entity"));
        var result = await client.GetStringAsync(Text(completed, "resultsUrl"));
        Assert.Contains(receipt ? "\"READY\",\"2;3\",\"Succeeded\"" : "\"READY\",\"2\",\"Succeeded\"", result);
        Assert.Contains(receipt ? "\"LATE-DUP\",\"4\",\"NeedsReview\"" : "\"LATE-DUP\",\"3\",\"Failed\"", result);
        var written = Assert.Single(gateway.Created);
        Assert.Equal(entity, written.Entity);
        Assert.Equal("READY", written.Payment.RefNumber);
        Assert.Equal(receipt ? BillPaymentPayType.Check : BillPaymentPayType.CreditCard, written.Payment.PayType);
        Assert.Equal(receipt ? 45.50m : 25.50m, written.Payment.Amount);
        Assert.Equal(receipt ? 2 : 1, written.Payment.GetAllocations().Count);
        if (!receipt)
        {
            Assert.Equal("71", written.Payment.Credit!.Id);
            Assert.Equal(10m, written.Payment.Credit.Amount);
            Assert.Equal(15.50m, written.Payment.GetFundedAmount());
        }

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

    [Fact]
    public async Task MigrationReservesLegacyInvoicesAndRecoveryDistinguishesInterruptedWrites()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var db = new ImportDbContext(new DbContextOptionsBuilder<ImportDbContext>()
            .UseNpgsql(postgres.GetConnectionString()).Options);
        await db.Database.MigrateAsync("20261219034955_LinkedDepositSourceReservations");
        var job = new ImportJob { RealmId = "migration-payment-realm", Entity = "Payment" };
        var queued = Attempt("Payment", "31", "PendingPaymentImport");
        var working = Attempt("Payment", "32", "WorkingPaymentImport");
        working.ClaimedAt = DateTimeOffset.UtcNow;
        var expired = Attempt("Payment", "35", "WorkingPaymentImport");
        expired.ClaimedAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        var checkOnly = Attempt("BillPayment", "36", "WorkingPaymentImport");
        checkOnly.ClaimedAt = DateTimeOffset.UtcNow;
        db.ImportJobs.Add(job);
        db.InvoiceAttempts.AddRange(queued, working, expired, checkOnly, Attempt("Payment", "33", "Succeeded"),
            Attempt("BillPayment", "34", "PendingPaymentImport"));
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();
        var claims = await db.PaymentInvoiceReservations.OrderBy(x => x.InvoiceId).ToArrayAsync();
        Assert.Equal(new[] { "31", "32", "35" }, claims.Select(x => x.InvoiceId));
        Assert.Equal(new[] { queued.Id, working.Id, expired.Id }, claims.Select(x => x.AttemptId));
        Assert.All(claims, x => Assert.Equal(job.RealmId, x.RealmId));
        db.PaymentCreditMemoReservations.AddRange(
            new PaymentCreditMemoReservation { RealmId = job.RealmId, CreditMemoId = "81", AttemptId = expired.Id },
            new PaymentCreditMemoReservation { RealmId = job.RealmId, CreditMemoId = "82", AttemptId = working.Id });
        await db.SaveChangesAsync();

        var store = new EfImportStore(db);
        var staleClaim = await ClaimAsync(expired.Id);
        Assert.Null(await store.TryBeginGuardedPaymentWriteAsync(staleClaim, default));
        Assert.True(await store.ReconcileExpiredWorkingAsync(default));
        Assert.False(await db.PaymentInvoiceReservations.AnyAsync(x => x.AttemptId == expired.Id));
        Assert.False(await db.PaymentCreditMemoReservations.AnyAsync(x => x.AttemptId == expired.Id));
        Assert.Null(await store.TryBeginGuardedPaymentWriteAsync(staleClaim, default));

        Assert.NotNull(await store.TryBeginGuardedPaymentWriteAsync(await ClaimAsync(working.Id), default));
        await db.InvoiceAttempts.Where(x => x.Id == working.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(attempt => attempt.ClaimedAt, DateTimeOffset.UtcNow.AddMinutes(-6)));
        Assert.True(await store.ReconcileExpiredWorkingAsync(default));
        Assert.True(await db.PaymentInvoiceReservations.AnyAsync(x => x.AttemptId == working.Id));
        Assert.True(await db.PaymentCreditMemoReservations.AnyAsync(x => x.AttemptId == working.Id));
        Assert.Equal("NeedsReview", await db.InvoiceAttempts.Where(x => x.Id == working.Id).Select(x => x.State).SingleAsync());

        Assert.NotNull(await store.TryBeginGuardedPaymentWriteAsync(await ClaimAsync(checkOnly.Id, PaymentImportEntity.BillPayment), default));
        await db.InvoiceAttempts.Where(x => x.Id == checkOnly.Id)
            .ExecuteUpdateAsync(x => x.SetProperty(attempt => attempt.ClaimedAt, DateTimeOffset.UtcNow.AddMinutes(-6)));
        Assert.True(await store.ReconcileExpiredWorkingAsync(default));
        var interruptedCheck = await db.InvoiceAttempts.AsNoTracking().SingleAsync(x => x.Id == checkOnly.Id);
        Assert.Equal("NeedsReview", interruptedCheck.State);
        Assert.Equal("36", interruptedCheck.SecondaryKey);
        var downgrade = await Assert.ThrowsAsync<Npgsql.PostgresException>(
            () => db.Database.MigrateAsync("20261226040512_GroupedBillPaymentReservations"));
        Assert.Contains("outstanding Payment Credit Memo reservations", downgrade.MessageText);
        Assert.True(await db.PaymentCreditMemoReservations.AnyAsync(x => x.AttemptId == working.Id));

        async Task<ClaimedInvoice> ClaimAsync(Guid id, PaymentImportEntity? paymentType = null) => new(id, job.Id, job.RealmId,
            (await db.InvoiceAttempts.Where(x => x.Id == id).Select(x => x.ClaimedAt).SingleAsync())!.Value, null, PaymentType: paymentType);

        InvoiceAttempt Attempt(string scope, string target, string state) =>
            new() { JobId = job.Id, RealmId = job.RealmId, ReferenceScope = scope,
                RefNumber = "REF-" + target, SecondaryKey = target, State = state };
    }

    [Theory]
    [InlineData(false, BillPaymentPayType.Check)]
    [InlineData(true, BillPaymentPayType.Check)]
    [InlineData(false, BillPaymentPayType.CreditCard)]
    [InlineData(true, BillPaymentPayType.CreditCard)]
    public async Task BillPaymentPreviewsAndSubmitsVendorCreditWithEitherFundingType(bool workbook, BillPaymentPayType payType)
    {
        const string realm = "bill-credit-realm";
        const string root = "/api/imports/bill-payments";
        var gateway = new FakePayments();
        var card = payType == BillPaymentPayType.CreditCard;
        var otherFunding = card ? BillPaymentPayType.Check : BillPaymentPayType.CreditCard;
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IPaymentImportGateway>().AddSingleton<IPaymentImportGateway>(gateway))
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

        var preview = await PreviewAsync([Row("GOOD", "12", "71", "40", "75"), ["good", "36", "", "", "", "25", "88", "10", ""],
            Row("CREDIT-ONLY", "14", "72", "75", "75"),
            Row("STALE", "15", "", ""), ["stale", "35", "", "", "", "30", "73", "15", ""],
            Row("OVER", "16", "74", "80"), Row("WRONG-VENDOR", "17", "75", "30"),
            Row("WRONG-AP", "18", "76", "30"), Row("REPEAT-A", "19", "77", "20"), Row("REPEAT-B", "21", "77", "20"),
            Row("UNCERTAIN", "22", "78", "30"), ["uncertain", "32", "", "", "", "30", "86", "15", ""],
            Row("CREDIT-NO-AP", "24", "79", "30"), Row("BILL-NO-AP", "25", "80", "30"),
            Row("BILL-STALE", "33", "81", "30"), ["bill-stale", "13", "", "", "", "30", "", "", ""],
            Row("REJECTED", "26", "84", "30"), ["rejected", "34", "", "", "", "30", "87", "10", ""], Row("UNSELECTED", "28", "83", "10"),
            ..(card ? new[] { Row("ACCOUNT-STALE", "27", "82", "10", account: "10"),
                Row("UNCERTAIN-ZERO", "30", "85", "75", "75") } : [])]);
        var good = Document(preview, "GOOD");
        Assert.Empty(good.GetProperty("issues").EnumerateArray());
        Assert.Equal(100m, good.GetProperty("amount").GetDecimal());
        Assert.Equal(50m, good.GetProperty("creditAmount").GetDecimal());
        Assert.Equal(payType.ToString(), Text(good, "payType"));
        Assert.Equal(50m, good.GetProperty("fundedAmount").GetDecimal());
        if (card) Assert.False(good.TryGetProperty("checkAmount", out _));
        else Assert.Equal(50m, good.GetProperty("checkAmount").GetDecimal());
        var allocations = good.GetProperty("billAllocations").EnumerateArray().ToArray();
        Assert.Equal(new[] { "12", "36" }, allocations.Select(row => Text(row, "billId")));
        Assert.Equal(new[] { 75m, 25m }, allocations.Select(row => row.GetProperty("amount").GetDecimal()));
        Assert.Equal(new[] { 2, 3 }, allocations.Select(row => row.GetProperty("sourceRow").GetInt32()));
        Assert.Equal("88", Text(allocations[1], "vendorCreditId"));
        Assert.Equal(75m, allocations[1].GetProperty("availableCredit").GetDecimal());
        Assert.Equal(0m, Document(preview, "CREDIT-ONLY").GetProperty("fundedAmount").GetDecimal());
        if (!card) Assert.Equal(0m, Document(preview, "CREDIT-ONLY").GetProperty("checkAmount").GetDecimal());
        AssertIssue(preview, "OVER", "CREDIT_EXCEEDS_BALANCE");
        AssertIssue(preview, "WRONG-VENDOR", "CREDIT_VENDOR_MISMATCH");
        AssertIssue(preview, "WRONG-AP", "CREDIT_AP_ACCOUNT_MISMATCH");
        AssertIssue(preview, "CREDIT-NO-AP", "CREDIT_AP_ACCOUNT_MISMATCH");
        AssertIssue(preview, "BILL-NO-AP", "INCOMPLETE_DOCUMENT");
        AssertIssue(preview, "REPEAT-A", "DUPLICATE_VENDOR_CREDIT");
        AssertIssue(preview, "REPEAT-B", "DUPLICATE_VENDOR_CREDIT");
        Assert.Empty(gateway.Created);

        using var invalidSelection = await SubmitAsync(preview, "GOOD", "OVER");
        Assert.Equal(HttpStatusCode.BadRequest, invalidSelection.StatusCode);
        var competing = await PreviewAsync(Row("OTHER", "20", "88", "20", funding: otherFunding));
        var competingBill = await PreviewAsync(Row("OTHER-BILL", "36", "", "", funding: otherFunding));
        var legacyCheck = await PreviewAsync(Row("CHECK-NO-AP", "25", "", ""));
        Assert.Empty(Document(legacyCheck, "CHECK-NO-AP").GetProperty("issues").EnumerateArray());
        gateway.Changed = true;
        using var accepted = await SubmitAsync(preview, ["GOOD", "CREDIT-ONLY", "STALE", "BILL-STALE", "UNCERTAIN", "REJECTED",
            ..(card ? new[] { "ACCOUNT-STALE", "UNCERTAIN-ZERO" } : [])]);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        try
        {
            await gateway.FirstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using var conflict = await SubmitAsync(competing, "OTHER");
            Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
            Assert.Contains("already reserved", await conflict.Content.ReadAsStringAsync());
            using var activeBillConflict = await SubmitAsync(competingBill, "OTHER-BILL");
            Assert.Equal(HttpStatusCode.BadRequest, activeBillConflict.StatusCode);
            Assert.Contains("already reserved", await activeBillConflict.Content.ReadAsStringAsync());
        }
        finally { gateway.ReleaseFirstWrite.TrySetResult(); }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        JsonElement status;
        do
        {
            status = await client.GetFromJsonAsync<JsonElement>(accepted.Headers.Location!, deadline.Token);
            if (Text(status, "status") != "Completed") await Task.Delay(250, deadline.Token);
        } while (Text(status, "status") != "Completed");
        var attempts = status.GetProperty("attempts").EnumerateArray().ToDictionary(x => Text(x, "refNumber")!);
        Assert.Equal("Succeeded", Text(attempts["GOOD"], "state"));
        Assert.Equal("Succeeded", Text(attempts["CREDIT-ONLY"], "state"));
        Assert.Equal("PAYMENT_PREVIEW_STALE", Text(attempts["STALE"], "errorCode"));
        Assert.Equal("PAYMENT_PREVIEW_STALE", Text(attempts["BILL-STALE"], "errorCode"));
        Assert.Equal("Failed", Text(attempts["REJECTED"], "state"));
        Assert.Equal("QBO_REJECTED", Text(attempts["REJECTED"], "errorCode"));
        if (card)
        {
            Assert.Equal("PAYMENT_PREVIEW_STALE", Text(attempts["ACCOUNT-STALE"], "errorCode"));
            Assert.Equal("NeedsReview", Text(attempts["UNCERTAIN-ZERO"], "state"));
            Assert.Equal("qbo-unconfirmed", Text(attempts["UNCERTAIN-ZERO"], "qboId"));
        }
        Assert.DoesNotContain("UNSELECTED", attempts.Keys);
        Assert.Equal("NeedsReview", Text(attempts["UNCERTAIN"], "state"));
        Assert.Equal("qbo-unconfirmed", Text(attempts["UNCERTAIN"], "qboId"));
        Assert.Equal(2, gateway.Created.Count);
        Assert.All(gateway.Created, created => Assert.Equal(payType, created.Payment.PayType));
        Assert.Equal(50m, gateway.Created.Single(x => x.Payment.RefNumber == "GOOD").Payment.GetFundedAmount());
        Assert.Equal(0m, gateway.Created.Single(x => x.Payment.RefNumber == "CREDIT-ONLY").Payment.GetFundedAmount());
        Assert.Contains("\"GOOD\",\"2;3\",\"Succeeded\"", await client.GetStringAsync(
            $"/api/imports/{preview.GetProperty("jobId").GetGuid()}/results.csv?realmId={realm}"));
        var sameBill = await PreviewAsync(Row("SAME-BILL", "32", "", "", funding: otherFunding));
        using var billConflict = await SubmitAsync(sameBill, "SAME-BILL");
        Assert.Equal(HttpStatusCode.BadRequest, billConflict.StatusCode);
        Assert.Contains("already reserved", await billConflict.Content.ReadAsStringAsync());
        var sameCredit = await PreviewAsync(Row("SAME-CREDIT", "23", "86", "15", funding: otherFunding));
        using var creditConflict = await SubmitAsync(sameCredit, "SAME-CREDIT");
        Assert.Equal(HttpStatusCode.BadRequest, creditConflict.StatusCode);
        Assert.Contains("Vendor Credit is already reserved", await creditConflict.Content.ReadAsStringAsync());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            Assert.Equal(card ? new[] { "78", "85", "86" } : ["78", "86"],
                await db.BillPaymentCreditReservations.OrderBy(x => x.VendorCreditId).Select(x => x.VendorCreditId).ToArrayAsync());
            Assert.Null(await db.InvoiceAttempts.Where(x => x.RefNumber == "REJECTED").Select(x => x.SecondaryKey).SingleAsync());
            var jobId = preview.GetProperty("jobId").GetGuid();
            var payload = await db.ImportJobs.Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
            var saved = JsonSerializer.Deserialize<PreparedPayment[]>(payload)!.Single(x => x.RefNumber == "GOOD");
            Assert.Equal(payType, saved.PayType);
            Assert.Equal(new[] { 40m, 10m }, saved.GetCredits().Select(credit => credit.Amount));
            Assert.All(saved.GetCredits(), credit => Assert.NotNull(credit.Target));
            Assert.Equal(50m, saved.GetFundedAmount());
            Assert.DoesNotContain("FundedAmount", payload);
        }

        var retry = await PreviewAsync(Row("RETRY-CREDIT", "34", "87", "10", funding: otherFunding));
        using var retried = await SubmitAsync(retry, "RETRY-CREDIT");
        Assert.Equal(HttpStatusCode.Accepted, retried.StatusCode);

        string[] Row(string reference, string bill, string credit, string creditAmount, string amount = "100",
            BillPaymentPayType? funding = null, string? account = null) =>
            [reference, bill, "2026-12-12", "5", account ?? ((funding ?? payType) == BillPaymentPayType.CreditCard ? "9" : "8"),
                amount, credit, creditAmount, (funding ?? payType).ToString()];

        async Task<JsonElement> PreviewAsync(params string[][] rows)
        {
            string[] headers = ["RefNumber", "BillId", "TxnDate", "VendorId", "AccountId", "Amount", "VendorCreditId", "CreditAmount", "PayType"];
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook, [headers, ..rows]);
            using var response = await client.PostAsync(root + "/preview", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        Task<HttpResponseMessage> SubmitAsync(JsonElement job, params string[] references) =>
            client.PostAsJsonAsync($"{root}/{job.GetProperty("jobId").GetGuid()}/submit",
                new SubmitRequest(realm, job.GetProperty("previewVersion").GetInt32(), references));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreditCardBillPaymentsPreviewSubmitAndRetainUncertainBillReservations(bool workbook)
    {
        const string realm = "card-bill-realm";
        const string root = "/api/imports/bill-payments";
        var gateway = new FakePayments();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IPaymentImportGateway>().AddSingleton<IPaymentImportGateway>(gateway))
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

        var preview = await PreviewAsync(Row("GOOD", "12"), Row("STALE", "13"),
            Row("ACCOUNT-STALE", "14", "10"), Row("UNSELECTED", "15"), Row("INVALID", "16", "8"),
            Row("UNCERTAIN", "22"), Row("REJECTED", "23"));
        Assert.Empty(Document(preview, "GOOD").GetProperty("issues").EnumerateArray());
        Assert.Equal("CreditCard", Text(Document(preview, "GOOD"), "payType"));
        AssertIssue(preview, "INVALID", "INVALID_ACCOUNT");
        Assert.Empty(gateway.Created);
        using var blocked = await SubmitAsync(preview, "INVALID");
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        using var oldVersion = await client.PostAsJsonAsync($"{root}/{preview.GetProperty("jobId").GetGuid()}/submit",
            new SubmitRequest(realm, preview.GetProperty("previewVersion").GetInt32() + 1, ["GOOD"]));
        Assert.Equal(HttpStatusCode.BadRequest, oldVersion.StatusCode);
        var competingCheck = await PreviewAsync(Row("OTHER-CHECK", "12", "8", "Check"));
        gateway.Changed = true;
        using var accepted = await SubmitAsync(preview, "good", "STALE", "ACCOUNT-STALE", "UNCERTAIN", "REJECTED");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        try
        {
            await gateway.FirstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            using var conflict = await SubmitAsync(competingCheck, "OTHER-CHECK");
            Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
            Assert.Contains("already reserved", await conflict.Content.ReadAsStringAsync());
        }
        finally { gateway.ReleaseFirstWrite.TrySetResult(); }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        JsonElement status;
        do
        {
            status = await client.GetFromJsonAsync<JsonElement>(accepted.Headers.Location!, deadline.Token);
            if (Text(status, "status") != "Completed") await Task.Delay(250, deadline.Token);
        } while (Text(status, "status") != "Completed");
        var attempts = status.GetProperty("attempts").EnumerateArray().ToDictionary(x => Text(x, "refNumber")!);
        Assert.Equal(5, attempts.Count);
        Assert.Equal("Succeeded", Text(attempts["GOOD"], "state"));
        Assert.Equal("PAYMENT_PREVIEW_STALE", Text(attempts["STALE"], "errorCode"));
        Assert.Equal("PAYMENT_PREVIEW_STALE", Text(attempts["ACCOUNT-STALE"], "errorCode"));
        Assert.Equal("Failed", Text(attempts["REJECTED"], "state"));
        Assert.Equal("QBO_REJECTED", Text(attempts["REJECTED"], "errorCode"));
        Assert.Equal("NeedsReview", Text(attempts["UNCERTAIN"], "state"));
        Assert.Equal("qbo-unconfirmed", Text(attempts["UNCERTAIN"], "qboId"));
        var written = Assert.Single(gateway.Created);
        Assert.Equal("GOOD", written.Payment.RefNumber);
        Assert.Equal(BillPaymentPayType.CreditCard, written.Payment.PayType);
        Assert.Equal("9", written.Payment.AccountId);
        Assert.Contains("\"GOOD\",\"2\",\"Succeeded\"", await client.GetStringAsync(
            $"/api/imports/{preview.GetProperty("jobId").GetGuid()}/results.csv?realmId={realm}"));
        var sameBill = await PreviewAsync(Row("UNCERTAIN-CHECK", "22", "8", "Check"));
        using var uncertainConflict = await SubmitAsync(sameBill, "UNCERTAIN-CHECK");
        Assert.Equal(HttpStatusCode.BadRequest, uncertainConflict.StatusCode);
        Assert.Contains("already reserved", await uncertainConflict.Content.ReadAsStringAsync());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var saved = await db.ImportJobs.SingleAsync(x => x.Id == preview.GetProperty("jobId").GetGuid());
            Assert.All(JsonSerializer.Deserialize<PreparedPayment[]>(saved.PayloadJson)!, x => Assert.Equal(BillPaymentPayType.CreditCard, x.PayType));
            Assert.Equal("22", await db.InvoiceAttempts.Where(x => x.RefNumber == "UNCERTAIN").Select(x => x.SecondaryKey).SingleAsync());
            Assert.Null(await db.InvoiceAttempts.Where(x => x.RefNumber == "REJECTED").Select(x => x.SecondaryKey).SingleAsync());
        }
        var retry = await PreviewAsync(Row("RETRY-CHECK", "23", "8", "Check"));
        using var retryAccepted = await SubmitAsync(retry, "RETRY-CHECK");
        Assert.Equal(HttpStatusCode.Accepted, retryAccepted.StatusCode);

        static string[] Row(string reference, string bill, string account = "9", string type = "CreditCard") =>
            [reference, bill, "2026-12-12", "5", account, "25", type];
        async Task<JsonElement> PreviewAsync(params string[][] rows)
        {
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook,
                [["RefNumber", "BillId", "TxnDate", "VendorId", "AccountId", "Amount", "PayType"], .. rows]);
            using var response = await client.PostAsync(root + "/preview", form);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        Task<HttpResponseMessage> SubmitAsync(JsonElement job, params string[] references) => client.PostAsJsonAsync(
            $"{root}/{job.GetProperty("jobId").GetGuid()}/submit",
            new SubmitRequest(realm, job.GetProperty("previewVersion").GetInt32(), references));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CustomerCreditPaymentsSubmitGroupsAndProtectEverySource(bool workbook)
    {
        const string realm = "customer-credit-realm";
        const string root = "/api/imports/payments";
        var gateway = new FakePayments();
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IPaymentImportGateway>().AddSingleton<IPaymentImportGateway>(gateway))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.UseImportOrganizationAsync(factory, client);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        db.RealmConnections.Add(new RealmConnection { RealmId = realm, OperatorId = TenantIds.Legacy.ToString() });
        await db.SaveChangesAsync();

        var preview = await PreviewAsync(
            Row("GOOD", "11", "71", "15", "60"), ["good", "12", "", "", "", "40", "72", "10"],
            Row("ZERO", "14", "74", "20", "20", ""), ["zero", "15", "", "", "", "30", "75", "30"],
            Row("STALE", "16", "", ""), ["stale", "17", "", "", "", "25", "73", "10"],
            Row("UNCERTAIN", "22", "78", "15"), ["uncertain", "32", "", "", "", "25", "86", "15"],
            Row("REJECTED", "23", "", ""), ["rejected", "24", "", "", "", "25", "81", "10"],
            Row("WRONG", "25", "76", "10"), Row("UNSELECTED", "26", "87", "10"));
        Assert.Equal(75m, Document(preview, "GOOD").GetProperty("receivedAmount").GetDecimal());
        Assert.Equal(0m, Document(preview, "ZERO").GetProperty("receivedAmount").GetDecimal());
        AssertIssue(preview, "WRONG", "CREDIT_MEMO_CUSTOMER_MISMATCH");
        Assert.Empty(gateway.Created);
        using var invalid = await SubmitAsync(preview, "GOOD", "WRONG");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var competingCash = await PreviewAsync(Row("OTHER-INVOICE", "12", "", ""));
        var competingCredit = await PreviewAsync(Row("OTHER-CREDIT", "30", "72", "10"));
        gateway.Changed = true;
        using var response = await SubmitAsync(preview, "good", "ZERO", "STALE", "UNCERTAIN", "REJECTED");
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        try
        {
            await gateway.FirstWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await AssertConflictAsync(competingCash, "OTHER-INVOICE", "invoice is already reserved");
            await AssertConflictAsync(competingCredit, "OTHER-CREDIT", "Credit Memo is already reserved");
        }
        finally { gateway.ReleaseFirstWrite.TrySetResult(); }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        JsonElement status;
        do
        {
            status = await client.GetFromJsonAsync<JsonElement>(response.Headers.Location!, deadline.Token);
            if (Text(status, "status") != "Completed") await Task.Delay(250, deadline.Token);
        } while (Text(status, "status") != "Completed");
        var attempts = status.GetProperty("attempts").EnumerateArray().ToDictionary(row => Text(row, "refNumber")!);
        Assert.Equal(5, attempts.Count);
        Assert.Equal("Succeeded", Text(attempts["GOOD"], "state"));
        Assert.Equal("Succeeded", Text(attempts["ZERO"], "state"));
        Assert.Equal("PAYMENT_PREVIEW_STALE", Text(attempts["STALE"], "errorCode"));
        Assert.Equal("QBO_REJECTED", Text(attempts["REJECTED"], "errorCode"));
        Assert.Equal("NeedsReview", Text(attempts["UNCERTAIN"], "state"));
        Assert.Equal("qbo-unconfirmed", Text(attempts["UNCERTAIN"], "qboId"));
        Assert.Equal(2, gateway.Created.Count);
        Assert.Contains("\"GOOD\",\"2;3\",\"Succeeded\"", await client.GetStringAsync(
            $"/api/imports/{preview.GetProperty("jobId").GetGuid()}/results.csv?realmId={realm}"));
        await AssertConflictAsync(await PreviewAsync(Row("HELD-INVOICE", "32", "", "")), "HELD-INVOICE", "invoice is already reserved");
        await AssertConflictAsync(await PreviewAsync(Row("HELD-CREDIT", "40", "86", "10")), "HELD-CREDIT", "Credit Memo is already reserved");
        var retry = await PreviewAsync(Row("RETRY", "24", "81", "10"));
        using var accepted = await SubmitAsync(retry, "RETRY");
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        static string[] Row(string reference, string invoice, string credit, string creditAmount, string amount = "25",
            string account = "8") => [reference, invoice, "2026-12-12", "5", account, amount, credit, creditAmount];

        async Task<JsonElement> PreviewAsync(params string[][] rows)
        {
            using var form = SalesDocumentImportApiTests.MakeUpload(realm, "US", workbook,
                [["RefNumber", "InvoiceId", "TxnDate", "CustomerId", "AccountId", "Amount", "CreditMemoId", "CreditAmount"], .. rows]);
            using var previewResponse = await client.PostAsync(root + "/preview", form);
            Assert.True(previewResponse.IsSuccessStatusCode, await previewResponse.Content.ReadAsStringAsync());
            return await previewResponse.Content.ReadFromJsonAsync<JsonElement>();
        }

        Task<HttpResponseMessage> SubmitAsync(JsonElement job, params string[] references) =>
            client.PostAsJsonAsync($"{root}/{job.GetProperty("jobId").GetGuid()}/submit",
                new SubmitRequest(realm, job.GetProperty("previewVersion").GetInt32(), references));

        async Task AssertConflictAsync(JsonElement job, string reference, string message)
        {
            using var conflict = await SubmitAsync(job, reference);
            Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
            Assert.Contains(message, await conflict.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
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
        public Task<bool> IsPaymentAccountEligibleAsync(string realmId, PaymentImportEntity entity, string id, BillPaymentPayType payType, CancellationToken ct) =>
            Task.FromResult(payType == BillPaymentPayType.CreditCard ? id == "9" || (id == "10" && !Changed) : id == "8");
        public Task<PaymentTarget?> ReadPaymentTargetAsync(string realmId, PaymentImportEntity entity, string id,
            bool requireSourcePayableAccount, CancellationToken ct)
        {
            var applied = Created.SelectMany(row => row.Payment.GetAllocations()).Where(line => line.DocumentId == id).ToArray();
            var version = id == "13" && Changed ? "changed" : applied.Length.ToString();
            return Task.FromResult<PaymentTarget?>(id == "99" ? null : new("5", version,
                100m - applied.Sum(line => line.Amount),
                entity == PaymentImportEntity.BillPayment && !(requireSourcePayableAccount && id == "25") ? "10" : null));
        }
        public Task<CreditMemoTarget?> ReadCreditMemoTargetAsync(string realmId, string id, CancellationToken ct) =>
            Task.FromResult<CreditMemoTarget?>(new(id == "76" ? "6" : "5", Changed && id == "73" ? "changed" : "0",
                80m, new DateOnly(2026, 12, 10)));

        public Task<VendorCreditTarget?> ReadVendorCreditTargetAsync(string realmId, string id, CancellationToken ct) =>
            Task.FromResult<VendorCreditTarget?>(new(id == "75" ? "6" : "5", Changed && id == "73" ? "changed" : "0",
                75m, id switch { "76" => "11", "79" => null, _ => "10" }, new DateOnly(2026, 12, 10)));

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
            if (payment.RefNumber == "REJECTED") throw new QboRejectedException("Payment rejected.", new InvalidOperationException("Definitive test rejection"));
            if (payment.RefNumber is "UNCERTAIN" or "UNCERTAIN-ZERO") throw new QboUnconfirmedCreateException("qbo-unconfirmed", "QuickBooks did not confirm the write.");
            Created.Enqueue((entity, payment));
            return "qbo-payment-" + Created.Count;
        }
    }
}
