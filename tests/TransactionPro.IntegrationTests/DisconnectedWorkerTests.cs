using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class DisconnectedWorkerTests
{
    [Fact]
    public async Task ImportWorkerDoesNotClaimPendingWritesForDisconnectedCompany()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var job = new ImportJob { RealmId = "paused", OperatorId = "admin", Status = "Queued" };
        db.RealmConnections.Add(new RealmConnection { RealmId = "paused", OperatorId = "admin", IsConnected = false });
        db.ImportJobs.Add(job);
        db.InvoiceAttempts.Add(new InvoiceAttempt { JobId = job.Id, RealmId = "paused", RefNumber = "INV-1" });
        await db.SaveChangesAsync();
        Assert.Null(await new EfImportStore(db).ClaimNextAsync(CancellationToken.None));
    }
}
