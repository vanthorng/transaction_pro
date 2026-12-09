using Microsoft.EntityFrameworkCore;

namespace TransactionPro.Infrastructure;

public sealed class RealmConnection
{
    public string RealmId { get; set; } = "";
    public string OperatorId { get; set; } = "";
    public string AccessTokenCipher { get; set; } = "";
    public string RefreshTokenCipher { get; set; } = "";
    public DateTimeOffset AccessExpiresAt { get; set; }
    public bool IsSandbox { get; set; }
}

public sealed class OAuthState
{
    public string State { get; set; } = "";
    public string OperatorId { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class MappingPreset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RealmId { get; set; } = "";
    public string Region { get; set; } = "US";
    public string Name { get; set; } = "";
    public string FieldsJson { get; set; } = "{}";
}

public sealed class ImportJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RealmId { get; set; } = "";
    public string OperatorId { get; set; } = "";
    public string Region { get; set; } = "US";
    public string FileName { get; set; } = "";
    public string FileSha256 { get; set; } = "";
    public string PayloadJson { get; set; } = "[]";
    public string Status { get; set; } = "Preview";
    public int PreviewVersion { get; set; } = 1;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<InvoiceAttempt> Attempts { get; set; } = [];
}

public sealed class InvoiceAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JobId { get; set; }
    public string RealmId { get; set; } = "";
    public ImportJob? Job { get; set; }
    public string RefNumber { get; set; } = "";
    public string RefNumberKey { get; private set; } = "";
    public string State { get; set; } = "Pending";
    public string? QboId { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset? ClaimedAt { get; set; }
}

public sealed class AuditEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string RealmId { get; set; } = "";
    public string OperatorId { get; set; } = "";
    public string Action { get; set; } = "";
    public Guid? JobId { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ImportDbContext(DbContextOptions<ImportDbContext> options) : DbContext(options)
{
    public DbSet<RealmConnection> RealmConnections => Set<RealmConnection>();
    public DbSet<OAuthState> OAuthStates => Set<OAuthState>();
    public DbSet<MappingPreset> MappingPresets => Set<MappingPreset>();
    public DbSet<ImportJob> ImportJobs => Set<ImportJob>();
    public DbSet<InvoiceAttempt> InvoiceAttempts => Set<InvoiceAttempt>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RealmConnection>().HasKey(x => x.RealmId);
        modelBuilder.Entity<OAuthState>().HasKey(x => x.State);
        modelBuilder.Entity<MappingPreset>().HasKey(x => x.Id);
        modelBuilder.Entity<MappingPreset>().HasIndex(x => new { x.RealmId, x.Region, x.Name }).IsUnique();
        modelBuilder.Entity<ImportJob>().HasKey(x => x.Id);
        modelBuilder.Entity<ImportJob>().HasIndex(x => new { x.RealmId, x.OperatorId });
        modelBuilder.Entity<InvoiceAttempt>().HasKey(x => x.Id);
        modelBuilder.Entity<InvoiceAttempt>().HasIndex(x => new { x.JobId, x.RefNumber }).IsUnique();
        modelBuilder.Entity<InvoiceAttempt>().Property(x => x.RefNumberKey).HasComputedColumnSql("upper(\"RefNumber\")", stored: true);
        modelBuilder.Entity<InvoiceAttempt>().HasIndex(x => new { x.RealmId, x.RefNumberKey }).IsUnique().HasFilter("\"State\" <> 'Failed'");
        modelBuilder.Entity<InvoiceAttempt>().HasOne(x => x.Job).WithMany(x => x.Attempts).HasForeignKey(x => x.JobId);
        modelBuilder.Entity<AuditEvent>().HasKey(x => x.Id);
    }
}
