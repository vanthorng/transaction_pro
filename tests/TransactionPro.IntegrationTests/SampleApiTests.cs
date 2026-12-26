using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class SampleApiTests
{
    private const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string OriginalName = "Transaction_Pro_Importer_Online_Sample_Import_Files_-_US_Version.xlsx";
    private const string NonUsOriginalName = "Transaction_Pro_Importer_Online_Sample_Import_Files_-_Non-US_Version.xlsx";

    [Fact]
    public async Task ScalarSamplesAreAuthenticatedAndMatchSupportedFormatsWithoutAnOrganization()
    {
        var directory = Directory.CreateTempSubdirectory("transaction-pro-samples-");
        try
        {
            using var workbook = new XLWorkbook();
            workbook.AddWorksheet("Original").Cell(1, 1).Value = "Original test workbook";
            using var source = new MemoryStream();
            workbook.SaveAs(source);
            var originalBytes = source.ToArray();
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, OriginalName), originalBytes);

            await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await postgres.StartAsync();
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
                .UseEnvironment("Development")
                .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
                .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32]))
                .UseSetting("Samples:OriginalsDirectory", directory.FullName));
            using var client = factory.CreateClient();
            foreach (var path in new[] { "/api/samples", "/api/samples/originals/us", "/api/samples/imports/Invoice/us", "/api/samples/exports/Invoice" })
            {
                using var rejected = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            }

            await IntuitTestSession.AuthorizeAsync(factory, client, "sample-reader@example.test");
            var samples = Assert.IsType<Sample[]>(await client.GetFromJsonAsync<Sample[]>("/api/samples"));
            Assert.All(samples, sample => Assert.Contains(sample.Kind, new[] { "original", "import", "export" }));
            var originals = samples.Where(sample => sample.Kind == "original").ToArray();
            Assert.Equal(new[] { "us", "non-us" }, originals.Select(sample => sample.Region));
            Assert.True(originals[0].Available);
            Assert.False(originals[1].Available);
            using var original = await client.GetAsync(originals[0].DownloadPath);
            original.EnsureSuccessStatusCode();
            Assert.Equal(OriginalName, AttachmentName(original));
            Assert.Equal(Xlsx, original.Content.Headers.ContentType?.MediaType);
            Assert.Equal(originalBytes, await original.Content.ReadAsByteArrayAsync());

            var templates = samples.Where(sample => sample.Kind == "import").ToArray();
            var regionalRecords = new[] { "Invoice", "Bill", "SalesReceipt", "CreditMemo", "Estimate", "PurchaseOrder", "RefundReceipt", "VendorCredit" };
            var commonRecords = new[] { "Payment", "PaymentWithCreditMemo", "BillPayment", "BillPaymentWithVendorCredit", "BillPaymentCreditCard", "BillPaymentCreditCardWithVendorCredit", "BillPaymentGrouped", "JournalEntry", "Deposit", "LinkedDeposit", "Transfer", "Expense", "CreditCardCredit", "TimeActivity", "Customer", "Vendor", "Item", "Account", "Class", "Location" };
            var expectedTemplates = regionalRecords.SelectMany(entity => new[] { (entity, "us"), (entity, "non-us") })
                .Concat(commonRecords.Select(entity => (entity, "any")));
            Assert.Equal(expectedTemplates.Order(), templates.Select(sample => (sample.Entity!, sample.Region!)).Order());
            foreach (var sample in templates)
            {
                Assert.True(sample.Available);
                using var response = await client.GetAsync(sample.DownloadPath);
                response.EnsureSuccessStatusCode();
                Assert.Equal(sample.FileName, AttachmentName(response));
                Assert.Equal(Xlsx, response.Content.Headers.ContentType?.MediaType);
                await using var content = await response.Content.ReadAsStreamAsync();
                var document = new TabularReader().Read(content, sample.FileName, null);
                Assert.Single(document.SheetNames);
                Assert.NotEmpty(document.Rows);
                if (ImportScheduleMapping.NormalizeEntity(sample.Entity) is not null)
                {
                    var mapping = JsonSerializer.Serialize(document.Headers.ToDictionary(header => header));
                    Assert.Equal(document.Rows.Count, ImportScheduleMapping.Apply(sample.Entity!, document, mapping).Rows.Count);
                }
                if (sample.Entity is "Invoice")
                {
                    Assert.Equal(2, document.Rows.Count);
                    Assert.Single(document.Rows.Select(row => row.Get("RefNumber")).Distinct());
                    var taxField = sample.Region == "us" ? "LineTaxable" : "LineTaxCode";
                    Assert.Contains(taxField, document.Headers);
                    Assert.DoesNotContain(sample.Region == "us" ? "LineTaxCode" : "LineTaxable", document.Headers);
                }
                if (sample.Region == "non-us")
                    Assert.All(document.Rows, row => Assert.Equal("TaxExcluded", row.Get("AmountsInclTax")));
                if (sample.Entity is "JournalEntry")
                {
                    Assert.Equal(new[] { "Debit", "Credit" }, document.Rows.Select(row => row.Get("PostingType")));
                    Assert.Single(document.Rows.Select(row => row.Get("Amount")).Distinct());
                }
                if (sample.Entity is "Expense" or "CreditCardCredit")
                {
                    var (supported, required) = PreviewLedgerImports.MappingSchema(Enum.Parse<LedgerImportEntity>(sample.Entity));
                    Assert.All(required, field => Assert.Contains(field, document.Headers));
                    Assert.All(document.Headers, field => Assert.Contains(field, supported));
                }
                if (sample.Entity is "PaymentWithCreditMemo")
                {
                    var groups = document.Rows.GroupBy(row => row.Get("RefNumber")).ToArray();
                    Assert.Equal(2, groups.Length);
                    Assert.All(groups, group => Assert.Equal(2, group.Select(row => row.Get("InvoiceId")).Distinct().Count()));
                    Assert.Equal(new[] { "610", "611", "612", "613" }, document.Rows.Select(row => row.Get("CreditMemoId")));
                    Assert.Empty(groups[1].First().Get("AccountId"));
                    var mapping = JsonSerializer.Serialize(document.Headers.ToDictionary(header => header));
                    Assert.Equal(4, ImportScheduleMapping.Apply("Payment", document, mapping).Rows.Count);
                }
                if (sample.Entity is "BillPaymentGrouped")
                {
                    var groups = document.Rows.GroupBy(row => row.Get("RefNumber")).ToArray();
                    Assert.Equal(new[] { "Check", "CreditCard" }, groups.Select(group => group.First().Get("PayType")));
                    Assert.All(groups, group => Assert.Equal(2, group.Select(row => row.Get("BillId")).Distinct().Count()));
                    Assert.All(groups, group => Assert.Contains(group, row => row.Get("VendorCreditId").Length > 0));
                    var mapping = JsonSerializer.Serialize(document.Headers.ToDictionary(header => header));
                    Assert.Equal(4, ImportScheduleMapping.Apply("BillPayment", document, mapping).Rows.Count);
                }
                if (sample.Entity is "BillPaymentCreditCard")
                {
                    Assert.Equal("CreditCard", Assert.Single(document.Rows).Get("PayType"));
                    Assert.Equal("42", document.Rows[0].Get("AccountId"));
                    var mapping = JsonSerializer.Serialize(document.Headers.ToDictionary(header => header));
                    Assert.Single(ImportScheduleMapping.Apply("BillPayment", document, mapping).Rows);
                    Assert.Contains("credit card", sample.Guidance, StringComparison.OrdinalIgnoreCase);
                }
                if (sample.Entity is "BillPaymentCreditCardWithVendorCredit")
                {
                    Assert.Equal(new[] { "25.00", "50.00" }, document.Rows.Select(x => x.Get("CreditAmount")));
                    Assert.Equal(new[] { "100.00", "50.00" }, document.Rows.Select(x => x.Get("Amount")));
                    Assert.All(document.Rows, row => Assert.Equal("CreditCard", row.Get("PayType")));
                    Assert.Equal(2, document.Rows.Select(x => x.Get("BillId")).Distinct().Count());
                    Assert.Equal(2, document.Rows.Select(x => x.Get("VendorCreditId")).Distinct().Count());
                    var mapping = JsonSerializer.Serialize(document.Headers.ToDictionary(header => header));
                    Assert.Equal(2, ImportScheduleMapping.Apply("BillPayment", document, mapping).Rows.Count);
                    Assert.Contains("fundedAmount", sample.Guidance);
                }
                if (sample.Entity is "BillPaymentWithVendorCredit")
                {
                    Assert.Equal(new[] { "25.00", "50.00" }, document.Rows.Select(row => row.Get("CreditAmount")));
                    Assert.Equal(new[] { "510", "511" }, document.Rows.Select(row => row.Get("VendorCreditId")));
                }
                if (sample.Entity is "TimeActivity")
                {
                    Assert.Contains("TxnDate", document.Headers);
                    Assert.Equal(new[] { "Employee", "Vendor" }, document.Rows.Select(row => row.Get("NameOf")));
                    Assert.Equal(new[] { "35", "0" }, document.Rows.Select(row => row.Get("Minutes")));
                }
                if (sample.Entity is "Class" or "Location")
                {
                    Assert.Equal(new[] { "Name", "ParentId" }, document.Headers);
                    Assert.Equal(new[] { "", "51" }, document.Rows.Select(row => row.Get("ParentId")));
                    using var workbookBytes = new MemoryStream(await response.Content.ReadAsByteArrayAsync());
                    using var classificationWorkbook = new ClosedXML.Excel.XLWorkbook(workbookBytes);
                    var format = classificationWorkbook.Worksheet(1).Cell(3, 2).Style.NumberFormat;
                    Assert.True(format.Format == "@" || format.NumberFormatId == 49);
                }
                if (sample.Entity is "Payment")
                {
                    Assert.Equal(2, document.Rows.Count);
                    Assert.Single(document.Rows.Select(row => row.Get("RefNumber")).Distinct());
                    Assert.Equal(new[] { "310", "311" }, document.Rows.Select(row => row.Get("InvoiceId")));
                    Assert.Equal(new[] { "75.00", "25.00" }, document.Rows.Select(row => row.Get("Amount")));
                }
                if (sample.Entity is "LinkedDeposit")
                {
                    Assert.All(LinkedDeposits.MappingSchema().Required, name => Assert.Contains(name, document.Headers));
                    Assert.Single(document.Rows.Select(row => row.Get("RefNumber")).Distinct());
                    Assert.Equal(new[] { "Payment", "SalesReceipt" }, document.Rows.Select(row => row.Get("LinkedTxnType")));
                }
                if (sample.Entity is "Deposit")
                    Assert.All(new[] { "DepositToAccountId", "AccountId", "Amount" }, name => Assert.Contains(name, document.Headers));
            }

            var exports = samples.Where(sample => sample.Kind == "export").ToArray();
            Assert.Equal(ExportSpec.Supported.Keys.Order(), exports.Select(sample => sample.Entity).Order());
            foreach (var sample in exports)
            {
                Assert.True(sample.Available);
                using var response = await client.GetAsync(sample.DownloadPath);
                response.EnsureSuccessStatusCode();
                Assert.Equal(sample.FileName, AttachmentName(response));
                Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
                await using var content = await response.Content.ReadAsStreamAsync();
                var document = new TabularReader().Read(content, sample.FileName, null);
                Assert.Equal(ExportSpec.Supported[sample.Entity!], document.Headers);
                Assert.NotEmpty(Assert.Single(document.Rows).Get("Id"));
            }

            foreach (var path in new[] { originals[1].DownloadPath, "/api/samples/originals/other", "/api/samples/imports/Invoice/any",
                "/api/samples/imports/Checks/us", "/api/samples/exports/BankStatement" })
            {
                using var missing = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            }

            workbook.Worksheet(1).Cell(1, 1).Value = "Non-US original test workbook";
            using var nonUsSource = new MemoryStream();
            workbook.SaveAs(nonUsSource);
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, NonUsOriginalName), nonUsSource.ToArray());
            using var nonUsOriginal = await client.GetAsync(originals[1].DownloadPath);
            nonUsOriginal.EnsureSuccessStatusCode();
            Assert.Equal(NonUsOriginalName, AttachmentName(nonUsOriginal));
            Assert.Equal(nonUsSource.ToArray(), await nonUsOriginal.Content.ReadAsByteArrayAsync());

            using var reference = await client.GetAsync("/scalar/v1");
            reference.EnsureSuccessStatusCode();
            using var spec = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
            var paths = spec.RootElement.GetProperty("paths");
            foreach (var (path, mediaType) in new[]
            {
                ("/api/samples/originals/{region}", Xlsx), ("/api/samples/imports/{entity}/{region}", Xlsx),
                ("/api/samples/exports/{entity}", "text/csv")
            })
            {
                var get = paths.GetProperty(path).GetProperty("get");
                Assert.True(get.GetProperty("security")[0].TryGetProperty("Bearer", out _));
                Assert.DoesNotContain(get.GetProperty("parameters").EnumerateArray(),
                    parameter => parameter.GetProperty("name").GetString() == "X-Organization-Id");
                var schema = get.GetProperty("responses").GetProperty("200").GetProperty("content")
                    .GetProperty(mediaType).GetProperty("schema");
                Assert.Equal("binary", schema.GetProperty("format").GetString());
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string? AttachmentName(HttpResponseMessage response) =>
        response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"');

    private sealed record Sample(string Kind, string? Entity, string? Region, string FileName, bool Available, string DownloadPath, string Guidance);
}
