using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Testcontainers.PostgreSql;
using TransactionPro.Infrastructure;
using TransactionPro.Application;
using TransactionPro.Domain;
using System.Text.Json;
using System.Net;
using System.Text;

namespace TransactionPro.IntegrationTests;

public class PersistenceTests
{
    [Fact]
    public async Task GroupedBillPaymentMigrationPreservesLegacyBillReservations()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261219050320_BillPaymentCreditReservations");
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", Entity = "BillPayment" };
        db.ImportJobs.Add(job);
        var uncertain = new InvoiceAttempt
        {
            JobId = job.Id, RealmId = "realm", RefNumber = "UNCERTAIN", ReferenceScope = "BillPayment",
            SecondaryKey = "42", State = "NeedsReview"
        };
        db.InvoiceAttempts.AddRange(uncertain, new InvoiceAttempt
        {
            JobId = job.Id, RealmId = "realm", RefNumber = "REJECTED", ReferenceScope = "BillPayment",
            SecondaryKey = "43", State = "Failed"
        });
        await db.SaveChangesAsync();

        await migrator.MigrateAsync();

        var reservation = await db.BillPaymentBillReservations.AsNoTracking().SingleAsync();
        Assert.Equal(("realm", "42", uncertain.Id), (reservation.RealmId, reservation.BillId, reservation.AttemptId));
    }

    [Fact]
    public async Task GroupedBillPaymentMigrationCannotDropOutstandingGroupedReservations()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", Entity = "BillPayment" };
        var attempt = new InvoiceAttempt
        {
            JobId = job.Id, RealmId = "realm", RefNumber = "GROUPED", ReferenceScope = "BillPayment", State = "NeedsReview"
        };
        db.ImportJobs.Add(job);
        db.InvoiceAttempts.Add(attempt);
        db.BillPaymentBillReservations.AddRange(
            new BillPaymentBillReservation { RealmId = "realm", BillId = "42", AttemptId = attempt.Id },
            new BillPaymentBillReservation { RealmId = "realm", BillId = "43", AttemptId = attempt.Id });
        await db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(
            () => migrator.MigrateAsync("20261219050320_BillPaymentCreditReservations"));
        Assert.Contains("outstanding grouped Bill Payments", error.MessageText);
        Assert.Equal(2, await db.BillPaymentBillReservations.CountAsync());
    }

    [Fact]
    public async Task CreditMemoDowngradeExpiresOnlyUnsubmittedPreviewsWithCustomerCredits()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var target = new PaymentTarget("5", "0", 100m, null);
        var allocation = new PaymentAllocation("42", 25m, target, 2);
        var payment = new PreparedPayment("PAY-1", "42", "5", "8", new(2026, 12, 12), 25m, "", target, [2], [],
            [allocation with { CreditMemo = new("84", 10m, new("5", "0", 50m, new(2026, 12, 10))) }]);
        var credited = new ImportJob { Entity = "Payment", RealmId = "realm", OperatorId = "admin",
            PayloadJson = JsonSerializer.Serialize(new[] { payment }) };
        var cash = new ImportJob { Entity = "Payment", RealmId = "realm", OperatorId = "admin",
            PayloadJson = JsonSerializer.Serialize(new[] { payment with { Allocations = [allocation] } }) };
        db.ImportJobs.AddRange(credited, cash);
        await db.SaveChangesAsync();

        await db.Database.MigrateAsync("20261226040512_GroupedBillPaymentReservations");

        var snapshots = await db.ImportJobs.AsNoTracking().ToDictionaryAsync(job => job.Id);
        Assert.Equal("Expired", snapshots[credited.Id].Status);
        Assert.Equal(2, snapshots[credited.Id].PreviewVersion);
        Assert.Equal("Preview", snapshots[cash.Id].Status);
        Assert.Equal(1, snapshots[cash.Id].PreviewVersion);
        Assert.Empty(await db.InvoiceAttempts.ToListAsync());
    }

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
        var service = new ImportWorkflow(new EfImportStore(db), new NoopQbo());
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
        var service = new ImportWorkflow(new EfImportStore(db), new NoopQbo());
        await service.SubmitAsync("admin", "realm", job.Id, 1, ["a"], CancellationToken.None);
        await service.SubmitAsync("admin", "realm", job.Id, 1, ["a"], CancellationToken.None);
        Assert.Equal(1, await db.InvoiceAttempts.CountAsync());
        Assert.Equal("A", (await db.InvoiceAttempts.AsNoTracking().SingleAsync()).RefNumber);
    }

    [Fact]
    public async Task ConcurrentSubmitCreatesOneAttemptAndAuditEvent()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var seed = new ImportDbContext(options);
        await seed.Database.MigrateAsync();
        var prepared = new PreparedInvoice("A", "1", new DateOnly(2026, 12, 1), Region.US,
            [new PreparedLine("2", "", 1, 10, 10, "", 2)], [2], []);
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", PayloadJson = JsonSerializer.Serialize(new[] { prepared }) };
        seed.ImportJobs.Add(job);
        await seed.SaveChangesAsync();
        await using var first = new ImportDbContext(options);
        await using var second = new ImportDbContext(options);
        await Task.WhenAll(
            new ImportWorkflow(new EfImportStore(first), new NoopQbo()).SubmitAsync("admin", "realm", job.Id, 1, ["A"], CancellationToken.None),
            new ImportWorkflow(new EfImportStore(second), new NoopQbo()).SubmitAsync("admin", "realm", job.Id, 1, ["A"], CancellationToken.None));
        Assert.Equal(1, await seed.InvoiceAttempts.CountAsync());
        Assert.Equal(1, await seed.AuditEvents.CountAsync(x => x.Action == "ImportSubmitted"));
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
        var service = new ImportWorkflow(new EfImportStore(db), new NoopQbo());
        await service.RetryAsync("admin", "realm", job.Id, "A", CancellationToken.None);
        Assert.Equal("Pending", (await db.InvoiceAttempts.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task ConcurrentRetryWritesOneAuditEvent()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var seed = new ImportDbContext(options);
        await seed.Database.MigrateAsync();
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", Status = "Completed" };
        seed.ImportJobs.Add(job);
        seed.InvoiceAttempts.Add(new InvoiceAttempt { JobId = job.Id, RealmId = "realm", RefNumber = "A", State = "NeedsReview" });
        await seed.SaveChangesAsync();
        var qbo = new BarrierQbo();
        await using var db1 = new ImportDbContext(options);
        await using var db2 = new ImportDbContext(options);
        var attempts = await Task.WhenAll(
            Attempt(new ImportWorkflow(new EfImportStore(db1), qbo), job.Id),
            Attempt(new ImportWorkflow(new EfImportStore(db2), qbo), job.Id));
        Assert.Equal(1, attempts.Count(x => x));
        Assert.Equal(1, await seed.AuditEvents.CountAsync());
        static async Task<bool> Attempt(ImportWorkflow service, Guid id)
        {
            try { await service.RetryAsync("admin", "realm", id, "A", CancellationToken.None); return true; }
            catch (InvalidOperationException) { return false; }
        }
    }

    private sealed class BarrierQbo : IQboGateway
    {
        private int count;
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<string> GetCountryAsync(string realmId, CancellationToken ct = default) => Task.FromResult("US");
        public Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("1");
        public Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("2");
        public Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("3");
        public async Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct = default)
        { if (Interlocked.Increment(ref count) == 2) ready.TrySetResult(); await ready.Task.WaitAsync(ct); return null; }
        public Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct = default) => Task.FromResult("qbo-1");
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
        db.RealmConnections.Add(new RealmConnection { RealmId = "realm", OperatorId = "admin" });
        db.ImportJobs.Add(job);
        await db.SaveChangesAsync();
        var qbo = new LostResponseQbo();
        var service = new ImportWorkflow(new EfImportStore(db), qbo);
        await service.SubmitAsync("admin", "realm", job.Id, 1, ["A"], CancellationToken.None);
        await service.RunOneAsync(CancellationToken.None);
        Assert.Equal("NeedsReview", (await db.InvoiceAttempts.AsNoTracking().SingleAsync()).State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RetryAsync("admin", "realm", job.Id, "A", CancellationToken.None));
        Assert.Equal(1, qbo.Creates);
    }

    [Fact]
    public async Task RepeatedTokenReadUsesLatestPersistedRefreshResult()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var qboOptions = new QboOptions { ClientId = "id", ClientSecret = "secret", RedirectUri = "http://localhost/callback", TokenEncryptionKey = Convert.ToBase64String(new byte[32]) };
        var cipher = new TokenCipher(qboOptions);
        db.RealmConnections.Add(new RealmConnection { RealmId = "realm", OperatorId = "admin", AccessTokenCipher = cipher.Encrypt("old"), RefreshTokenCipher = cipher.Encrypt("r1"), AccessExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
        await db.SaveChangesAsync();
        var handler = new TokenHandler();
        var oauth = new OAuthService(db, new HttpClient(handler), qboOptions, cipher);
        Assert.Equal("a2", await oauth.GetAccessTokenAsync("realm", CancellationToken.None));
        Assert.Equal("a2", await oauth.GetAccessTokenAsync("realm", CancellationToken.None));
        Assert.Equal(1, handler.Calls);
    }

    private sealed class TokenHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"a2\",\"refresh_token\":\"r2\",\"expires_in\":3600}", Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task OAuthCallbackRejectsRemovedInitiatorBeforeTokenExchange()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var org = new Organization { Name = "Test", TrialStartedAt = DateTimeOffset.UtcNow,
            TrialEndsAt = DateTimeOffset.UtcNow.AddDays(30) };
        db.Organizations.Add(org);
        db.OrganizationSubscriptions.Add(new OrganizationSubscription { OrganizationId = org.Id, PlanKey = "trial",
            StartedAt = DateTimeOffset.UtcNow.AddDays(-1), EndsAt = DateTimeOffset.UtcNow.AddDays(29) });
        db.OAuthStates.Add(new OAuthState { State = "removed-user", OrganizationId = org.Id,
            OperatorId = org.Id.ToString(), InitiatedByUserId = Guid.NewGuid(), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) });
        await db.SaveChangesAsync();
        var qboOptions = new QboOptions { ClientId = "id", ClientSecret = "secret", RedirectUri = "http://localhost/callback",
            TokenEncryptionKey = Convert.ToBase64String(new byte[32]) };
        var handler = new TokenHandler();
        var oauth = new OAuthService(db, new HttpClient(handler), qboOptions, new TokenCipher(qboOptions));
        await Assert.ThrowsAsync<InvalidOperationException>(() => oauth.CompleteAsync("removed-user", "code", "realm", CancellationToken.None));
        Assert.Equal(0, handler.Calls);
        Assert.False(await db.RealmConnections.AnyAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OAuthCallbackRejectsUnavailableRealmBeforeTokenExchange(bool atLimit)
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var owner = new AppUser { UserName = "owner@example.test", Email = "owner@example.test" };
        var org = new Organization { Name = "New owner", TrialStartedAt = DateTimeOffset.UtcNow,
            TrialEndsAt = DateTimeOffset.UtcNow.AddDays(30) };
        var previousOrg = new Organization { Name = "Previous owner", TrialStartedAt = DateTimeOffset.UtcNow,
            TrialEndsAt = DateTimeOffset.UtcNow.AddDays(30) };
        db.Users.Add(owner);
        db.Organizations.AddRange(org, previousOrg);
        db.OrganizationSubscriptions.Add(new OrganizationSubscription { OrganizationId = org.Id, PlanKey = "trial",
            StartedAt = DateTimeOffset.UtcNow.AddDays(-1), EndsAt = DateTimeOffset.UtcNow.AddDays(29) });
        db.Memberships.Add(new Membership { OrganizationId = org.Id, UserId = owner.Id, Role = "Owner" });
        db.RealmConnections.Add(atLimit
            ? new RealmConnection { RealmId = "already-connected", OrganizationId = org.Id, OperatorId = org.Id.ToString() }
            : new RealmConnection { RealmId = "realm", OrganizationId = previousOrg.Id, OperatorId = previousOrg.Id.ToString(), IsConnected = false });
        db.OAuthStates.Add(new OAuthState { State = "other-org", OrganizationId = org.Id,
            OperatorId = org.Id.ToString(), InitiatedByUserId = owner.Id, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) });
        await db.SaveChangesAsync();
        var qboOptions = new QboOptions { ClientId = "id", ClientSecret = "secret", RedirectUri = "http://localhost/callback",
            TokenEncryptionKey = Convert.ToBase64String(new byte[32]) };
        var handler = new TokenHandler();
        var oauth = new OAuthService(db, new HttpClient(handler), qboOptions, new TokenCipher(qboOptions));
        if (atLimit)
        {
            var error = await Assert.ThrowsAsync<SubscriptionException>(() =>
                oauth.CompleteAsync("other-org", "code", "realm", CancellationToken.None));
            Assert.Equal("company_limit_reached", error.Code);
        }
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => oauth.CompleteAsync("other-org", "code", "realm", CancellationToken.None));
        Assert.Equal(0, handler.Calls);
        Assert.True(await db.OAuthStates.AnyAsync(x => x.State == "other-org"));
        if (atLimit)
        {
            await db.RealmConnections.Where(x => x.RealmId == "already-connected").ExecuteDeleteAsync();
            db.OAuthStates.Add(new OAuthState { State = "competing", OrganizationId = org.Id,
                OperatorId = org.Id.ToString(), InitiatedByUserId = owner.Id, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5) });
            await db.SaveChangesAsync();
            await using var otherDb = new ImportDbContext(options);
            using var http = new HttpClient(handler);
            var other = new OAuthService(otherDb, http, qboOptions, new TokenCipher(qboOptions));
            async Task<bool> TryConnectAsync(OAuthService gateway, string state, string realm)
            {
                try
                {
                    await gateway.CompleteAsync(state, "code", realm, CancellationToken.None);
                    return true;
                }
                catch (SubscriptionException ex) when (ex.Code == "company_limit_reached") { return false; }
            }
            var results = await Task.WhenAll(TryConnectAsync(oauth, "other-org", "first"),
                TryConnectAsync(other, "competing", "second"));
            Assert.Single(results, connected => connected);
            Assert.Equal(2, handler.Calls); // One token exchange and one company verification.
            var winner = await db.RealmConnections.SingleAsync(x => x.OrganizationId == org.Id && x.IsConnected);
            var reconnect = await oauth.BeginAsync(org.Id.ToString(), owner.Id, CancellationToken.None);
            var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(reconnect.Query)["state"].ToString();
            await oauth.CompleteAsync(state, "reconnect-code", winner.RealmId, CancellationToken.None);
            Assert.Equal(4, handler.Calls);
            Assert.Equal(1, await db.RealmConnections.CountAsync(x => x.OrganizationId == org.Id && x.IsConnected));
        }
    }

    [Fact]
    public async Task ExpiredWorkingAttemptRequiresReviewWithoutAnotherCreate()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var prepared = new PreparedInvoice("A", "1", new DateOnly(2026,12,1), Region.US, [new PreparedLine("2", "", 1, 10, 10, "", 2)], [2], []);
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", Status = "Queued", PayloadJson = JsonSerializer.Serialize(new[] { prepared }) };
        db.ImportJobs.Add(job);
        db.InvoiceAttempts.Add(new InvoiceAttempt { JobId = job.Id, RealmId = "realm", RefNumber = "A", State = "Working", ClaimedAt = DateTimeOffset.UtcNow.AddMinutes(-10) });
        await db.SaveChangesAsync();
        var qbo = new LostResponseQbo();
        await new ImportWorkflow(new EfImportStore(db), qbo).RunOneAsync(CancellationToken.None);
        Assert.Equal("NeedsReview", (await db.InvoiceAttempts.AsNoTracking().SingleAsync()).State);
        Assert.Equal(0, qbo.Creates);
    }

    [Fact]
    public async Task LateWorkerCannotCompleteAReclaimedAttempt()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var prepared = new PreparedInvoice("A", "1", new DateOnly(2026, 12, 1), Region.US,
            [new PreparedLine("2", "", 1, 10, 10, "", 2)], [2], []);
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", Status = "Queued", PayloadJson = JsonSerializer.Serialize(new[] { prepared }) };
        db.RealmConnections.Add(new RealmConnection { RealmId = "realm", OperatorId = "admin" });
        db.ImportJobs.Add(job);
        db.InvoiceAttempts.Add(new InvoiceAttempt { JobId = job.Id, RealmId = "realm", RefNumber = "A", State = "Pending" });
        await db.SaveChangesAsync();
        var store = new EfImportStore(db);
        var oldClaim = await store.ClaimNextAsync(CancellationToken.None);
        Assert.NotNull(oldClaim);
        await db.InvoiceAttempts.Where(x => x.Id == oldClaim!.AttemptId)
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.ClaimedAt, DateTimeOffset.UtcNow.AddMinutes(-10)));
        Assert.True(await store.ReconcileExpiredWorkingAsync(CancellationToken.None));
        Assert.True(await store.TryRetryAsync("admin", "realm", job.Id, oldClaim.AttemptId, CancellationToken.None));
        var newClaim = await store.ClaimNextAsync(CancellationToken.None);
        Assert.NotNull(newClaim);
        await store.CompleteAttemptAsync(oldClaim, "Succeeded", "old", null, null, CancellationToken.None);
        var current = await db.InvoiceAttempts.AsNoTracking().SingleAsync();
        Assert.Equal("Working", current.State);
        Assert.Null(current.QboId);
    }

    [Fact]
    public async Task FailedJobFinalizationRollsBackAttemptOutcome()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var prepared = new PreparedInvoice("A", "1", new DateOnly(2026, 12, 1), Region.US,
            [new PreparedLine("2", "", 1, 10, 10, "", 2)], [2], []);
        var job = new ImportJob { RealmId = "realm", OperatorId = "admin", Status = "Queued", PayloadJson = JsonSerializer.Serialize(new[] { prepared }) };
        db.RealmConnections.Add(new RealmConnection { RealmId = "realm", OperatorId = "admin" });
        db.ImportJobs.Add(job);
        db.InvoiceAttempts.Add(new InvoiceAttempt { JobId = job.Id, RealmId = "realm", RefNumber = "A", State = "Pending" });
        await db.SaveChangesAsync();
        var store = new EfImportStore(db);
        var claim = await store.ClaimNextAsync(CancellationToken.None);
        Assert.NotNull(claim);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION reject_job_completion() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF NEW."Status" = 'Completed' THEN RAISE EXCEPTION 'blocked for test'; END IF;
              RETURN NEW;
            END $$;
            CREATE TRIGGER reject_job_completion BEFORE UPDATE ON "ImportJobs"
            FOR EACH ROW EXECUTE FUNCTION reject_job_completion();
            """);
        await Assert.ThrowsAnyAsync<Exception>(() => store.CompleteAttemptAsync(claim!, "Succeeded", "qbo-1", null, null, CancellationToken.None));
        var attempt = await db.InvoiceAttempts.AsNoTracking().SingleAsync();
        Assert.Equal("Working", attempt.State);
        Assert.Equal("Queued", (await db.ImportJobs.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task ReadFailureDoesNotReserveDocumentNumberForFutureCorrection()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        var options = new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(postgres.GetConnectionString()).Options;
        await using var db = new ImportDbContext(options);
        await db.Database.MigrateAsync();
        var prepared = new PreparedInvoice("A", "1", new DateOnly(2026,12,1), Region.US, [new PreparedLine("2", "", 1, 10, 10, "", 2)], [2], []);
        var a = new ImportJob { RealmId = "realm", OperatorId = "admin", PayloadJson = JsonSerializer.Serialize(new[] { prepared }) };
        var b = new ImportJob { RealmId = "realm", OperatorId = "admin", PayloadJson = a.PayloadJson };
        db.RealmConnections.Add(new RealmConnection { RealmId = "realm", OperatorId = "admin" });
        db.ImportJobs.AddRange(a,b);
        await db.SaveChangesAsync();
        var failing = new ImportWorkflow(new EfImportStore(db), new ReadFailureQbo());
        await failing.SubmitAsync("admin", "realm", a.Id, 1, ["A"], CancellationToken.None);
        await failing.RunOneAsync(CancellationToken.None);
        Assert.Equal("Failed", (await db.InvoiceAttempts.AsNoTracking().SingleAsync()).State);
        await new ImportWorkflow(new EfImportStore(db), new NoopQbo()).SubmitAsync("admin", "realm", b.Id, 1, ["A"], CancellationToken.None);
        Assert.Equal(2, await db.InvoiceAttempts.CountAsync());
    }

    private sealed class ReadFailureQbo : IQboGateway
    {
        public Task<string> GetCountryAsync(string realmId, CancellationToken ct = default) => Task.FromResult("US");
        public Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("1");
        public Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("2");
        public Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>("3");
        public Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct = default) => throw new HttpRequestException("QBO read failed");
        public Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct = default) => throw new InvalidOperationException("Create must not be called");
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




