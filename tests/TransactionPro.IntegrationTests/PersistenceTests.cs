using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using TransactionPro.Infrastructure;
using TransactionPro.Core;
using System.Text.Json;

namespace TransactionPro.IntegrationTests;

public class PersistenceTests
{
    [Fact]
    public async Task SameDocumentNumberCanExistInSeparateRealmsButNotTwiceInOneJob()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var a = new ImportJob { Id = Guid.NewGuid(), RealmId = "realm-a", OperatorId = "admin", Region = "US", PayloadJson = "[]" };
        var b = new ImportJob { Id = Guid.NewGuid(), RealmId = "realm-b", OperatorId = "admin", Region = "US", PayloadJson = "[]" };
        db.ImportJobs.AddRange(a, b);
        db.InvoiceAttempts.AddRange(new InvoiceAttempt { JobId = a.Id, RealmId = "realm-a", RefNumber = "INV-1" }, new InvoiceAttempt { JobId = b.Id, RealmId = "realm-b", RefNumber = "INV-1" });
        await db.SaveChangesAsync();
        db.InvoiceAttempts.Add(new InvoiceAttempt { JobId = a.Id, RealmId = "realm-a", RefNumber = "INV-1" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task SameRealmDocumentNumberCannotBeQueuedInSeparateJobs()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var a = new ImportJob { RealmId = "realm", OperatorId = "admin" };
        var b = new ImportJob { RealmId = "realm", OperatorId = "admin" };
        db.ImportJobs.AddRange(a,b);
        db.InvoiceAttempts.AddRange(new InvoiceAttempt { JobId = a.Id, RealmId = "realm", RefNumber = "INV-1" }, new InvoiceAttempt { JobId = b.Id, RealmId = "realm", RefNumber = "INV-1" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task DuplicateDocumentAcrossJobsGetsActionableConflict()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var prepared = new PreparedInvoice("A", "1", new DateOnly(2026,12,1), Region.US, [new PreparedLine("2", "", 1, 10, 10, "", 2)], [2], []);
        var a = new ImportJob { RealmId = "realm", OperatorId = "admin", PayloadJson = JsonSerializer.Serialize(new[] { prepared }) };
        var lower = prepared with { RefNumber = "a" };
        var b = new ImportJob { RealmId = "realm", OperatorId = "admin", PayloadJson = JsonSerializer.Serialize(new[] { lower }) };
        db.ImportJobs.AddRange(a,b);
        await db.SaveChangesAsync();
        var service = new ImportService(db, new NoopQbo());
        await service.SubmitAsync("admin", "realm", a.Id, 1, ["A"], CancellationToken.None);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SubmitAsync("admin", "realm", b.Id, 1, ["a"], CancellationToken.None));
        Assert.Contains("already queued", error.Message);
    }

    [Fact]
    public async Task RepeatedSubmitCreatesOneAttempt()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var prepared = new PreparedInvoice("A", "1", new DateOnly(2026,12,1), Region.US, [new PreparedLine("2", "", 1, 10, 10, "", 2)], [2], []);
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", PayloadJson = JsonSerializer.Serialize(new[] { prepared }) };
        db.ImportJobs.Add(job);
        await db.SaveChangesAsync();
        var service = new ImportService(db, new NoopQbo());
        await service.SubmitAsync("admin", "realm", job.Id, 1, ["a"], CancellationToken.None);
        await service.SubmitAsync("admin", "realm", job.Id, 1, ["a"], CancellationToken.None);
        Assert.Equal(1, await db.InvoiceAttempts.CountAsync());
        Assert.Equal("A", (await db.InvoiceAttempts.AsNoTracking().SingleAsync()).RefNumber);
    }

    [Fact]
    public async Task ExplicitRetryRequeuesOnlyAfterQboShowsNoExistingInvoice()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", Status = "Completed" };
        db.ImportJobs.Add(job);
        db.InvoiceAttempts.Add(new InvoiceAttempt { JobId = job.Id, RealmId = "realm", RefNumber = "A", State = "NeedsReview" });
        await db.SaveChangesAsync();
        var service = new ImportService(db, new NoopQbo());
        await service.RetryAsync("admin", "realm", job.Id, "A", CancellationToken.None);
        Assert.Equal("Pending", (await db.InvoiceAttempts.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task LostCreateResponseDoesNotCauseSecondInvoiceCreate()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var prepared = new PreparedInvoice("A", "1", new DateOnly(2026,12,1), Region.US, [new PreparedLine("2", "", 1, 10, 10, "", 2)], [2], []);
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", PayloadJson = JsonSerializer.Serialize(new[] { prepared }) };
        db.ImportJobs.Add(job);
        await db.SaveChangesAsync();
        var qbo = new LostResponseQbo();
        var service = new ImportService(db, qbo);
        await service.SubmitAsync("admin", "realm", job.Id, 1, ["A"], CancellationToken.None);
        await service.RunOneAsync(CancellationToken.None);
        Assert.Equal("NeedsReview", (await db.InvoiceAttempts.AsNoTracking().SingleAsync()).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RetryAsync("admin", "realm", job.Id, "A", CancellationToken.None));
        Assert.Equal(1, qbo.Creates);
    }

    private sealed class LostResponseQbo : IQboGateway
    {
        public int Creates { get; private set; }
        public Task<string> GetCountryAsync(string realmId, CancellationToken ct = default) => Task.FromResult("US");
        public Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("1");
        public Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("2");
        public Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("3");
        public Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct = default) => Task.FromResult<string?>(Creates > 0 ? "qbo-1" : null);
        public Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct = default)
        { Creates++; throw new TimeoutException("Response lost after QBO creation"); }
    }

    private sealed class NoopQbo : IQboGateway
    {
        public Task<string> GetCountryAsync(string realmId, CancellationToken ct = default) => Task.FromResult("US");
        public Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("1");
        public Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("2");
        public Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("3");
        public Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct = default) => Task.FromResult("3");
    }
}
