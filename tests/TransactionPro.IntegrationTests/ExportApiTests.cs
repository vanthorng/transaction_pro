using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class ExportApiTests
{
    [Theory]
    [InlineData("Customer", "DisplayName", "\"Acme, Inc\"")]
    [InlineData("Vendor", "CompanyName", "Supply Co")]
    [InlineData("Item", "Sku", "A-100")]
    [InlineData("Account", "AccountNumber", "1100")]
    [InlineData("Bill", "VendorId", "42")]
    [InlineData("SalesReceipt", "DepositToAccountId", "12")]
    [InlineData("CreditMemo", "Balance", "8.25")]
    [InlineData("Estimate", "ExpirationDate", "2026-12-01")]
    [InlineData("PurchaseOrder", "POStatus", "Open")]
    [InlineData("Payment", "PaymentRefNum", "REC-12")]
    [InlineData("BillPayment", "BankAccountId", "15")]
    [InlineData("JournalEntry", "TotalAmt", "125.50")]
    [InlineData("Deposit", "DepositToAccountId", "12")]
    [InlineData("RefundReceipt", "DepositToAccountId", "12")]
    [InlineData("VendorCredit", "VendorId", "42")]
    [InlineData("Transfer", "FromAccountId", "40")]
    [InlineData("Expense", "PaymentType", "Check")]
    [InlineData("CreditCardCredit", "Credit", "True")]
    [InlineData("TimeActivity", "WorkerId", "7")]
    [InlineData("Class", "Name", "Example")]
    [InlineData("Department", "ParentId", "15")]
    [InlineData("Employee", "DisplayName", "\"Acme, Inc\"")]
    [InlineData("Term", "DueDays", "30")]
    public async Task OwnerCanPreviewAndDownloadSelectedFields(string entity, string field, string expected)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => { services.RemoveAll<IExportGateway>(); services.AddScoped<IExportGateway, FakeExportGateway>(); })
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "export@example.com");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Export org" });
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = body.RootElement.GetProperty("id").GetGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = "export-realm", OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var trial = await client.PostAsync("/api/subscriptions/trial", null)) trial.EnsureSuccessStatusCode();
        var payment = entity is "Payment" or "BillPayment";
        var dateFilters = payment || entity is "Bill" or "SalesReceipt" or "CreditMemo" or "Estimate" or "PurchaseOrder"
            or "JournalEntry" or "Deposit" or "RefundReceipt" or "VendorCredit" or "Transfer" or "Expense" or "CreditCardCredit" or "TimeActivity";
        var from = dateFilters ? "2026-11-01" : null;
        var to = dateFilters ? "2026-11-30" : null;
        var request = new { realmId = "export-realm", entity, fields = new[] { field, "Id" }, from, to };
        using var capabilities = await client.GetFromJsonAsync<JsonDocument>($"/api/exports/capabilities/{entity.ToLowerInvariant()}");
        Assert.NotNull(capabilities);
        Assert.Equal(entity, capabilities.RootElement.GetProperty("entity").GetString());
        Assert.Equal(dateFilters, capabilities.RootElement.GetProperty("supportsTransactionDate").GetBoolean());
        Assert.True(capabilities.RootElement.GetProperty("supportsScheduling").GetBoolean());
        Assert.Contains(capabilities.RootElement.GetProperty("fields").EnumerateArray(), value => value.GetString() == field);
        using var preview = await client.PostAsJsonAsync("/api/exports/preview", request);
        preview.EnsureSuccessStatusCode();
        using var previewBody = JsonDocument.Parse(await preview.Content.ReadAsStringAsync());
        var projected = previewBody.RootElement.GetProperty("rows")[0];
        Assert.Equal(new[] { field, "Id" }, projected.EnumerateObject().Select(x => x.Name));
        Assert.Equal(expected.Trim('"'), projected.GetProperty(field).GetString());
        if (dateFilters)
        {
            using var reversed = await client.PostAsJsonAsync("/api/exports/preview", request with { from = to, to = from });
            Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);
        }
        else
        {
            using var invalid = await client.PostAsJsonAsync("/api/exports/preview", request with { from = "2026-11-01" });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        if (entity is "Estimate" or "PurchaseOrder")
        {
            using var oneSided = await client.PostAsJsonAsync("/api/exports/preview",
                request with { fields = ["DocNumber"], from = null });
            oneSided.EnsureSuccessStatusCode();
            var oneSidedBody = await oneSided.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal($"{entity}::2026-11-30", oneSidedBody.GetProperty("rows")[0].GetProperty("DocNumber").GetString());
        }
        if (payment)
        {
            using var oneSided = await client.PostAsJsonAsync("/api/exports/preview",
                request with { fields = ["TxnDate"], to = null });
            oneSided.EnsureSuccessStatusCode();
            var oneSidedBody = await oneSided.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("2026-11-01", oneSidedBody.GetProperty("rows")[0].GetProperty("TxnDate").GetString());
        }
        using var response = await client.PostAsJsonAsync("/api/exports", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var jobId = result.RootElement.GetProperty("jobId").GetGuid();
        using var download = await client.GetAsync($"/api/exports/{jobId}/download");
        download.EnsureSuccessStatusCode();
        Assert.Equal($"{field},Id\r\n{expected},7\r\n", await download.Content.ReadAsStringAsync());
        using var disconnected = await client.DeleteAsync("/api/companies/export-realm");
        disconnected.EnsureSuccessStatusCode();
        using var historicalDownload = await client.GetAsync($"/api/exports/{jobId}/download");
        historicalDownload.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task OneTimeScheduleRunsAndCreatesDownloadableExport()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => { services.RemoveAll<IExportGateway>(); services.AddScoped<IExportGateway, FakeExportGateway>(); })
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "schedule@example.com");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Schedule org" });
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = body.RootElement.GetProperty("id").GetGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = "schedule-realm", OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var trial = await client.PostAsync("/api/subscriptions/trial", null)) trial.EnsureSuccessStatusCode();
        using var scheduled = await client.PostAsJsonAsync("/api/schedules", new
        {
            realmId = "schedule-realm", entity = "Bill", fields = new[] { "Id", "DocNumber" },
            frequency = "OneTime", timeZoneId = "UTC", nextRunAt = DateTimeOffset.UtcNow.AddSeconds(-2), lookbackDays = 5
        });
        Assert.Equal(HttpStatusCode.Created, scheduled.StatusCode);
        Guid? jobId = null;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500);
            using var history = await client.GetAsync("/api/exports");
            using var jobs = JsonDocument.Parse(await history.Content.ReadAsStringAsync());
            var first = jobs.RootElement.EnumerateArray().FirstOrDefault();
            if (first.ValueKind == JsonValueKind.Object && first.GetProperty("status").GetString() == "Completed")
            { jobId = first.GetProperty("id").GetGuid(); break; }
        }
        Assert.NotNull(jobId);
        using var download = await client.GetAsync($"/api/exports/{jobId}/download");
        download.EnsureSuccessStatusCode();
        var csv = await download.Content.ReadAsStringAsync();
        Assert.Contains("scheduled-bill-window", csv);
    }

    [Theory]
    [InlineData("SalesReceipt", "CreditMemo", null)]
    [InlineData("Estimate", "PurchaseOrder", 5)]
    [InlineData("Payment", "BillPayment", 7)]
    [InlineData("BillPayment", "Payment", 30)]
    [InlineData("JournalEntry", "Deposit", 4)]
    [InlineData("RefundReceipt", "VendorCredit", null)]
    [InlineData("Transfer", "JournalEntry", 6)]
    public async Task ScheduledTransactionExportsUseDateRangesAndExposeScopedRunHistory(
        string recurringEntity, string oneTimeEntity, int? lookbackDays)
    {
        const string realm = "transaction-export-schedule";
        const string zoneId = "Asia/Phnom_Penh";
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => { services.RemoveAll<IExportGateway>(); services.AddScoped<IExportGateway, FakeExportGateway>(); })
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "sales-export-scheduler@example.test");
        var orgId = await CreateOrganizationAsync("Scheduled sales exports");
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
        await db.SaveChangesAsync();
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 31);
        var now = DateTimeOffset.UtcNow;
        var recurringRequest = new CreateExportScheduleRequest(realm, recurringEntity, [ReferenceColumn(recurringEntity), "Id"],
            "Daily", zoneId, now.AddHours(1), From: from, To: to);
        using var reversed = await client.PostAsJsonAsync("/api/schedules", recurringRequest with { From = to, To = from });
        Assert.Equal(HttpStatusCode.BadRequest, reversed.StatusCode);
        using var duplicateFilterModes = await client.PostAsJsonAsync("/api/schedules", recurringRequest with { LookbackDays = 5 });
        Assert.Equal(HttpStatusCode.BadRequest, duplicateFilterModes.StatusCode);
        using var listRange = await client.PostAsJsonAsync("/api/schedules", recurringRequest with { Entity = "Customer", Fields = ["Id"] });
        Assert.Equal(HttpStatusCode.BadRequest, listRange.StatusCode);

        var recurring = await CreateScheduleAsync(recurringRequest);
        var oneTime = await CreateScheduleAsync(recurringRequest with
        {
            Entity = oneTimeEntity, Fields = [ReferenceColumn(oneTimeEntity), "Id"], Frequency = "OneTime",
            From = null, To = lookbackDays is null ? to : null, LookbackDays = lookbackDays
        });
        var recurringPath = $"/api/schedules/{recurring}/runs";
        var oneTimePath = $"/api/schedules/{oneTime}/runs";
        var pending = await client.GetFromJsonAsync<JsonElement>(recurringPath);
        Assert.Empty(pending.GetProperty("runs").EnumerateArray());

        var oneTimeDue = now.AddMinutes(-3);
        DateOnly? oneTimeFrom = null;
        var oneTimeTo = to;
        if (lookbackDays is int days)
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
            oneTimeTo = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime).AddDays(-1);
            var localDue = oneTimeTo.ToDateTime(new TimeOnly(0, 5));
            oneTimeDue = new DateTimeOffset(localDue, zone.GetUtcOffset(localDue)).ToUniversalTime();
            Assert.NotEqual(oneTimeTo, DateOnly.FromDateTime(oneTimeDue.UtcDateTime));
            oneTimeFrom = oneTimeTo.AddDays(-days);
        }

        await MakeDueAsync(recurring, now.AddMinutes(-3));
        await MakeDueAsync(oneTime, oneTimeDue);
        var recurringRun = await AwaitRunAsync(recurringPath, "Completed");
        var oneTimeRun = await AwaitRunAsync(oneTimePath, "Completed");
        await AssertExportAsync(recurringRun, recurringEntity, from, to);
        await AssertExportAsync(oneTimeRun, oneTimeEntity, oneTimeFrom, oneTimeTo);
        if (lookbackDays is not null)
            Assert.Equal(oneTimeDue, oneTimeRun.GetProperty("scheduledAt").GetDateTimeOffset());

        using var resumeOnce = await client.PatchAsJsonAsync($"/api/schedules/{oneTime}", new { active = true });
        Assert.Equal(HttpStatusCode.BadRequest, resumeOnce.StatusCode);

        await db.ExportJobs.Where(x => x.Id == recurringRun.GetProperty("jobId").GetGuid())
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, now.AddMinutes(-1)));
        await db.OrganizationSubscriptions.Where(x => x.OrganizationId == orgId && x.PlanKey == "trial")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.EndsAt, now.AddMinutes(-1)));
        await MakeDueAsync(recurring, now.AddMinutes(-1));
        var blocked = await AwaitRunAsync(recurringPath, "Blocked");
        Assert.Equal("trial_expired", blocked.GetProperty("error").GetString());
        Assert.Equal("2026-12-01", blocked.GetProperty("from").GetString());
        Assert.Equal(JsonValueKind.Null, blocked.GetProperty("downloadUrl").ValueKind);

        var page = await client.GetFromJsonAsync<JsonElement>(recurringPath + "?limit=1");
        Assert.Equal("Blocked", Assert.Single(page.GetProperty("runs").EnumerateArray()).GetProperty("status").GetString());
        var cursor = page.GetProperty("nextBefore").GetDateTimeOffset().ToString("O");
        var older = await client.GetFromJsonAsync<JsonElement>(recurringPath + "?limit=1&before=" + Uri.EscapeDataString(cursor));
        var expired = Assert.Single(older.GetProperty("runs").EnumerateArray());
        Assert.Equal(recurringRun.GetProperty("jobId").GetGuid(), expired.GetProperty("jobId").GetGuid());
        Assert.Equal(JsonValueKind.Null, expired.GetProperty("downloadUrl").ValueKind);
        Assert.Equal(JsonValueKind.Null, older.GetProperty("nextBefore").ValueKind);

        var otherOrg = await CreateOrganizationAsync("Other export workspace");
        client.DefaultRequestHeaders.Remove("X-Organization-Id");
        client.DefaultRequestHeaders.Add("X-Organization-Id", otherOrg.ToString());
        using var denied = await client.GetAsync(oneTimePath);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        using var deniedDownload = await client.GetAsync(oneTimeRun.GetProperty("downloadUrl").GetString());
        Assert.Equal(HttpStatusCode.NotFound, deniedDownload.StatusCode);

        static string ReferenceColumn(string entity) => entity switch
        {
            "Payment" => "PaymentRefNum",
            "Deposit" or "Transfer" => "TxnDate",
            _ => "DocNumber"
        };

        async Task AssertExportAsync(JsonElement run, string entity, DateOnly? effectiveFrom, DateOnly effectiveTo)
        {
            Assert.Equal(entity, run.GetProperty("entity").GetString());
            Assert.Equal(effectiveFrom, run.GetProperty("from").Deserialize<DateOnly?>());
            Assert.Equal(effectiveTo, run.GetProperty("to").Deserialize<DateOnly>());
            var expected = FormattableString.Invariant(
                $"{ReferenceColumn(entity)},Id\r\n{entity}:{effectiveFrom:yyyy-MM-dd}:{effectiveTo:yyyy-MM-dd},7\r\n");
            Assert.Equal(expected, await client.GetStringAsync(run.GetProperty("downloadUrl").GetString()));
        }

        async Task<Guid> CreateOrganizationAsync(string name)
        {
            using var response = await client.PostAsJsonAsync("/api/organizations", new { name });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        async Task<Guid> CreateScheduleAsync(CreateExportScheduleRequest request)
        {
            using var response = await client.PostAsJsonAsync("/api/schedules", request);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        async Task MakeDueAsync(Guid id, DateTimeOffset at) =>
            await db.ExportSchedules.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.NextRunAt, at));

        async Task<JsonElement> AwaitRunAsync(string path, string expected)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (true)
            {
                var history = await client.GetFromJsonAsync<JsonElement>(path, deadline.Token);
                foreach (var run in history.GetProperty("runs").EnumerateArray())
                    if (run.GetProperty("status").GetString() == expected) return run;
                await Task.Delay(250, deadline.Token);
            }
        }
    }

    [Fact]
    public async Task InterruptedExportIsMarkedFailedInsteadOfStayingRunningForever()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        Guid jobId;
        Guid directJobId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var job = new ExportJob
            {
                OrganizationId = TenantIds.Legacy, RealmId = "old", Entity = "Customer",
                Status = "Running", ClaimedAt = DateTimeOffset.UtcNow.AddMinutes(-31)
            };
            db.ExportJobs.Add(job);
            var directJob = new ExportJob
            {
                OrganizationId = TenantIds.Legacy, RealmId = "old", Entity = "Customer",
                Status = "Running", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-31)
            };
            db.ExportJobs.Add(directJob);
            await db.SaveChangesAsync();
            jobId = job.Id;
            directJobId = directJob.Id;
        }
        var failed = false;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500);
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            failed = (await db.ExportJobs.FindAsync(jobId))?.Status == "Failed" &&
                (await db.ExportJobs.FindAsync(directJobId))?.Status == "Failed";
            if (failed) break;
        }
        Assert.True(failed);
    }

    [Theory]
    [InlineData(false, "company_access_removed")]
    [InlineData(true, "trial_expired")]
    public async Task QueuedLegacyScheduleRequiresAnActiveTrialAndCreatorAccess(bool trialExpired, string expectedError)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services => { services.RemoveAll<IExportGateway>(); services.AddScoped<IExportGateway, FakeExportGateway>(); })
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        Guid jobId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var now = DateTimeOffset.UtcNow;
            await db.OrganizationSubscriptions.Where(x => x.OrganizationId == TenantIds.Legacy && x.PlanKey == "trial")
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.StartedAt, now.AddDays(trialExpired ? -31 : -1))
                    .SetProperty(y => y.EndsAt, now.AddDays(trialExpired ? -1 : 29)));
            db.RealmConnections.Add(new RealmConnection { RealmId = "revoked", OperatorId = "admin" });
            var schedule = new ExportSchedule
            {
                OrganizationId = TenantIds.Legacy, CreatedByUserId = trialExpired ? null : Guid.NewGuid(),
                RealmId = "revoked", Entity = "Customer", FieldsJson = "[\"Id\"]",
                Active = false, NextRunAt = DateTimeOffset.UtcNow.AddHours(1)
            };
            db.ExportSchedules.Add(schedule);
            var job = new ExportJob
            {
                OrganizationId = TenantIds.Legacy, RealmId = "revoked", Entity = "Customer",
                FieldsJson = "[\"Id\"]", Status = "Queued", ScheduleId = schedule.Id,
                ScheduledAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            };
            db.ExportJobs.Add(job);
            await db.SaveChangesAsync();
            jobId = job.Id;
        }
        string? error = null;
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(500);
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var job = await db.ExportJobs.FindAsync(jobId);
            if (job?.Status is "Failed" or "Completed") { error = job.Error; break; }
        }
        Assert.Equal(expectedError, error);
    }

    private sealed class FakeExportGateway : IExportGateway
    {
        public Task<IReadOnlyList<IReadOnlyDictionary<string, string>>> QueryAsync(string realmId, ExportSpec spec,
            DateOnly? from, DateOnly? to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IReadOnlyDictionary<string, string>>>([
                new Dictionary<string, string> { ["Id"] = "7", ["DisplayName"] = "Acme, Inc",
                    ["CompanyName"] = "Supply Co", ["Sku"] = "A-100", ["AccountNumber"] = "1100", ["VendorId"] = "42",
                    ["DepositToAccountId"] = spec.Entity is ("SalesReceipt" or "Deposit" or "RefundReceipt") &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "12" : "",
                    ["PaymentType"] = spec.Entity == "Expense" &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "Check" : "",
                    ["Credit"] = spec.Entity == "CreditCardCredit" &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "True" : "",
                    ["WorkerId"] = spec.Entity == "TimeActivity" &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "7" : "",
                    ["TotalAmt"] = "125.50", ["FromAccountId"] = "40", ["Name"] = "Example",
                    ["ParentId"] = "15", ["DueDays"] = "30",
                    ["Balance"] = spec.Entity == "CreditMemo" &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "8.25" : "",
                    ["ExpirationDate"] = spec.Entity == "Estimate" &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "2026-12-01" : "",
                    ["POStatus"] = spec.Entity == "PurchaseOrder" &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "Open" : "",
                    ["PaymentRefNum"] = spec.Entity == "Payment"
                        ? from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30)
                            ? "REC-12" : FormattableString.Invariant($"Payment:{from:yyyy-MM-dd}:{to:yyyy-MM-dd}")
                        : "",
                    ["BankAccountId"] = spec.Entity == "BillPayment" &&
                        from == new DateOnly(2026, 11, 1) && to == new DateOnly(2026, 11, 30) ? "15" : "",
                    ["TxnDate"] = spec.Entity is "Deposit" or "Transfer"
                        ? FormattableString.Invariant($"{spec.Entity}:{from:yyyy-MM-dd}:{to:yyyy-MM-dd}")
                        : to is null ? FormattableString.Invariant($"{from:yyyy-MM-dd}") : "",
                    ["DocNumber"] = spec.Entity is "SalesReceipt" or "CreditMemo" or "Estimate" or "PurchaseOrder" or "BillPayment"
                        or "JournalEntry" or "RefundReceipt" or "VendorCredit"
                        ? FormattableString.Invariant($"{spec.Entity}:{from:yyyy-MM-dd}:{to:yyyy-MM-dd}")
                        : from is DateOnly start && to is DateOnly end && end.DayNumber - start.DayNumber == 5
                            ? "scheduled-bill-window" : "no-window" }
            ]);
    }
}
