using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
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

public sealed class BillImportApiTests
{
    [Theory]
    [InlineData(false, "US")]
    [InlineData(true, "NonUS")]
    public async Task PreviewValidatesBillsAndOnlyQueuesSelectedValidDocuments(bool workbook, string region)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var gateway = new FakeBills(region == "US" ? "USA" : "CAN", failFirstWrite: workbook);
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .ConfigureServices(services =>
            {
                services.RemoveAll<IBillGateway>();
                services.AddSingleton<IBillGateway>(gateway);
            }).UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
              .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        await IntuitTestSession.AuthorizeAsync(factory, client, "bill-owner@example.test");
        using var created = await client.PostAsJsonAsync("/api/organizations", new { name = "Bill workspace" });
        created.EnsureSuccessStatusCode();
        using var organization = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var orgId = organization.RootElement.GetProperty("id").GetGuid();
        client.DefaultRequestHeaders.Add("X-Organization-Id", orgId.ToString());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
            db.RealmConnections.Add(new RealmConnection { RealmId = "bill-realm", OrganizationId = orgId, OperatorId = orgId.ToString() });
            await db.SaveChangesAsync();
        }
        using var trial = await client.PostAsync("/api/subscriptions/trial", null);
        trial.EnsureSuccessStatusCode();

        var rows = new[]
        {
            new[] { "RefNumber", "Vendor", "TxnDate", "ExpenseAccount", "ExpenseAmount", "LineItem", "LineQty", "LineUnitPrice" },
            ["GOOD", "Acme", "2026-11-01", "Office", "25.00", "", "", ""],
            ["GOOD", "", "", "", "", "Parts", "2", "5.50"],
            ["BAD", "Unknown", "2026-11-01", "Office", "4", "", "", ""],
            ["DUP", "Acme", "2026-11-01", "Office", "12", "", "", ""]
        };
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("bill-realm"), "realmId");
        form.Add(new StringContent(region), "region");
        if (workbook)
        {
            using var book = new XLWorkbook();
            book.AddWorksheet("Instructions");
            var sheet = book.AddWorksheet("Bills");
            for (var row = 0; row < rows.Length; row++)
                for (var column = 0; column < rows[row].Length; column++)
                    sheet.Cell(row + 1, column + 1).Value = rows[row][column];
            sheet.Cell(2, 3).Value = new DateTime(2026, 11, 1);
            using var stream = new MemoryStream();
            book.SaveAs(stream);
            form.Add(new ByteArrayContent(stream.ToArray()), "file", "bills.xlsx");
            form.Add(new StringContent("Bills"), "sheetName");
        }
        else
            form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(string.Join("\n", rows.Select(row => string.Join(',', row))))),
                "file", "bills.csv");

        using var preview = await client.PostAsync("/api/imports/bills/preview", form);
        preview.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await preview.Content.ReadAsStringAsync());
        var result = json.RootElement;
        var jobId = result.GetProperty("jobId").GetGuid();
        var version = result.GetProperty("previewVersion").GetInt32();
        var bills = result.GetProperty("bills");
        Assert.Equal(2, bills[0].GetProperty("lines").GetArrayLength());
        Assert.Empty(bills[0].GetProperty("issues").EnumerateArray());
        Assert.Contains(bills[1].GetProperty("issues").EnumerateArray(), x => x.GetProperty("code").GetString() == "REFERENCE_NOT_FOUND");
        Assert.Contains(bills[2].GetProperty("issues").EnumerateArray(), x => x.GetProperty("code").GetString() == "DUPLICATE_BILL");
        Assert.Empty(gateway.Created);

        var submitPath = $"/api/imports/bills/{jobId}/submit";
        var selection = new SubmitRequest("bill-realm", version, ["GOOD", "BAD"]);
        using var invoicePath = await client.PostAsJsonAsync($"/api/imports/{jobId}/submit", selection);
        Assert.Equal(HttpStatusCode.NotFound, invoicePath.StatusCode);
        using var invalid = await client.PostAsJsonAsync(submitPath, selection);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var accepted = await client.PostAsJsonAsync(submitPath, selection with { RefNumbers = ["good"] });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        async Task<string?> WaitForAttemptAsync(string expected)
        {
            string? state = null;
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(300);
                using var status = JsonDocument.Parse(await client.GetStringAsync(accepted.Headers.Location));
                state = status.RootElement.GetProperty("attempts")[0].GetProperty("state").GetString();
                if (state == expected) break;
            }
            return state;
        }
        if (workbook)
        {
            Assert.Equal("NeedsReview", await WaitForAttemptAsync("NeedsReview"));
            Assert.Equal(1, gateway.AttemptCount);
            using var retry = await client.PostAsync($"/api/imports/bills/{jobId}/retry/GOOD?realmId=bill-realm", null);
            Assert.Equal(HttpStatusCode.Accepted, retry.StatusCode);
        }
        Assert.Equal("Succeeded", await WaitForAttemptAsync("Succeeded"));
        Assert.Equal("GOOD", Assert.Single(gateway.Created).RefNumber);
        var csv = await client.GetStringAsync($"/api/imports/{jobId}/results.csv?realmId=bill-realm");
        Assert.Contains("\"2;3\",\"Succeeded\",\"qbo-bill-1\"", csv);
        Assert.DoesNotContain("BAD", csv);
    }

    private sealed class FakeBills(string country, bool failFirstWrite) : IBillGateway
    {
        private int attempts;
        public int AttemptCount => Volatile.Read(ref attempts);
        public ConcurrentBag<PreparedBill> Created { get; } = [];

        public Task<string> GetCountryAsync(string realmId, CancellationToken ct) => Task.FromResult(country);

        public Task<string?> ResolveAsync(string realmId, BillReference type, string name, CancellationToken ct) =>
            Task.FromResult<string?>((type, name) switch
            {
                (BillReference.Vendor, "Acme") => "1",
                (BillReference.ExpenseAccount, "Office") => "2",
                (BillReference.Item, "Parts") => "3",
                _ => null
            });

        public Task<string?> FindBillIdAsync(string realmId, string vendorId, string refNumber, CancellationToken ct) =>
            Task.FromResult<string?>(refNumber == "DUP" ? "existing-bill" : null);

        public Task<string> CreateBillAsync(string realmId, PreparedBill bill, CancellationToken ct)
        {
            if (Interlocked.Increment(ref attempts) == 1 && failFirstWrite) throw new TimeoutException();
            Created.Add(bill);
            return Task.FromResult("qbo-bill-1");
        }
    }
}
