using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;

namespace TransactionPro.IntegrationTests;

public sealed class ApiDocumentationTests
{
    [Fact]
    public async Task DevelopmentReferenceDocumentsIntuitAndInvoiceUpload()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseEnvironment("Development")
            .UseSetting("ConnectionStrings:Postgres", postgres.GetConnectionString())
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var reference = await client.GetAsync("/scalar/v1");
        Assert.True(reference.IsSuccessStatusCode);
        Assert.Contains("text/html", reference.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var paths = document.RootElement.GetProperty("paths");
        var preview = paths.GetProperty("/api/imports/preview").GetProperty("post");
        var multipart = preview.GetProperty("requestBody").GetProperty("content").GetProperty("multipart/form-data");
        var schema = multipart.GetProperty("schema");
        if (schema.TryGetProperty("$ref", out _))
            schema = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("PreviewUploadForm");
        Assert.True(schema.TryGetProperty("properties", out var properties), schema.GetRawText());
        Assert.True(properties.TryGetProperty("file", out var file), properties.GetRawText());
        Assert.Equal("binary", file.GetProperty("format").GetString());
        Assert.True(properties.TryGetProperty("realmId", out _));
        Assert.True(properties.TryGetProperty("region", out _));
        Assert.False(document.RootElement.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("ApiKey", out _));
        var bearer = document.RootElement.GetProperty("components").GetProperty("securitySchemes").GetProperty("Bearer");
        Assert.Equal("bearer", bearer.GetProperty("scheme").GetString());
        Assert.True(preview.GetProperty("security").GetArrayLength() > 0);
        var customerPreview = paths.GetProperty("/api/imports/payments/preview").GetProperty("post");
        Assert.Contains("PaymentWithCreditMemo", customerPreview.GetProperty("description").GetString());
        Assert.Contains("receivedAmount", customerPreview.GetProperty("description").GetString());
        var billPreview = paths.GetProperty("/api/imports/bill-payments/preview").GetProperty("post");
        Assert.Contains("CreditCard", billPreview.GetProperty("description").GetString());
        Assert.Contains("PayType", billPreview.GetProperty("description").GetString());
        Assert.Contains("fundedAmount", billPreview.GetProperty("description").GetString());
        Assert.Contains("BillPaymentCreditCardWithVendorCredit", billPreview.GetProperty("description").GetString());
        Assert.Contains("BillPaymentGrouped", billPreview.GetProperty("description").GetString());
        Assert.DoesNotContain("Check only", billPreview.GetProperty("description").GetString());
        var paymentUpload = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("PaymentUploadForm");
        Assert.Equal("binary", paymentUpload.GetProperty("properties").GetProperty("file").GetProperty("format").GetString());
        Assert.True(billPreview.GetProperty("responses").TryGetProperty("200", out _));
        Assert.True(paths.TryGetProperty("/api/imports/bill-payments/{jobId}/submit", out var billSubmit));
        Assert.True(billSubmit.GetProperty("post").GetProperty("requestBody").GetProperty("content").TryGetProperty("application/json", out _));
        var previewRow = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("PaymentPreviewRow");
        Assert.True(previewRow.GetProperty("properties").TryGetProperty("payType", out _));
        Assert.True(previewRow.GetProperty("properties").TryGetProperty("fundedAmount", out _));
        Assert.True(previewRow.GetProperty("properties").TryGetProperty("billAllocations", out _));
        Assert.True(previewRow.GetProperty("properties").TryGetProperty("receivedAmount", out _));
        var allocation = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("PaymentPreviewAllocation");
        Assert.True(allocation.GetProperty("properties").TryGetProperty("creditMemoId", out _));
        Assert.False(paths.TryGetProperty("/api/auth/register", out _));
        foreach (var path in new[] { "/api/auth/intuit/start", "/api/auth/intuit/callback", "/api/auth/intuit/exchange", "/api/auth/intuit/refresh",
            "/api/plans", "/api/subscriptions", "/api/subscriptions/trial", "/api/subscriptions/selection", "/api/entitlements" })
            Assert.True(paths.TryGetProperty(path, out _), $"Missing OpenAPI operation at {path}");
        Assert.False(paths.GetProperty("/oauth/callback").GetProperty("get").TryGetProperty("security", out _));
    }
}
