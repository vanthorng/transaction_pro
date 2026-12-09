using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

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
}
