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

public sealed class BulkDeleteApiTests
{
    [Theory]
    [InlineData(BulkEntity.Invoice)]
    [InlineData(BulkEntity.Bill)]
    [InlineData(BulkEntity.SalesReceipt)]
    [InlineData(BulkEntity.CreditMemo)]
    [InlineData(BulkEntity.Estimate)]
    [InlineData(BulkEntity.PurchaseOrder)]
    [InlineData(BulkEntity.Payment)]
    [InlineData(BulkEntity.BillPayment)]
    [InlineData(BulkEntity.RefundReceipt)]
    [InlineData(BulkEntity.VendorCredit)]
    [InlineData(BulkEntity.Transfer)]
    public async Task RequiresScopedConfirmationAndOnlyDeletesUnchangedEligibleRecords(BulkEntity entity)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var gateway = new FakeDeleteGateway();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IBulkDeleteGateway>().AddSingleton<IBulkDeleteGateway>(gateway))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var owner = factory.CreateClient();
        using var member = factory.CreateClient();
        const string realm = "delete-test-realm";
        await IntuitTestSession.AuthorizeAsync(factory, owner, "delete-owner@example.test");
        await IntuitTestSession.AuthorizeAsync(factory, member, "delete-member@example.test");
        using var created = await owner.PostAsJsonAsync("/api/organizations", new { name = "Delete tests" });
        created.EnsureSuccessStatusCode();
        using var org = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = org.RootElement.GetProperty("id").GetGuid();
        owner.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        member.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var userId = await db.Users.Where(x => x.Email == "delete-member@example.test").Select(x => x.Id).SingleAsync();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            db.Memberships.Add(new Membership { OrganizationId = orgId, UserId = userId });
            db.CompanyGrants.Add(new CompanyGrant { OrganizationId = orgId, UserId = userId, RealmId = realm });
            await db.SaveChangesAsync();
        }
        using var trial = await owner.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var receipt = entity == BulkEntity.SalesReceipt;
        var orderDocument = entity is BulkEntity.Estimate or BulkEntity.PurchaseOrder;
        var payment = BulkAction.IsPayment(entity);
        var refundCreditOrTransfer = BulkAction.IsRefundCreditOrTransfer(entity);
        var hasLateCheck = receipt || orderDocument || payment || refundCreditOrTransfer;
        var runningState = refundCreditOrTransfer ? BulkActionStore.TransactionDeleteRunning :
            payment ? BulkActionStore.PaymentDeleteRunning :
            orderDocument ? BulkActionStore.OrderDeleteRunning :
            BulkAction.IsSalesDocument(entity) ? BulkActionStore.SalesDeleteRunning : "Running";
        var historyUrl = $"/api/deletes/runs?realmId={realm}";
        string[] ids = ["1", "2", "3", "4", "5", "6", "7", "8"];
        if (receipt) ids = [..ids, "10", "11", "12"];
        if (orderDocument || payment) ids = [..ids, "12", "13"];
        if (entity == BulkEntity.Payment) ids = [..ids, "11"];
        if (refundCreditOrTransfer) ids = [..ids, "12"];
        if (entity is BulkEntity.RefundReceipt or BulkEntity.Transfer) ids = [..ids, "11"];
        var request = new DeletePreviewRequest(realm, entity.ToString().ToLowerInvariant(), ids);
        if (refundCreditOrTransfer)
        {
            using var unsupportedSchedule = await owner.PostAsJsonAsync("/api/delete-schedules/preview",
                new ScheduledDeletePreviewRequest(realm, entity.ToString(), ["1"], DateTimeOffset.UtcNow.AddHours(1)));
            Assert.Equal(HttpStatusCode.BadRequest, unsupportedSchedule.StatusCode);
        }
        using var denied = await member.PostAsJsonAsync("/api/deletes/preview", request);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var ambiguous = await owner.PostAsJsonAsync("/api/deletes/preview", request with { Ids = ["1", "1"] });
        Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
        using var preview = await owner.PostAsJsonAsync("/api/deletes/preview", request);
        Assert.Equal(HttpStatusCode.Created, preview.StatusCode);
        var previewBody = await preview.Content.ReadAsStringAsync();
        Assert.DoesNotContain("syncToken", previewBody, StringComparison.OrdinalIgnoreCase);
        using var previewJson = JsonDocument.Parse(previewBody);
        var id = previewJson.RootElement.GetProperty("jobId").GetGuid();
        var path = $"/api/deletes/{id}";
        var previewRows = Rows(previewJson);
        Assert.Equal("Eligible", Field(previewRows["1"], "status"));
        Assert.Equal("linked_transaction", Field(previewRows["3"], "code"));
        var protectedCode = entity switch
        {
            BulkEntity.Estimate => "converted_estimate",
            BulkEntity.PurchaseOrder => "purchase_order_not_open",
            BulkEntity.Payment => "processed_payment",
            BulkEntity.BillPayment => "unsupported_bill_payment_method",
            BulkEntity.RefundReceipt => "processed_refund",
            BulkEntity.Transfer => "incomplete_transfer_accounts",
            _ => "applied_payment_or_credit"
        };
        Assert.Equal(protectedCode, Field(previewRows["4"], "code"));
        Assert.Equal("not_found", Field(previewRows["5"], "code"));
        if (entity is BulkEntity.RefundReceipt or BulkEntity.Transfer)
            Assert.Equal("linked_deposit", Field(previewRows["11"], "code"));
        if (entity == BulkEntity.Transfer)
        {
            Assert.Equal("100", Field(previewRows["1"], "fromAccountId"));
            Assert.Equal("101", Field(previewRows["1"], "toAccountId"));
        }
        if (receipt)
        {
            Assert.Equal(0m, previewRows["1"].GetProperty("balance").GetDecimal());
            Assert.Equal("100", Field(previewRows["1"], "depositAccountId"));
            Assert.Equal("card_payment", Field(previewRows["10"], "code"));
            Assert.Equal("linked_deposit", Field(previewRows["11"], "code"));
        }
        if (orderDocument)
        {
            Assert.Equal(JsonValueKind.Null, previewRows["1"].GetProperty("balance").ValueKind);
            Assert.Equal(entity == BulkEntity.Estimate ? "Pending" : "Open", Field(previewRows["1"], "transactionStatus"));
            Assert.Equal("incomplete_transaction", Field(previewRows["13"], "code"));
        }
        if (payment)
        {
            var application = Assert.Single(previewRows["1"].GetProperty("applications").EnumerateArray());
            Assert.Equal("101", Field(application, "documentId"));
            Assert.Equal(100m, application.GetProperty("amount").GetDecimal());
            Assert.Equal("incomplete_transaction", Field(previewRows["13"], "code"));
            if (entity == BulkEntity.Payment) Assert.Equal("linked_deposit", Field(previewRows["11"], "code"));
        }
        using var deniedHistory = await member.GetAsync(historyUrl);
        Assert.Equal(HttpStatusCode.Forbidden, deniedHistory.StatusCode);
        var pending = await owner.GetFromJsonAsync<JsonElement>(historyUrl);
        Assert.Empty(pending.GetProperty("runs").EnumerateArray());
        Assert.Empty(gateway.Attempts);

        var confirm = new DeleteConfirmRequest(realm, hasLateCheck ? ["1", "2", "6", "7", "12"] : ["1", "2", "6", "7"], "DELETE");
        using var noPhrase = await owner.PostAsJsonAsync(path + "/confirm", confirm with { Confirmation = null });
        Assert.Equal(HttpStatusCode.BadRequest, noPhrase.StatusCode);
        using var blocked = await owner.PostAsJsonAsync(path + "/confirm", confirm with { Ids = ["1", "3"] });
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        using var wrongRealm = await owner.PostAsJsonAsync(path + "/confirm", confirm with { RealmId = "another-realm" });
        Assert.Equal(HttpStatusCode.NotFound, wrongRealm.StatusCode);
        Assert.Empty(gateway.Attempts);

        gateway.Changed = true;
        var confirmations = await Task.WhenAll(owner.PostAsJsonAsync(path + "/confirm", confirm),
            owner.PostAsJsonAsync(path + "/confirm", confirm with { Ids = confirm.Ids!.Reverse().ToArray() }));
        foreach (var response in confirmations)
        {
            using (response) Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        using var different = await owner.PostAsJsonAsync(path + "/confirm", confirm with { Ids = ["1"] });
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);

        Dictionary<string, JsonElement>? results = null;
        for (var i = 0; i < 120; i++)
        {
            using var job = JsonDocument.Parse(await owner.GetStringAsync(path));
            if (Field(job.RootElement, "status") == "Completed")
            {
                results = Rows(job);
                break;
            }
            await Task.Delay(250);
        }
        Assert.NotNull(results);
        Assert.Equal(hasLateCheck ? 5 : 4, results.Count);
        if (receipt) Assert.Equal("linked_deposit", Field(results["12"], "code"));
        if (orderDocument)
        {
            Assert.Equal("Skipped", Field(results["12"], "status"));
            Assert.Equal("linked_transaction", Field(results["12"], "code"));
        }
        if (payment)
        {
            Assert.Equal("Skipped", Field(results["12"], "status"));
            Assert.Equal("changed_since_preview", Field(results["12"], "code"));
        }
        if (refundCreditOrTransfer)
        {
            Assert.Equal("Skipped", Field(results["12"], "status"));
            Assert.Equal(entity == BulkEntity.VendorCredit ? "applied_payment_or_credit" : "linked_deposit",
                Field(results["12"], "code"));
        }
        Assert.Equal("Deleted", Field(results["1"], "status"));
        Assert.Equal("changed_since_preview", Field(results["2"], "code"));
        Assert.Equal("NeedsReview", Field(results["6"], "status"));
        Assert.Equal("Rejected", Field(results["7"], "status"));
        Assert.Equal(new[] { "1", "6", "7" }, gateway.Attempts.Select(x => x.Id).Order().ToArray());
        Assert.All(gateway.Attempts, x => Assert.Equal((realm, entity, "0"), (x.Realm, x.Entity, x.Token)));

        using var expiring = await owner.PostAsJsonAsync("/api/deletes/preview", request with { Ids = ["8", "9"] });
        expiring.EnsureSuccessStatusCode();
        using var expiration = JsonDocument.Parse(await expiring.Content.ReadAsStringAsync());
        var expiredId = expiration.RootElement.GetProperty("jobId").GetGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.JobId == id && x.Action == "BulkDeleteConfirmed"));
            await db.BulkActionJobs.Where(x => x.Id == expiredId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }
        using var expired = await owner.PostAsJsonAsync($"/api/deletes/{expiredId}/confirm", confirm with { Ids = ["8"] });
        Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            var job = await db.BulkActionJobs.AsNoTracking().SingleAsync(x => x.Id == expiredId);
            var interruptedRows = job.ReadCandidates();
            interruptedRows[0] = interruptedRows[0] with { Row = interruptedRows[0].Row with { Status = "Deleting" } };
            interruptedRows[1] = interruptedRows[1] with { Row = interruptedRows[1].Row with { Status = "Pending" } };
            var json = JsonSerializer.Serialize(interruptedRows);
            var beforeInterruption = DateTimeOffset.UtcNow.AddMinutes(-20);
            await db.BulkActionJobs.Where(x => x.Id == expiredId).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, runningState)
                .SetProperty(x => x.ClaimedAt, beforeInterruption)
                .SetProperty(x => x.ConfirmedAt, beforeInterruption).SetProperty(x => x.CandidatesJson, json));
            await scope.ServiceProvider.GetRequiredService<BulkActionStore>().ClaimAsync(default);
        }
        using var interrupted = JsonDocument.Parse(await owner.GetStringAsync($"/api/deletes/{expiredId}"));
        Assert.Equal("Interrupted", Field(interrupted.RootElement, "status"));
        var interruptedResults = Rows(interrupted);
        Assert.Equal("NeedsReview", Field(interruptedResults["8"], "status"));
        Assert.Equal("Skipped", Field(interruptedResults["9"], "status"));
        Assert.Equal(3, gateway.Attempts.Count);

        var page = await owner.GetFromJsonAsync<JsonElement>(historyUrl + "&limit=1");
        var run = Assert.Single(page.GetProperty("runs").EnumerateArray());
        Assert.Equal(id, run.GetProperty("jobId").GetGuid());
        Assert.Equal(entity.ToString(), Field(run, "entity"));
        Assert.Equal(path, Field(run, "detailsUrl"));
        Assert.Equal(1, page.GetProperty("nextOffset").GetInt32());
        var older = await owner.GetFromJsonAsync<JsonElement>(historyUrl + "&limit=1&offset=1");
        Assert.Equal("Interrupted", Field(Assert.Single(older.GetProperty("runs").EnumerateArray()), "status"));
        var scheduledRuns = await owner.GetFromJsonAsync<JsonElement>($"/api/delete-schedules/runs?realmId={realm}");
        Assert.Empty(scheduledRuns.GetProperty("runs").EnumerateArray());
    }

    private static string? Field(JsonElement element, string key) => element.GetProperty(key).GetString();
    private static Dictionary<string, JsonElement> Rows(JsonDocument json) => json.RootElement.GetProperty("rows").EnumerateArray()
        .ToDictionary(x => Field(x, "id")!, x => x.Clone());

    private sealed class FakeDeleteGateway : IBulkDeleteGateway
    {
        public volatile bool Changed;
        public ConcurrentBag<(string Realm, BulkEntity Entity, string Id, string Token)> Attempts { get; } = [];

        public Task<IReadOnlyList<DeleteTransaction>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeleteTransaction>>(ids.Where(id => id != "5").Select(id =>
            {
                var orderDocument = entity is BulkEntity.Estimate or BulkEntity.PurchaseOrder;
                var transactionStatus = entity switch
                {
                    BulkEntity.Estimate => id == "4" ? "Converted" : "Pending",
                    BulkEntity.PurchaseOrder => id == "4" ? "Closed" : "Open",
                    _ => null
                };
                var payment = BulkAction.IsPayment(entity);
                decimal? balance = orderDocument || entity is BulkEntity.BillPayment or BulkEntity.RefundReceipt or BulkEntity.Transfer
                    ? null : entity is BulkEntity.Payment or BulkEntity.SalesReceipt ? 0m : id == "4" ? 75m : 100m;
                if (entity == BulkEntity.SalesReceipt && id == "4") balance = 75m;
                if (entity == BulkEntity.VendorCredit && Changed && id == "12") balance = 75m;
                var protection = entity switch
                {
                    BulkEntity.SalesReceipt => ReceiptProtection(id),
                    BulkEntity.Payment when id == "4" => "processed_payment",
                    BulkEntity.Payment when id == "11" => "linked_deposit",
                    BulkEntity.BillPayment when id == "4" => "unsupported_bill_payment_method",
                    BulkEntity.RefundReceipt when id == "4" => "processed_refund",
                    BulkEntity.RefundReceipt or BulkEntity.Transfer when id == "11" || (Changed && id == "12") => "linked_deposit",
                    _ => null
                };
                PaymentApplication[]? applications = payment ? [new(Changed && id == "12" ? "102" : "101", 100m)] : null;
                return new DeleteTransaction(
                    id, Changed && id == "2" ? "1" : "0", "D-" + id, new DateOnly(2026, 12, 1), "Test Payee",
                    id == "13" ? null : 100m, balance, "USD", id == "3" || (orderDocument && Changed && id == "12"),
                    protection, entity is BulkEntity.SalesReceipt or BulkEntity.Payment or BulkEntity.RefundReceipt ? "100" : null,
                    transactionStatus, applications,
                    FromAccountId: entity == BulkEntity.Transfer && id != "4" ? "100" : null,
                    ToAccountId: entity == BulkEntity.Transfer ? "101" : null);
            }).ToArray());

        private string? ReceiptProtection(string id) => id switch
        {
            "10" => "card_payment",
            "11" => "linked_deposit",
            "12" when Changed => "linked_deposit",
            _ => null
        };

        public Task DeleteAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct)
        {
            Attempts.Add((realmId, entity, id, syncToken));
            return id switch
            {
                "6" => Task.FromException(new HttpRequestException("Test write timeout")),
                "7" => Task.FromException(new QboRejectedException("Test rejection", new InvalidOperationException())),
                _ => Task.CompletedTask
            };
        }
    }
}
