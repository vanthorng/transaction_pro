using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace TransactionPro.Infrastructure;

public static class TenantIds
{
    public static readonly Guid Legacy = Guid.Parse("00000000-0000-0000-0000-000000000001");
}

public sealed class AppUser : IdentityUser<Guid> { }

public sealed class Organization
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public DateTimeOffset TrialStartedAt { get; set; }
    public DateTimeOffset TrialEndsAt { get; set; }
    public bool IsClaimed { get; set; } = true;
}

public sealed class OrganizationSubscription
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public string PlanKey { get; set; } = "";
    public string Interval { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class TrialClaim
{
    public string ProviderSubject { get; set; } = "";
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
}

public sealed class IntuitSignInState
{
    public string StateHash { get; set; } = "";
    public string NonceHash { get; set; } = "";
    public Guid? LinkingUserId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class IntuitHandoff
{
    public string CodeHash { get; set; } = "";
    public Guid UserId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ConsumedAt { get; set; }
}

public sealed class Membership
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public string Role { get; set; } = "Member";
}

public sealed class CompanyGrant
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public Guid UserId { get; set; }
    public string RealmId { get; set; } = "";
}

public sealed class Invitation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public string NormalizedEmail { get; set; } = "";
    public string Role { get; set; } = "Member";
    public string CodeHash { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public Guid CreatedByUserId { get; set; }
}

public sealed class RealmConnection
{
    public string RealmId { get; set; } = "";
    public Guid OrganizationId { get; set; } = TenantIds.Legacy;
    public string OperatorId { get; set; } = "";
    public string AccessTokenCipher { get; set; } = "";
    public string RefreshTokenCipher { get; set; } = "";
    public DateTimeOffset AccessExpiresAt { get; set; }
    public bool IsSandbox { get; set; }
    public bool IsConnected { get; set; } = true;
}

