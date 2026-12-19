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

public sealed class ScheduledDeleteApiTests
{
    [Theory]
    [InlineData(BulkEntity.Invoice, BulkEntity.Bill)]
    [InlineData(BulkEntity.SalesReceipt, BulkEntity.CreditMemo)]
    [InlineData(BulkEntity.Estimate, BulkEntity.PurchaseOrder)]
    [InlineData(BulkEntity.Payment, BulkEntity.BillPayment)]
    [InlineData(BulkEntity.RefundReceipt, BulkEntity.VendorCredit)]
    [InlineData(BulkEntity.Transfer, BulkEntity.RefundReceipt)]
    public async Task OnlyConfirmedDueRecordsRunAndHistoryKeepsCancelledExpiredAndChangedRecords(BulkEntity firstEntity, BulkEntity secondEntity)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var qbo = new FakeQbo();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IBulkDeleteGateway>().AddSingleton<IBulkDeleteGateway>(qbo))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "scheduled-delete-owner@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Scheduled deletes" });
        created.EnsureSuccessStatusCode();
        using var org = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = org.RootElement.GetProperty("id").GetGuid();
        const string realm = "scheduled-delete-realm";
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var scheduledAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()).ToOffset(TimeSpan.FromHours(7));
        var salesDocuments = firstEntity == BulkEntity.SalesReceipt;
        var orderDocuments = firstEntity == BulkEntity.Estimate;
        var paymentDocuments = firstEntity == BulkEntity.Payment;
        var refundCreditOrTransfer = BulkAction.IsRefundCreditOrTransfer(firstEntity);
        var firstSelection = salesDocuments || orderDocuments || paymentDocuments || refundCreditOrTransfer
            ? new[] { "1", "2", "10" } : ["1", "2"];
        var firstJob = await PreviewAsync(firstEntity.ToString(), [..firstSelection, "3"]);
        if (orderDocuments)
        {
            var converted = await PreviewAsync(firstEntity.ToString(), ["12"]);
            Assert.Equal("converted_estimate", Row(await ReadAsync(converted), "12").GetProperty("code").GetString());
            var closed = await PreviewAsync(secondEntity.ToString(), ["13"]);
            Assert.Equal("purchase_order_not_open", Row(await ReadAsync(closed), "13").GetProperty("code").GetString());
        }
        if (paymentDocuments)
        {
            var processed = await PreviewAsync(firstEntity.ToString(), ["12"]);
            Assert.Equal("processed_payment", Row(await ReadAsync(processed), "12").GetProperty("code").GetString());
            var unsupported = await PreviewAsync(secondEntity.ToString(), ["13"]);
            Assert.Equal("unsupported_bill_payment_method", Row(await ReadAsync(unsupported), "13").GetProperty("code").GetString());
        }
        var preview = await ReadAsync(firstJob);
        if (firstEntity == BulkEntity.Transfer)
        {
            Assert.Equal("31", Row(preview, "1").GetProperty("fromAccountId").GetString());
            Assert.Equal("32", Row(preview, "1").GetProperty("toAccountId").GetString());
        }
        if (firstEntity == BulkEntity.RefundReceipt)
        {
            var processed = await PreviewAsync(firstEntity.ToString(), ["12"]);
            Assert.Equal("processed_refund", Row(await ReadAsync(processed), "12").GetProperty("code").GetString());
        }
        if (paymentDocuments)
        {
            var application = Assert.Single(Row(preview, "1").GetProperty("applications").EnumerateArray());
            Assert.Equal("101", application.GetProperty("documentId").GetString());
            Assert.Equal(100m, application.GetProperty("amount").GetDecimal());
        }
        Assert.Equal(scheduledAt, preview.GetProperty("scheduledAt").GetDateTimeOffset());
        Assert.True(preview.GetProperty("expiresAt").GetDateTimeOffset() < scheduledAt);
        Assert.Equal("linked_transaction", Row(preview, "3").GetProperty("code").GetString());
        Assert.DoesNotContain("syncToken", preview.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var confirmation = new DeleteConfirmRequest(realm, firstSelection, "DELETE");
        using var absentPhrase = await client.PostAsJsonAsync($"/api/delete-schedules/{firstJob}/confirm", confirmation with { Confirmation = null });
        Assert.Equal(HttpStatusCode.BadRequest, absentPhrase.StatusCode);
        using var blocked = await client.PostAsJsonAsync($"/api/delete-schedules/{firstJob}/confirm", confirmation with { Ids = ["1", "3"] });
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        using var immediate = await client.PostAsJsonAsync($"/api/deletes/{firstJob}/confirm", confirmation);
        Assert.Equal(HttpStatusCode.NotFound, immediate.StatusCode);
        using var past = await client.PostAsJsonAsync("/api/delete-schedules/preview",
            new ScheduledDeletePreviewRequest(realm, firstEntity.ToString(), ["1"], DateTimeOffset.UtcNow.AddMinutes(-1)));
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);

        var confirmations = await Task.WhenAll(client.PostAsJsonAsync($"/api/delete-schedules/{firstJob}/confirm", confirmation),
            client.PostAsJsonAsync($"/api/delete-schedules/{firstJob}/confirm", confirmation with { Ids = firstSelection.Reverse().ToArray() }));
        foreach (var response in confirmations)
        {
            using (response) Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        using var differentIds = await client.PostAsJsonAsync($"/api/delete-schedules/{firstJob}/confirm", confirmation with { Ids = ["1"] });
        Assert.Equal(HttpStatusCode.Conflict, differentIds.StatusCode);
        var pending = await ReadAsync(firstJob);
        Assert.Equal("Scheduled", pending.GetProperty("status").GetString());
        Assert.Equal(scheduledAt.AddMinutes(15), pending.GetProperty("expiresAt").GetDateTimeOffset());
        using (var scope = factory.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<BulkActionStore>();
            var persisted = await store.FindAsync(orgId, firstJob, default);
            var expectedState = refundCreditOrTransfer ? BulkActionStore.TransactionDeleteScheduled :
                paymentDocuments ? BulkActionStore.PaymentDeleteScheduled :
                orderDocuments ? BulkActionStore.OrderDeleteScheduled :
                salesDocuments ? BulkActionStore.SalesDeleteScheduled : "Scheduled";
            Assert.Equal(expectedState, persisted?.Status);
            Assert.Null(await store.ClaimAsync(default));
        }
        Assert.Empty(qbo.Attempts);

        var secondSelection = salesDocuments || orderDocuments || paymentDocuments || refundCreditOrTransfer
            ? new[] { "7", "9", "11" } : ["7", "9"];
        var secondJob = await PreviewAsync(secondEntity.ToString(), secondSelection);
        await ConfirmAsync(secondJob, secondSelection);
        var cancelled = await PreviewAsync(secondEntity.ToString(), ["4"]);
        await ConfirmAsync(cancelled, ["4"]);
        var expired = await PreviewAsync(secondEntity.ToString(), ["5"]);
        await ConfirmAsync(expired, ["5"]);
        var unconfirmed = await PreviewAsync(firstEntity.ToString(), ["6"]);
        var revoked = await PreviewAsync(firstEntity.ToString(), ["8"]);
        await ConfirmAsync(revoked, ["8"]);

        qbo.Changed = true;
        var now = DateTimeOffset.UtcNow;
        await SetTimesAsync([firstJob, secondJob], now.AddSeconds(-1), now.AddMinutes(14));
        await SetTimesAsync([expired, unconfirmed], now.AddMinutes(-20), now.AddMinutes(-5));
        var firstResult = await AwaitStatusAsync(firstJob, "Completed");
        Assert.Equal("Deleted", Row(firstResult, "1").GetProperty("status").GetString());
        Assert.Equal("changed_since_preview", Row(firstResult, "2").GetProperty("code").GetString());
        var secondResult = await AwaitStatusAsync(secondJob, "Completed");
        Assert.Equal("Deleted", Row(secondResult, "7").GetProperty("status").GetString());
        Assert.Equal("NeedsReview", Row(secondResult, "9").GetProperty("status").GetString());
        if (salesDocuments)
        {
            Assert.Equal("linked_deposit", Row(firstResult, "10").GetProperty("code").GetString());
            Assert.Equal("applied_payment_or_credit", Row(secondResult, "11").GetProperty("code").GetString());
        }
        if (orderDocuments)
        {
            Assert.Equal("linked_transaction", Row(firstResult, "10").GetProperty("code").GetString());
            Assert.Equal("purchase_order_not_open", Row(secondResult, "11").GetProperty("code").GetString());
        }
        if (paymentDocuments)
        {
            Assert.Equal("linked_deposit", Row(firstResult, "10").GetProperty("code").GetString());
            Assert.Equal("changed_since_preview", Row(secondResult, "11").GetProperty("code").GetString());
        }
        if (refundCreditOrTransfer)
        {
            Assert.Equal("linked_deposit", Row(firstResult, "10").GetProperty("code").GetString());
            Assert.Equal(secondEntity == BulkEntity.VendorCredit ? "applied_payment_or_credit" : "linked_deposit",
                Row(secondResult, "11").GetProperty("code").GetString());
        }
        var expiredResult = await AwaitStatusAsync(expired, "Expired");
        Assert.Equal("execution_expired", Row(expiredResult, "5").GetProperty("code").GetString());
        Assert.Equal("Expired", (await ReadAsync(unconfirmed)).GetProperty("status").GetString());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.OrganizationSubscriptions.Where(x => x.OrganizationId == orgId && x.PlanKey == "trial")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.EndsAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }
        using var cancel = await client.DeleteAsync($"/api/delete-schedules/{cancelled}");
        Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
        Assert.Equal("cancelled", Row(await ReadAsync(cancelled), "4").GetProperty("code").GetString());
        await SetTimesAsync([revoked, cancelled], now.AddSeconds(-1), now.AddMinutes(14));
        var revokedResult = await AwaitStatusAsync(revoked, "Completed");
        Assert.Equal("authorization_changed", Row(revokedResult, "8").GetProperty("code").GetString());
        Assert.Equal(new[] { "1", "7", "9" }, qbo.Attempts.Select(x => x.Id).Order().ToArray());
        Assert.Contains((realm, firstEntity, "1", "0"), qbo.Attempts);
        Assert.Contains((realm, secondEntity, "7", "0"), qbo.Attempts);

        using var history = JsonDocument.Parse(await client.GetStringAsync($"/api/delete-schedules/runs?realmId={realm}"));
        var runs = history.RootElement.GetProperty("runs").EnumerateArray().ToDictionary(x => x.GetProperty("jobId").GetGuid());
        Assert.Equal(5, runs.Count);
        Assert.DoesNotContain(unconfirmed, runs.Keys);
        Assert.Equal("Cancelled", runs[cancelled].GetProperty("status").GetString());
        Assert.Equal($"/api/delete-schedules/{secondJob}", runs[secondJob].GetProperty("detailsUrl").GetString());
        Assert.Equal(firstEntity.ToString(), runs[firstJob].GetProperty("entity").GetString());
        Assert.Equal(secondEntity.ToString(), runs[secondJob].GetProperty("entity").GetString());
        var immediateHistory = await client.GetFromJsonAsync<JsonElement>($"/api/deletes/runs?realmId={realm}");
        Assert.Empty(immediateHistory.GetProperty("runs").EnumerateArray());
        using var page = JsonDocument.Parse(await client.GetStringAsync($"/api/delete-schedules/runs?realmId={realm}&limit=2"));
        Assert.Equal(2, page.RootElement.GetProperty("nextOffset").GetInt32());

        using var auditScope = factory.Services.CreateScope();
        var audit = auditScope.ServiceProvider.GetRequiredService<ImportDbContext>();
        Assert.Equal(5, await audit.AuditEvents.CountAsync(x => x.OrganizationId == orgId && x.Action == "ScheduledBulkDeleteConfirmed"));
        Assert.Equal(1, await audit.AuditEvents.CountAsync(x => x.JobId == cancelled && x.Action == "ScheduledBulkDeleteCancelled"));

        async Task<Guid> PreviewAsync(string entity, string[] ids)
        {
            using var response = await client.PostAsJsonAsync("/api/delete-schedules/preview", new ScheduledDeletePreviewRequest(realm, entity, ids, scheduledAt));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadJsonAsync(response)).GetProperty("jobId").GetGuid();
        }

        async Task ConfirmAsync(Guid id, string[] ids)
        {
            using var response = await client.PostAsJsonAsync($"/api/delete-schedules/{id}/confirm", confirmation with { Ids = ids });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        async Task<JsonElement> ReadAsync(Guid id)
        {
            using var response = await client.GetAsync($"/api/delete-schedules/{id}");
            response.EnsureSuccessStatusCode();
            return await ReadJsonAsync(response);
        }

        async Task<JsonElement> AwaitStatusAsync(Guid id, string status)
        {
            var last = await ReadAsync(id);
            for (var i = 0; i < 160; i++)
            {
                if (last.GetProperty("status").GetString() == status) return last;
                await Task.Delay(250);
                last = await ReadAsync(id);
            }
            throw new InvalidOperationException($"Expected {status}. Last response: {last.GetRawText()}");
        }

        async Task SetTimesAsync(Guid[] ids, DateTimeOffset due, DateTimeOffset expires)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.BulkActionJobs.Where(x => ids.Contains(x.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.ScheduledAt, due)
                .SetProperty(x => x.ExpiresAt, expires));
        }
    }

    private static JsonElement Row(JsonElement result, string id) => result.GetProperty("rows").EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.Clone();
    }

    private sealed class FakeQbo : IBulkDeleteGateway
    {
        public volatile bool Changed;
        public ConcurrentBag<(string Realm, BulkEntity Entity, string Id, string Token)> Attempts { get; } = [];

        public Task<IReadOnlyList<DeleteTransaction>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeleteTransaction>>(ids.Select(id => new DeleteTransaction(id, Changed && id == "2" ? "1" : "0",
                "DOC-" + id, new DateOnly(2026, 12, 1), "Example", 100m, Balance(entity, id), "USD",
                id == "3" || (Changed && entity == BulkEntity.Estimate && id == "10"),
                ProtectionCode: Protection(entity, id),
                DepositAccountId: entity == BulkEntity.RefundReceipt ? "31" : null,
                TransactionStatus: Status(entity, id),
                Applications: BulkAction.IsPayment(entity) ? [new PaymentApplication(Changed && id == "11" ? "102" : "101", 100m)] : null,
                FromAccountId: entity == BulkEntity.Transfer ? "31" : null,
                ToAccountId: entity == BulkEntity.Transfer ? "32" : null)).ToArray());

        private string? Protection(BulkEntity entity, string id) => entity switch
        {
            BulkEntity.Payment or BulkEntity.SalesReceipt when Changed && id == "10" => "linked_deposit",
            BulkEntity.RefundReceipt or BulkEntity.Transfer when Changed && id is "10" or "11" => "linked_deposit",
            BulkEntity.RefundReceipt when id == "12" => "processed_refund",
            BulkEntity.Payment when id == "12" => "processed_payment",
            BulkEntity.BillPayment when id == "13" => "unsupported_bill_payment_method",
            _ => null
        };

        private string? Status(BulkEntity entity, string id) => entity switch
        {
            BulkEntity.Estimate => id == "12" ? "Converted" : "Pending",
            BulkEntity.PurchaseOrder => id == "13" || (Changed && id == "11") ? "Closed" : "Open",
            _ => null
        };

        private decimal? Balance(BulkEntity entity, string id) => entity switch
        {
            BulkEntity.SalesReceipt or BulkEntity.Payment => 0m,
            BulkEntity.Estimate or BulkEntity.PurchaseOrder or BulkEntity.BillPayment or BulkEntity.RefundReceipt or BulkEntity.Transfer => null,
            BulkEntity.CreditMemo or BulkEntity.VendorCredit when Changed && id == "11" => 50m,
            _ => 100m
        };

        public Task DeleteAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct)
        {
            Attempts.Add((realmId, entity, id, syncToken));
            return id == "9" ? Task.FromException(new HttpRequestException("Simulated timeout")) : Task.CompletedTask;
        }
    }
}
