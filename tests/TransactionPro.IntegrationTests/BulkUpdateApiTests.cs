using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class BulkUpdateApiTests
{
    [Theory]
    [InlineData(BulkEntity.Invoice, false)]
    [InlineData(BulkEntity.Bill, false)]
    [InlineData(BulkEntity.Invoice, true)]
    [InlineData(BulkEntity.Bill, true)]
    [InlineData(BulkEntity.SalesReceipt, false)]
    [InlineData(BulkEntity.CreditMemo, false)]
    [InlineData(BulkEntity.SalesReceipt, true)]
    [InlineData(BulkEntity.CreditMemo, true)]
    [InlineData(BulkEntity.Estimate, false)]
    [InlineData(BulkEntity.PurchaseOrder, false)]
    [InlineData(BulkEntity.Estimate, true)]
    [InlineData(BulkEntity.PurchaseOrder, true)]
    [InlineData(BulkEntity.Payment, false)]
    [InlineData(BulkEntity.BillPayment, false)]
    [InlineData(BulkEntity.Payment, true)]
    [InlineData(BulkEntity.BillPayment, true)]
    [InlineData(BulkEntity.RefundReceipt, false, false)]
    [InlineData(BulkEntity.RefundReceipt, false, true)]
    [InlineData(BulkEntity.VendorCredit, false, false)]
    [InlineData(BulkEntity.VendorCredit, false, true)]
    [InlineData(BulkEntity.Transfer, false, false)]
    [InlineData(BulkEntity.Transfer, false, true)]
    [InlineData(BulkEntity.RefundReceipt, true, false)]
    [InlineData(BulkEntity.RefundReceipt, true, true)]
    [InlineData(BulkEntity.VendorCredit, true, false)]
    [InlineData(BulkEntity.VendorCredit, true, true)]
    [InlineData(BulkEntity.Transfer, true, false)]
    [InlineData(BulkEntity.Transfer, true, true)]
    public async Task PreviewsConfirmsAndTracksSelectedChanges(BulkEntity entity, bool scheduled, bool workbook = false)
    {
        const string realm = "update-test-realm";
        var salesDocument = BulkAction.IsSalesDocument(entity) || entity == BulkEntity.RefundReceipt;
        var orderDocument = BulkAction.IsOrderDocument(entity);
        var paymentDocument = BulkAction.IsPayment(entity);
        var refundCreditOrTransfer = BulkAction.IsRefundCreditOrTransfer(entity);
        var noteOnlyDocument = entity is BulkEntity.VendorCredit or BulkEntity.Transfer;
        var root = scheduled ? "/api/update-schedules" : "/api/updates";
        var otherRoot = scheduled ? "/api/updates" : "/api/update-schedules";
        var scheduledAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds())
            .ToOffset(TimeSpan.FromHours(7));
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
            db.BulkActionJobs.Add(new BulkActionJob { OrganizationId = orgId, RealmId = realm, Entity = entity,
                IsUpdate = true, Status = "Completed", CandidatesJson = "[]", ConfirmedAt = DateTimeOffset.UtcNow,
                ScheduledAt = scheduled ? null : DateTimeOffset.UtcNow.AddHours(-1) });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        using var wrongTimeUpload = MakeChangesUpload(realm, entity, workbook);
        wrongTimeUpload.Add(new StringContent(scheduled
            ? scheduledAt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)
            : scheduledAt.ToString("O")), "scheduledAt");
        using var wrongTime = await client.PostAsync(root + "/preview", wrongTimeUpload);
        Assert.Equal(HttpStatusCode.BadRequest, wrongTime.StatusCode);

        if (salesDocument || orderDocument || paymentDocument || noteOnlyDocument)
        {
            using var dueDate = MakeUpload(realm, entity, new StringContent("Id,DueDate\n1,2027-01-31"), "invalid-date.csv");
            AddSchedule(dueDate);
            using var deniedField = await client.PostAsync(root + "/preview", dueDate);
            Assert.Equal(HttpStatusCode.BadRequest, deniedField.StatusCode);
        }

        using var invalidUpload = MakeUpload(realm, entity, new StringContent("Id,TotalAmt\n1,10"), "invalid.csv");
        AddSchedule(invalidUpload);
        using var invalidFile = await client.PostAsync(root + "/preview", invalidUpload);
        Assert.Equal(HttpStatusCode.BadRequest, invalidFile.StatusCode);
        using var duplicateUpload = MakeUpload(realm, entity, new StringContent("Id,PrivateNote\n1,first\n1,second"), "duplicate.csv");
        AddSchedule(duplicateUpload);
        using var duplicateFile = await client.PostAsync(root + "/preview", duplicateUpload);
        Assert.Equal(HttpStatusCode.BadRequest, duplicateFile.StatusCode);

        using var upload = MakeChangesUpload(realm, entity, workbook);
        AddSchedule(upload);
        using var response = await client.PostAsync(root + "/preview", upload);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var preview = await JsonAsync(response);
        var jobId = preview.GetProperty("jobId").GetGuid();
        var path = $"{root}/{jobId}";
        Assert.Equal(path, response.Headers.Location?.OriginalString);
        if (scheduled)
        {
            Assert.Equal(scheduledAt, preview.GetProperty("scheduledAt").GetDateTimeOffset());
            Assert.True(preview.GetProperty("expiresAt").GetDateTimeOffset() < scheduledAt);
        }
        var changes = Row(preview, "1").GetProperty("changes");
        if (salesDocument)
        {
            Assert.Equal("Old customer memo", changes.GetProperty("customerMemo").GetProperty("before").GetString());
            Assert.Equal("Thanks for your business", changes.GetProperty("customerMemo").GetProperty("after").GetString());
            Assert.False(changes.TryGetProperty("dueDate", out _));
            Assert.Equal("customer_memo_too_long", Field(Row(preview, "4"), "code"));
            Assert.Equal(entity == BulkEntity.RefundReceipt ? "processed_refund" : "voided_transaction", Field(Row(preview, "6"), "code"));
        }
        else if (orderDocument || paymentDocument || noteOnlyDocument)
        {
            Assert.Equal(entity == BulkEntity.Transfer ? "[Ref MOVE-1] Old note" : "Old note",
                changes.GetProperty("privateNote").GetProperty("before").GetString());
            Assert.Equal(entity == BulkEntity.Transfer ? "[Ref MOVE-1] Reviewed" : "Reviewed",
                changes.GetProperty("privateNote").GetProperty("after").GetString());
            Assert.False(changes.TryGetProperty("dueDate", out _));
            if (entity == BulkEntity.Estimate)
            {
                Assert.Equal("2027-01-01", changes.GetProperty("expirationDate").GetProperty("before").GetString());
                Assert.Equal("2027-01-31", changes.GetProperty("expirationDate").GetProperty("after").GetString());
                Assert.Equal("Offer extended", changes.GetProperty("customerMemo").GetProperty("after").GetString());
                Assert.Equal("invalid_expiration_date", Field(Row(preview, "4"), "code"));
                Assert.Equal("converted_estimate", Field(Row(preview, "6"), "code"));
                Assert.Equal("invalid_expiration_date", Field(Row(preview, "8"), "code"));
            }
            else
            {
                Assert.Single(changes.EnumerateObject());
                Assert.Equal("private_note_too_long", Field(Row(preview, "4"), "code"));
                if (paymentDocument)
                    Assert.Equal(entity == BulkEntity.Payment ? "processed_payment" : "voided_transaction", Field(Row(preview, "6"), "code"));
            }
        }
        else
        {
            Assert.Equal("2027-01-01", changes.GetProperty("dueDate").GetProperty("before").GetString());
            Assert.Equal("2027-01-31", changes.GetProperty("dueDate").GetProperty("after").GetString());
            Assert.Equal("invalid_due_date", Field(Row(preview, "4"), "code"));
        }
        Assert.Equal(2, Row(preview, "1").GetProperty("sourceRow").GetInt32());
        Assert.Equal("no_changes", Field(Row(preview, "5"), "code"));
        Assert.Equal("not_found", Field(Row(preview, "9"), "code"));
        Assert.DoesNotContain("syncToken", preview.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(qbo.Attempts);

        var recheckEligibility = scheduled && (salesDocument || paymentDocument || refundCreditOrTransfer || entity == BulkEntity.Estimate);
        var confirmation = new DeleteConfirmRequest(realm, recheckEligibility ? ["1", "2", "3", "7"] : ["1", "2", "3"], "UPDATE");
        using var wrongPhrase = await client.PostAsJsonAsync(path + "/confirm", confirmation with { Confirmation = "DELETE" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongPhrase.StatusCode);
        using var wrongOperation = await client.PostAsJsonAsync($"/api/deletes/{jobId}/confirm", confirmation with { Confirmation = "DELETE" });
        Assert.Equal(HttpStatusCode.NotFound, wrongOperation.StatusCode);
        using var wrongMode = await client.PostAsJsonAsync($"{otherRoot}/{jobId}/confirm", confirmation);
        Assert.Equal(HttpStatusCode.NotFound, wrongMode.StatusCode);
        using var blocked = await client.PostAsJsonAsync(path + "/confirm", confirmation with { Ids = ["4"] });
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        var historyUrl = $"{root}/runs?realmId={realm}";
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>(historyUrl)).GetProperty("runs").EnumerateArray());

        if (!scheduled) qbo.ChangeSecondRecord();
        using var accepted = await client.PostAsJsonAsync(path + "/confirm", confirmation);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var repeated = await client.PostAsJsonAsync(path + "/confirm", confirmation);
        Assert.Equal(HttpStatusCode.Accepted, repeated.StatusCode);

        Guid? cancelled = null;
        Guid? expired = null;
        if (scheduled)
        {
            var queued = await client.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal("Scheduled", Field(queued, "status"));
            Assert.Equal(scheduledAt.AddMinutes(15), queued.GetProperty("expiresAt").GetDateTimeOffset());
            using (var scope = factory.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<BulkActionStore>();
                var saved = await store.FindAsync(orgId, jobId, default);
                var expectedState = paymentDocument ? BulkActionStore.PaymentUpdateScheduled :
                    orderDocument ? BulkActionStore.OrderUpdateScheduled :
                    refundCreditOrTransfer ? BulkActionStore.TransactionUpdateScheduled :
                    salesDocument ? BulkActionStore.SalesUpdateScheduled : BulkActionStore.UpdateScheduled;
                Assert.Equal(expectedState, saved?.Status);
                Assert.Null(await store.ClaimAsync(default));
            }
            Assert.Empty(qbo.Attempts);

            cancelled = await CreateAdditionalScheduleAsync();
            expired = await CreateAdditionalScheduleAsync();
            using var cancel = await client.DeleteAsync($"{root}/{cancelled}");
            Assert.Equal(HttpStatusCode.NoContent, cancel.StatusCode);
            var now = DateTimeOffset.UtcNow;
            await SetJobTimesAsync(expired.Value, now.AddMinutes(-20), now.AddMinutes(-5));
            await SetJobTimesAsync(cancelled.Value, now.AddSeconds(-1), now.AddMinutes(14));
            qbo.ChangeSecondRecord();
            await SetJobTimesAsync(jobId, now.AddSeconds(-1), now.AddMinutes(14));
        }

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
        if (recheckEligibility)
        {
            var expectedCode = entity switch
            {
                BulkEntity.Estimate => "converted_estimate",
                BulkEntity.Payment => "processed_payment",
                BulkEntity.RefundReceipt => "processed_refund",
                BulkEntity.VendorCredit => "applied_payment_or_credit",
                _ => "voided_transaction"
            };
            Assert.Equal("Skipped", Field(Row(result, "7"), "status"));
            Assert.Equal(expectedCode, Field(Row(result, "7"), "code"));
        }
        Assert.Collection(qbo.Attempts, update =>
        {
            Assert.Equal((realm, entity, "1", "5"), (update.Realm, update.Entity, update.Id, update.Version));
            if (salesDocument)
            {
                Assert.Equal(new BulkUpdateChanges(PrivateNote: entity == BulkEntity.SalesReceipt ? new("Old note", "Receipt checked") : null)
                {
                    CustomerMemo = new("Old customer memo", "Thanks for your business")
                }, update.Changes);
            }
            else if (orderDocument || paymentDocument || noteOnlyDocument)
            {
                var expected = new BulkUpdateChanges(PrivateNote: new("Old note", "Reviewed"));
                if (entity == BulkEntity.Transfer)
                    expected = new(PrivateNote: new("[Ref MOVE-1] Old note", "[Ref MOVE-1] Reviewed"));
                if (entity == BulkEntity.Estimate)
                    expected = expected with
                    {
                        ExpirationDate = new(new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 31)),
                        CustomerMemo = new("Old customer memo", "Offer extended")
                    };
                Assert.Equal(expected, update.Changes);
            }
            else
            {
                Assert.Equal(new DateOnly(2027, 1, 31), update.Changes.DueDate?.After);
                if (entity == BulkEntity.Bill) Assert.Null(update.Changes.PrivateNote);
                else Assert.Equal("Agreed extension", update.Changes.PrivateNote?.After);
            }
        }, update =>
        {
            Assert.Equal("3", update.Id);
            Assert.Null(update.Changes.DueDate);
            Assert.Equal("Revised note", update.Changes.PrivateNote?.After);
            Assert.Null(update.Changes.CustomerMemo);
            Assert.Null(update.Changes.ExpirationDate);
        });
        var runs = (await client.GetFromJsonAsync<JsonElement>(historyUrl)).GetProperty("runs").EnumerateArray()
            .ToDictionary(x => x.GetProperty("jobId").GetGuid());
        Assert.Equal(path, Field(runs[jobId], "detailsUrl"));
        Assert.Equal(entity.ToString(), Field(runs[jobId], "entity"));
        if (scheduled)
        {
            Assert.Equal(3, runs.Count);
            Assert.Equal("Cancelled", Field(runs[cancelled!.Value], "status"));
            Assert.Equal("Expired", Field(runs[expired!.Value], "status"));
            var expiredResult = await client.GetFromJsonAsync<JsonElement>($"{root}/{expired}");
            Assert.Equal("execution_expired", Field(Row(expiredResult, "1"), "code"));
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            Assert.Equal(3, await db.AuditEvents.CountAsync(x => x.OrganizationId == orgId && x.Action == "ScheduledBulkUpdateConfirmed"));
            Assert.True(await db.AuditEvents.AnyAsync(x => x.JobId == cancelled && x.Action == "ScheduledBulkUpdateCancelled"));
        }
        else Assert.Single(runs);

        void AddSchedule(MultipartFormDataContent content)
        {
            if (scheduled) content.Add(new StringContent(scheduledAt.ToString("O", CultureInfo.InvariantCulture)), "scheduledAt");
        }

        async Task<Guid> CreateAdditionalScheduleAsync()
        {
            using var file = MakeUpload(realm, entity, new StringContent("Id,PrivateNote\n1,Later note"), "updates.csv");
            file.Add(new StringContent(scheduledAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)), "scheduledAt");
            using var posted = await client.PostAsync(root + "/preview", file);
            Assert.Equal(HttpStatusCode.Created, posted.StatusCode);
            var id = (await JsonAsync(posted)).GetProperty("jobId").GetGuid();
            using var confirmed = await client.PostAsJsonAsync($"{root}/{id}/confirm", confirmation with { Ids = ["1"] });
            Assert.Equal(HttpStatusCode.Accepted, confirmed.StatusCode);
            return id;
        }

        async Task SetJobTimesAsync(Guid id, DateTimeOffset dueAt, DateTimeOffset expiresAt)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.BulkActionJobs.Where(x => x.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ScheduledAt, dueAt).SetProperty(x => x.ExpiresAt, expiresAt));
        }
    }

    [Theory]
    [InlineData(BulkEntity.Customer, "PrimaryEmail", "old@example.test", "updated@example.test", "invalid-email", "invalid_primary_email", false)]
    [InlineData(BulkEntity.Vendor, "PhoneNumber", "555-0100", "+1 555-0101", "bad phone", "invalid_phone_number", false)]
    [InlineData(BulkEntity.Item, "SKU", "old-sku", "new-sku", "", "invalid_sku", false)]
    [InlineData(BulkEntity.Account, "Description", "Old description", "New description", "", "description_too_long", false)]
    [InlineData(BulkEntity.Customer, "PrimaryEmail", "old@example.test", "updated@example.test", "invalid-email", "invalid_primary_email", true)]
    [InlineData(BulkEntity.Vendor, "PhoneNumber", "555-0100", "+1 555-0101", "bad phone", "invalid_phone_number", true)]
    [InlineData(BulkEntity.Item, "SalesDescription", "Old description", "New description", "", "sales_description_too_long", true)]
    [InlineData(BulkEntity.Account, "Description", "Old description", "New description", "", "description_too_long", true)]
    public async Task ValidatesAndUpdatesOnlyConfirmedListRecords(BulkEntity entity, string column, string before, string after,
        string invalidValue, string issue, bool scheduled)
    {
        const string realm = "list-update-test-realm";
        var root = scheduled ? "/api/update-schedules" : "/api/updates";
        var otherRoot = scheduled ? "/api/updates" : "/api/update-schedules";
        var scheduledAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds())
            .ToOffset(TimeSpan.FromHours(7));
        invalidValue = invalidValue.Length == 0 ? new string('x', column == "SalesDescription" ? 4001 : 101) : invalidValue;
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var qbo = new FakeQbo();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.RemoveAll<IBulkUpdateGateway>().AddSingleton<IBulkUpdateGateway>(qbo))
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "list-update-owner@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "List update tests" });
        created.EnsureSuccessStatusCode();
        var orgId = (await JsonAsync(created)).GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = realm, OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        using var unsupportedUpload = MakeUpload(realm, entity, new StringContent("Id,Active\n1,false"), "unsupported.csv");
        AddScheduledTime(unsupportedUpload);
        using var unsupported = await client.PostAsync(root + "/preview", unsupportedUpload);
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal("invalid_update_file", Field(await JsonAsync(unsupported), "error"));

        string[][] rows = [["Id", column], ["1", after], ["2", after], ["4", invalidValue], ["5", before], ["9", after]];
        using var upload = entity is BulkEntity.Vendor or BulkEntity.Account
            ? MakeListWorkbook(realm, entity, rows)
            : MakeUpload(realm, entity, new StringContent(string.Join('\n', rows.Select(row => string.Join(',', row)))), "updates.csv");
        AddScheduledTime(upload);
        using var posted = await client.PostAsync(root + "/preview", upload);
        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);
        var preview = await JsonAsync(posted);
        var id = preview.GetProperty("jobId").GetGuid();
        var path = $"{root}/{id}";
        Assert.Equal(path, posted.Headers.Location?.OriginalString);
        if (scheduled)
        {
            Assert.Equal(scheduledAt, preview.GetProperty("scheduledAt").GetDateTimeOffset());
            Assert.True(preview.GetProperty("expiresAt").GetDateTimeOffset() < scheduledAt);
        }
        Assert.Equal("Test " + entity, Field(Row(preview, "1"), "name"));
        var change = Assert.Single(Row(preview, "1").GetProperty("changes").EnumerateObject()).Value;
        Assert.Equal(before, Field(change, "before"));
        Assert.Equal(after, Field(change, "after"));
        Assert.Equal(issue, Field(Row(preview, "4"), "code"));
        Assert.Equal("no_changes", Field(Row(preview, "5"), "code"));
        Assert.Equal("not_found", Field(Row(preview, "9"), "code"));
        Assert.DoesNotContain("syncToken", preview.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(qbo.Attempts);

        var confirmation = new DeleteConfirmRequest(realm, ["1", "2"], "UPDATE");
        using var blocked = await client.PostAsJsonAsync(path + "/confirm", confirmation with { Ids = ["1", "4"] });
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        using var otherOperation = await client.PostAsJsonAsync($"/api/deactivations/{id}/confirm", confirmation with { Confirmation = "DEACTIVATE" });
        Assert.Equal(HttpStatusCode.NotFound, otherOperation.StatusCode);

        using var wrongMode = await client.PostAsJsonAsync($"{otherRoot}/{id}/confirm", confirmation);
        Assert.Equal(HttpStatusCode.NotFound, wrongMode.StatusCode);

        if (!scheduled) qbo.ChangeSecondRecord();
        using var accepted = await client.PostAsJsonAsync(path + "/confirm", confirmation);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        if (scheduled)
        {
            var pending = await client.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal("Scheduled", Field(pending, "status"));
            Assert.Equal(scheduledAt.AddMinutes(15), pending.GetProperty("expiresAt").GetDateTimeOffset());
            using var scope = factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<BulkActionStore>();
            Assert.Null(await store.ClaimAsync(default));
            Assert.Empty(qbo.Attempts);

            qbo.ChangeSecondRecord();
            var now = DateTimeOffset.UtcNow;
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            await db.BulkActionJobs.Where(x => x.Id == id).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ScheduledAt, now.AddSeconds(-1)).SetProperty(x => x.ExpiresAt, now.AddMinutes(14)));
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        JsonElement result;
        do
        {
            result = await client.GetFromJsonAsync<JsonElement>(path, deadline.Token);
            if (Field(result, "status") != "Completed") await Task.Delay(250, deadline.Token);
        } while (Field(result, "status") != "Completed");

        Assert.Equal("Updated", Field(Row(result, "1"), "status"));
        Assert.True(Row(result, "1").GetProperty("active").GetBoolean());
        Assert.Equal("changed_since_preview", Field(Row(result, "2"), "code"));
        var attempt = Assert.Single(qbo.Attempts);
        Assert.Equal((realm, entity, "1", "5"), (attempt.Realm, attempt.Entity, attempt.Id, attempt.Version));
        var expected = new UpdateField<string?>(before, after);
        Assert.Equal(entity switch
        {
            BulkEntity.Customer => new BulkUpdateChanges { PrimaryEmail = expected },
            BulkEntity.Vendor => new BulkUpdateChanges { PhoneNumber = expected },
            BulkEntity.Item when column == "SKU" => new BulkUpdateChanges { Sku = expected },
            BulkEntity.Item => new BulkUpdateChanges { SalesDescription = expected },
            _ => new BulkUpdateChanges { Description = expected }
        }, attempt.Changes);
        var history = await client.GetFromJsonAsync<JsonElement>($"{root}/runs?realmId={realm}");
        var run = Assert.Single(history.GetProperty("runs").EnumerateArray());
        Assert.Equal(id, run.GetProperty("jobId").GetGuid());
        Assert.Equal(entity.ToString(), Field(run, "entity"));
        Assert.Equal(path, Field(run, "detailsUrl"));
        var otherHistory = await client.GetFromJsonAsync<JsonElement>($"{otherRoot}/runs?realmId={realm}");
        Assert.Empty(otherHistory.GetProperty("runs").EnumerateArray());

        void AddScheduledTime(MultipartFormDataContent content)
        {
            if (scheduled) content.Add(new StringContent(scheduledAt.ToString("O", CultureInfo.InvariantCulture)), "scheduledAt");
        }
    }

    private static MultipartFormDataContent MakeListWorkbook(string realm, BulkEntity entity, string[][] rows)
    {
        using var workbook = new XLWorkbook();
        workbook.AddWorksheet("Updates").Cell("A1").InsertData(rows);
        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return MakeUpload(realm, entity, new ByteArrayContent(stream.ToArray()), "updates.xlsx");
    }

    private static MultipartFormDataContent MakeChangesUpload(string realm, BulkEntity entity, bool useWorkbook = false)
    {
        if (BulkAction.IsSalesDocument(entity) || entity == BulkEntity.RefundReceipt)
        {
            string[][] rows =
            [
                ["Id", "PrivateNote", "CustomerMemo"],
                ["1", entity == BulkEntity.SalesReceipt ? "Receipt checked" : "", "Thanks for your business"],
                ["2", "New note", ""], ["3", "Revised note", ""], ["4", "", new string('m', 1001)],
                ["5", "Old note", ""], ["6", "Cannot update", ""], ["7", "Check again when due", ""], ["9", "New note", ""]
            ];
            return entity == BulkEntity.CreditMemo || useWorkbook
                ? MakeListWorkbook(realm, entity, rows)
                : MakeUpload(realm, entity, new StringContent(string.Join('\n', rows.Select(row => string.Join(',', row)))), "updates.csv");
        }
        if (entity == BulkEntity.Estimate)
        {
            string[][] rows =
            [
                ["Id", "PrivateNote", "CustomerMemo", "ExpirationDate"],
                ["1", "Reviewed", "Offer extended", "2027-01-31"], ["2", "New note", "", ""],
                ["3", "Revised note", "", ""], ["4", "", "", "2026-11-30"], ["5", "Old note", "", "2027-01-01"],
                ["6", "Cannot update", "", ""], ["7", "Recheck when due", "", ""],
                ["8", "", "", "later"], ["9", "New note", "", ""]
            ];
            return MakeListWorkbook(realm, entity, rows);
        }
        if (BulkAction.IsPayment(entity) || entity is BulkEntity.VendorCredit or BulkEntity.Transfer)
        {
            string[][] rows =
            [
                ["Id", "PrivateNote"],
                ["1", "Reviewed"], ["2", "New note"], ["3", "Revised note"],
                ["4", new string('n', 4001)], ["5", "Old note"], ["6", "Cannot update"],
                ["7", "Recheck when due"], ["9", "New note"]
            ];
            return entity == BulkEntity.BillPayment || useWorkbook
                ? MakeListWorkbook(realm, entity, rows)
                : MakeUpload(realm, entity, new StringContent(string.Join('\n', rows.Select(row => string.Join(',', row)))), "updates.csv");
        }

        if (entity == BulkEntity.PurchaseOrder)
            return MakeUpload(realm, entity, new StringContent("Id,PrivateNote\n1,Reviewed\n2,New note\n3,Revised note\n4," +
                new string('n', 4001) + "\n5,Old note\n9,New note"), "updates.csv");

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

        public Task<IReadOnlyList<UpdateRecord>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<UpdateRecord>>(ids.Where(id => id != "9")
                .Select(id =>
                {
                    var version = id == "2" && secondRecordChanged ? "6" : "5";
                    return BulkAction.IsDelete(entity)
                        ? new UpdateRecord(id, version, "Ref-" + id, new DateOnly(2026, 12, 1), "Test payee",
                            new DateOnly(2027, 1, 1), entity == BulkEntity.Transfer && id == "1" ? "[Ref MOVE-1] Old note" : "Old note")
                        {
                            CustomerMemo = "Old customer memo",
                            ExpirationDate = entity == BulkEntity.Estimate ? new DateOnly(2027, 1, 1) : null,
                            ProtectionCode = entity switch
                            {
                                BulkEntity.Estimate when id == "6" || (id == "7" && secondRecordChanged) => "converted_estimate",
                                BulkEntity.SalesReceipt or BulkEntity.CreditMemo when id == "6" || (id == "7" && secondRecordChanged)
                                    => "voided_transaction",
                                BulkEntity.Payment when id == "6" || (id == "7" && secondRecordChanged) => "processed_payment",
                                BulkEntity.BillPayment when id == "6" || (id == "7" && secondRecordChanged) => "voided_transaction",
                                BulkEntity.RefundReceipt when id == "6" || (id == "7" && secondRecordChanged) => "processed_refund",
                                BulkEntity.VendorCredit when id == "7" && secondRecordChanged => "applied_payment_or_credit",
                                BulkEntity.Transfer when id == "7" && secondRecordChanged => "voided_transaction",
                                _ => null
                            }
                        }
                        : new UpdateRecord(id, version)
                        {
                            Name = "Test " + entity, Active = true, PrimaryEmail = "old@example.test",
                            PhoneNumber = "555-0100", Sku = "old-sku", SalesDescription = "Old description",
                            Description = "Old description"
                        };
                }).ToArray());

        public Task UpdateAsync(string realmId, BulkEntity entity, string id, string syncToken, BulkUpdateChanges changes, CancellationToken ct)
        {
            Attempts.Enqueue((realmId, entity, id, syncToken, changes));
            return id == "3" ? Task.FromException(new HttpRequestException("Simulated uncertain outcome")) : Task.CompletedTask;
        }
    }
}
