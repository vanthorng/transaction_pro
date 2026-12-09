using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Testcontainers.PostgreSql;

namespace TransactionPro.IntegrationTests;

public sealed class StartupConfigurationTests
{
    [Fact]
    public void MalformedTokenKeyFailsBeforeDatabaseConnection()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", "Host=127.0.0.1;Port=1;Database=unused;Username=none;Password=none;Timeout=1")
            .UseSetting("Operator:ApiKey", "local-test-key")
            .UseSetting("Qbo:TokenEncryptionKey", "bad-key"));
        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("TokenEncryptionKey", error.ToString());
    }

    [Fact]
    public async Task SeparatePasswordSettingAcceptsSemicolon()
    {
        const string password = "local;punctuation";
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase("transaction_pro_test").WithUsername("postgres").WithPassword(password).Build();
        await postgres.StartAsync();
        var connection = new NpgsqlConnectionStringBuilder
        { Host = postgres.Hostname, Port = postgres.GetMappedPublicPort(5432), Database = "transaction_pro_test", Username = "postgres" };
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host
            .UseSetting("ConnectionStrings:Postgres", connection.ConnectionString)
            .UseSetting("ConnectionStrings:PostgresPassword", password)
            .UseSetting("Operator:ApiKey", "local-test-key")
            .UseSetting("Qbo:TokenEncryptionKey", Convert.ToBase64String(new byte[32])));
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health");
        Assert.True(response.IsSuccessStatusCode);
    }
}