public sealed class OAuthState
{
    public string State { get; set; } = "";
    public Guid OrganizationId { get; set; } = TenantIds.Legacy;
    public Guid? InitiatedByUserId { get; set; }
    public string OperatorId { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class MappingPreset
{
    public string Entity { get; set; } = "Invoice";
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; } = TenantIds.Legacy;
    public string RealmId { get; set; } = "";
    public string Region { get; set; } = "US";
    public string Name { get; set; } = "";
    public string FieldsJson { get; set; } = "{}";
}

public sealed class ImportJob
{
    public string Entity { get; set; } = "Invoice";
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; } = TenantIds.Legacy;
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
    public string ReferenceScope { get; set; } = "";
    public string? SecondaryKey { get; set; }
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

public sealed class BillPaymentBillReservation
{
    public string RealmId { get; set; } = "";
    public string BillId { get; set; } = "";
    public Guid AttemptId { get; set; }
}

public sealed class BillPaymentCreditReservation
{
    public string RealmId { get; set; } = "";
    public string VendorCreditId { get; set; } = "";
    public Guid AttemptId { get; set; }
}

public sealed class PaymentCreditMemoReservation
{
    public string RealmId { get; set; } = "";
    public string CreditMemoId { get; set; } = "";
    public Guid AttemptId { get; set; }
}

public sealed class PaymentInvoiceReservation
{
    public string RealmId { get; set; } = "";
    public string InvoiceId { get; set; } = "";
    public Guid AttemptId { get; set; }
}

public sealed class DepositSourceReservation
{
    public string RealmId { get; set; } = "";
    public string SourceType { get; set; } = "";
    public string SourceId { get; set; } = "";
    public Guid AttemptId { get; set; }
}

public sealed class AuditEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; } = TenantIds.Legacy;
    public string RealmId { get; set; } = "";
    public string OperatorId { get; set; } = "";
    public string Action { get; set; } = "";
    public Guid? JobId { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ExportJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public string RealmId { get; set; } = "";
    public string Entity { get; set; } = "";
    public string FieldsJson { get; set; } = "[]";
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public string Status { get; set; } = "Running";
    public DateTimeOffset? ClaimedAt { get; set; }
    public string? CsvData { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public Guid? ScheduleId { get; set; }
    public DateTimeOffset? ScheduledAt { get; set; }
}

public sealed class ExportSchedule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public Guid? CreatedByUserId { get; set; }
    public string RealmId { get; set; } = "";
    public string Entity { get; set; } = "";
    public string FieldsJson { get; set; } = "[]";
    public string Frequency { get; set; } = "OneTime";
    public string TimeZoneId { get; set; } = "UTC";
    public int DayOfMonth { get; set; }
    public int? LookbackDays { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public DateTimeOffset NextRunAt { get; set; }
    public bool Active { get; set; } = true;
    public string? LastError { get; set; }
}

public sealed class ImportDbContext(DbContextOptions<ImportDbContext> options) : IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<OrganizationSubscription> OrganizationSubscriptions => Set<OrganizationSubscription>();
    public DbSet<TrialClaim> TrialClaims => Set<TrialClaim>();
    public DbSet<IntuitSignInState> IntuitSignInStates => Set<IntuitSignInState>();
    public DbSet<IntuitHandoff> IntuitHandoffs => Set<IntuitHandoff>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<CompanyGrant> CompanyGrants => Set<CompanyGrant>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<RealmConnection> RealmConnections => Set<RealmConnection>();
    public DbSet<OAuthState> OAuthStates => Set<OAuthState>();
    public DbSet<MappingPreset> MappingPresets => Set<MappingPreset>();
    public DbSet<ImportJob> ImportJobs => Set<ImportJob>();
    public DbSet<InvoiceAttempt> InvoiceAttempts => Set<InvoiceAttempt>();
    public DbSet<BillPaymentBillReservation> BillPaymentBillReservations => Set<BillPaymentBillReservation>();
    public DbSet<BillPaymentCreditReservation> BillPaymentCreditReservations => Set<BillPaymentCreditReservation>();
    public DbSet<PaymentCreditMemoReservation> PaymentCreditMemoReservations => Set<PaymentCreditMemoReservation>();
    public DbSet<PaymentInvoiceReservation> PaymentInvoiceReservations => Set<PaymentInvoiceReservation>();
    public DbSet<DepositSourceReservation> DepositSourceReservations => Set<DepositSourceReservation>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<ExportJob> ExportJobs => Set<ExportJob>();
    public DbSet<BulkActionJob> BulkActionJobs => Set<BulkActionJob>();
    public DbSet<ExportSchedule> ExportSchedules => Set<ExportSchedule>();
    public DbSet<ImportSchedule> ImportSchedules => Set<ImportSchedule>();
    public DbSet<ImportScheduleRun> ImportScheduleRuns => Set<ImportScheduleRun>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Entity<BulkActionJob>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<BulkActionJob>().HasIndex(x => new { x.Status, x.ExpiresAt });
        modelBuilder.Entity<BulkActionJob>().HasIndex(x => x.OrganizationId);
        modelBuilder.Entity<BulkActionJob>().HasIndex(x => new { x.OrganizationId, x.RealmId, x.ConfirmedAt }, "IX_BulkActionJobs_ReactivationHistory")
            .HasFilter("\"IsReactivation\" AND \"ConfirmedAt\" IS NOT NULL");
        modelBuilder.Entity<BulkActionJob>().HasIndex(x => new { x.OrganizationId, x.RealmId, x.ConfirmedAt }, "IX_BulkActionJobs_UpdateHistory")
            .HasFilter("\"IsUpdate\" AND \"ConfirmedAt\" IS NOT NULL");
        modelBuilder.Entity<BulkActionJob>().HasIndex(x => new { x.OrganizationId, x.RealmId, x.ConfirmedAt })
            .HasFilter("\"ScheduledAt\" IS NOT NULL AND \"ConfirmedAt\" IS NOT NULL");
        modelBuilder.Entity<Organization>().HasKey(x => x.Id);
        modelBuilder.Entity<Organization>().HasData(new Organization
        {
            Id = TenantIds.Legacy, Name = "Legacy imports", IsClaimed = false,
            TrialStartedAt = new DateTimeOffset(2026, 12, 9, 0, 0, 0, TimeSpan.Zero),
            TrialEndsAt = new DateTimeOffset(2027, 1, 8, 0, 0, 0, TimeSpan.Zero)
        });
        modelBuilder.Entity<OrganizationSubscription>().HasKey(x => x.Id);
        modelBuilder.Entity<OrganizationSubscription>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<OrganizationSubscription>().HasIndex(x => new { x.OrganizationId, x.PlanKey }).IsUnique().HasFilter("\"PlanKey\" = 'trial'");
        modelBuilder.Entity<OrganizationSubscription>().HasIndex(x => new { x.OrganizationId, x.Status }).IsUnique().HasFilter("\"Status\" = 'PendingBilling'");
        modelBuilder.Entity<TrialClaim>().HasKey(x => x.ProviderSubject);
        modelBuilder.Entity<TrialClaim>().HasIndex(x => x.OrganizationId);
        modelBuilder.Entity<TrialClaim>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<TrialClaim>().HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId);
        modelBuilder.Entity<IntuitSignInState>().HasKey(x => x.StateHash);
        modelBuilder.Entity<IntuitSignInState>().HasIndex(x => x.ExpiresAt);
        modelBuilder.Entity<IntuitSignInState>().HasOne<AppUser>().WithMany().HasForeignKey(x => x.LinkingUserId);
        modelBuilder.Entity<IntuitHandoff>().HasKey(x => x.CodeHash);
        modelBuilder.Entity<IntuitHandoff>().HasIndex(x => x.ExpiresAt);
        modelBuilder.Entity<IntuitHandoff>().HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId);
        modelBuilder.Entity<Membership>().HasKey(x => x.Id);
        modelBuilder.Entity<Membership>().HasIndex(x => new { x.OrganizationId, x.UserId }).IsUnique();
        modelBuilder.Entity<Membership>().HasIndex(x => x.OrganizationId).IsUnique().HasFilter("\"Role\" = 'Owner'");
        modelBuilder.Entity<Membership>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<Membership>().HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId);
        modelBuilder.Entity<CompanyGrant>().HasKey(x => x.Id);
        modelBuilder.Entity<CompanyGrant>().HasIndex(x => new { x.OrganizationId, x.UserId, x.RealmId }).IsUnique();
        modelBuilder.Entity<CompanyGrant>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<CompanyGrant>().HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId);
        modelBuilder.Entity<CompanyGrant>().HasOne<RealmConnection>().WithMany().HasForeignKey(x => x.RealmId);
        modelBuilder.Entity<Invitation>().HasKey(x => x.Id);
        modelBuilder.Entity<Invitation>().HasIndex(x => x.CodeHash).IsUnique();
        modelBuilder.Entity<Invitation>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<RealmConnection>().HasKey(x => x.RealmId);
        modelBuilder.Entity<RealmConnection>().Property(x => x.OrganizationId).HasDefaultValue(TenantIds.Legacy);
        modelBuilder.Entity<RealmConnection>().Property(x => x.IsConnected).HasDefaultValue(true);
        modelBuilder.Entity<RealmConnection>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<OAuthState>().HasKey(x => x.State);
        modelBuilder.Entity<OAuthState>().Property(x => x.OrganizationId).HasDefaultValue(TenantIds.Legacy);
        modelBuilder.Entity<OAuthState>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<MappingPreset>().HasKey(x => x.Id);
        modelBuilder.Entity<MappingPreset>().Property(x => x.OrganizationId).HasDefaultValue(TenantIds.Legacy);
        modelBuilder.Entity<MappingPreset>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<MappingPreset>().Property(x => x.Entity).HasDefaultValue("Invoice");
        modelBuilder.Entity<MappingPreset>().HasIndex(x => new { x.OrganizationId, x.RealmId, x.Region, x.Name, x.Entity }).IsUnique();
        modelBuilder.Entity<ImportJob>().HasKey(x => x.Id);
        modelBuilder.Entity<ImportJob>().Property(x => x.OrganizationId).HasDefaultValue(TenantIds.Legacy);
        modelBuilder.Entity<ImportJob>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<ImportJob>().HasIndex(x => new { x.RealmId, x.OperatorId });
        modelBuilder.Entity<InvoiceAttempt>().HasKey(x => x.Id);
        modelBuilder.Entity<InvoiceAttempt>().HasIndex(x => new { x.JobId, x.RefNumber }).IsUnique();
        modelBuilder.Entity<InvoiceAttempt>().Property(x => x.RefNumberKey).HasComputedColumnSql("upper(\"RefNumber\")", stored: true);
        modelBuilder.Entity<ImportJob>().Property(x => x.Entity).HasDefaultValue("Invoice");
        modelBuilder.Entity<InvoiceAttempt>().Property(x => x.ReferenceScope).HasDefaultValue("");
        modelBuilder.Entity<InvoiceAttempt>().HasIndex(x => new { x.RealmId, x.ReferenceScope, x.RefNumberKey }).IsUnique().HasFilter("\"State\" <> 'Failed'");
        modelBuilder.Entity<InvoiceAttempt>().HasIndex(x => new { x.RealmId, x.ReferenceScope, x.SecondaryKey })
            .IsUnique().HasFilter("\"SecondaryKey\" IS NOT NULL AND \"State\" <> 'Failed'");
        modelBuilder.Entity<InvoiceAttempt>().HasOne(x => x.Job).WithMany(x => x.Attempts).HasForeignKey(x => x.JobId);
        modelBuilder.Entity<BillPaymentBillReservation>().HasKey(x => new { x.RealmId, x.BillId });
        modelBuilder.Entity<BillPaymentBillReservation>().HasOne<InvoiceAttempt>().WithMany().HasForeignKey(x => x.AttemptId);
        modelBuilder.Entity<BillPaymentCreditReservation>().HasKey(x => new { x.RealmId, x.VendorCreditId });
        modelBuilder.Entity<BillPaymentCreditReservation>().HasOne<InvoiceAttempt>().WithMany().HasForeignKey(x => x.AttemptId);
        modelBuilder.Entity<PaymentCreditMemoReservation>().HasKey(x => new { x.RealmId, x.CreditMemoId });
        modelBuilder.Entity<PaymentCreditMemoReservation>().HasOne<InvoiceAttempt>().WithMany().HasForeignKey(x => x.AttemptId);
        modelBuilder.Entity<PaymentInvoiceReservation>().HasKey(x => new { x.RealmId, x.InvoiceId });
        modelBuilder.Entity<PaymentInvoiceReservation>().HasOne<InvoiceAttempt>().WithMany().HasForeignKey(x => x.AttemptId);
        modelBuilder.Entity<DepositSourceReservation>().HasKey(x => new { x.RealmId, x.SourceType, x.SourceId });
        modelBuilder.Entity<DepositSourceReservation>().HasOne<InvoiceAttempt>().WithMany().HasForeignKey(x => x.AttemptId);
        modelBuilder.Entity<AuditEvent>().HasKey(x => x.Id);
        modelBuilder.Entity<AuditEvent>().Property(x => x.OrganizationId).HasDefaultValue(TenantIds.Legacy);
        modelBuilder.Entity<AuditEvent>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<ExportJob>().HasKey(x => x.Id);
        modelBuilder.Entity<ExportJob>().HasIndex(x => new { x.OrganizationId, x.CreatedAt });
        modelBuilder.Entity<ExportJob>().HasIndex(x => new { x.ScheduleId, x.ScheduledAt }).IsUnique();
        modelBuilder.Entity<ExportJob>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<ExportSchedule>().HasKey(x => x.Id);
        modelBuilder.Entity<ExportSchedule>().HasIndex(x => new { x.Active, x.NextRunAt });
        modelBuilder.Entity<ExportSchedule>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<ImportSchedule>().HasIndex(x => new { x.Active, x.NextRunAt });
        modelBuilder.Entity<ImportSchedule>().HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        modelBuilder.Entity<ImportScheduleRun>().HasIndex(x => new { x.ScheduleId, x.ScheduledAt }).IsUnique();
        modelBuilder.Entity<ImportScheduleRun>().HasIndex(x => x.ImportJobId).IsUnique();
        modelBuilder.Entity<ImportScheduleRun>().HasIndex(x => new { x.Status, x.ScheduledAt });
        modelBuilder.Entity<ImportScheduleRun>().HasOne(x => x.Schedule).WithMany().HasForeignKey(x => x.ScheduleId);
        modelBuilder.Entity<ImportScheduleRun>().HasOne(x => x.ImportJob).WithMany().HasForeignKey(x => x.ImportJobId);
    }
}
