using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

public sealed class SubscriptionApiTests
{
    [Fact]
    public async Task MigrationPreservesActiveAndExpiredTrials()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync("20261209102404_TenantMappingNames");
        var activeStart = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var expiredStart = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var active = new Organization { Name = "Active", TrialStartedAt = activeStart, TrialEndsAt = activeStart.AddDays(30) };
        var expired = new Organization { Name = "Expired", TrialStartedAt = expiredStart, TrialEndsAt = expiredStart.AddDays(30) };
        db.Organizations.AddRange(active, expired);
        var legacy = await db.Organizations.SingleAsync(x => x.Id == TenantIds.Legacy);
        legacy.IsClaimed = true;
        db.ImportJobs.Add(new ImportJob { OrganizationId = active.Id, RealmId = "active-realm", OperatorId = active.Id.ToString(), FileName = "old.csv" });
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();
        await db.Database.MigrateAsync();

        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", active.Id).SingleAsync());
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", expired.Id).SingleAsync());
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", TenantIds.Legacy).SingleAsync());
        Assert.Equal(activeStart, await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT \"StartedAt\" AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", active.Id).SingleAsync());
        Assert.Equal(expiredStart.AddDays(30), await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT \"EndsAt\" AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", expired.Id).SingleAsync());
        Assert.Equal("old.csv", await db.ImportJobs.Where(x => x.OrganizationId == active.Id).Select(x => x.FileName).SingleAsync());
    }

    [Fact]
    public async Task MigratedExtraConnectionsRemainVisible()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync("20261209102404_TenantMappingNames");
        var org = new Organization { Name = "Two companies", TrialStartedAt = DateTimeOffset.UtcNow.AddDays(-1),
            TrialEndsAt = DateTimeOffset.UtcNow.AddDays(29) };
        db.Organizations.Add(org);
        db.RealmConnections.AddRange(
            new RealmConnection { RealmId = "one", OrganizationId = org.Id, OperatorId = org.Id.ToString() },
            new RealmConnection { RealmId = "two", OrganizationId = org.Id, OperatorId = org.Id.ToString() });
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync();

        Assert.Equal(2, await db.RealmConnections.CountAsync(x => x.OrganizationId == org.Id && x.IsConnected));
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*)::int AS \"Value\" FROM \"OrganizationSubscriptions\" WHERE \"OrganizationId\" = {0}", org.Id).SingleAsync());
    }
}
