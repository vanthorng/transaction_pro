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
        Assert.False(paths.TryGetProperty("/api/auth/register", out _));
        foreach (var path in new[] { "/api/auth/intuit/start", "/api/auth/intuit/callback", "/api/auth/intuit/exchange", "/api/auth/intuit/refresh",
            "/api/plans", "/api/subscriptions", "/api/subscriptions/trial", "/api/subscriptions/selection", "/api/entitlements" })
            Assert.True(paths.TryGetProperty(path, out _), $"Missing OpenAPI operation at {path}");
        Assert.False(paths.GetProperty("/oauth/callback").GetProperty("get").TryGetProperty("security", out _));
    }
}
