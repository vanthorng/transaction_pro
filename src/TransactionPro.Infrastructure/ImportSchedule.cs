using Microsoft.EntityFrameworkCore;

namespace TransactionPro.Infrastructure;

public sealed class ImportSchedule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OrganizationId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public string Name { get; set; } = "";
    public string RealmId { get; set; } = "";
    public string Entity { get; set; } = "";
    public string Region { get; set; } = "";
    public Guid PresetId { get; set; }
    public string MappingJson { get; set; } = "{}";
    public string Frequency { get; set; } = "";
    public string TimeZoneId { get; set; } = "";
    public int DayOfMonth { get; set; }
    public DateTimeOffset NextRunAt { get; set; }
    public bool Active { get; set; } = true;
    public string? SourceName { get; set; }
    public string? SourceSheet { get; set; }
    public byte[]? SourceBytes { get; set; }
    public DateTimeOffset? SourceUploadedAt { get; set; }
}

public sealed class ImportScheduleRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ScheduleId { get; set; }
    public ImportSchedule Schedule { get; set; } = null!;
    public DateTimeOffset ScheduledAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string Status { get; set; } = "Queued";
    public string? Error { get; set; }
    public string? SourceName { get; set; }
    public string? SourceSheet { get; set; }
    public byte[]? SourceBytes { get; set; }
    public string? ValidationJson { get; set; }
    public Guid? ImportJobId { get; set; }
    public ImportJob? ImportJob { get; set; }
}

public static class ImportScheduleAccess
{
    public static async Task<string?> BlockReasonAsync(ImportDbContext db, ImportSchedule schedule, CancellationToken ct)
    {
        if (!await SubscriptionStore.ActiveTrials(db, DateTimeOffset.UtcNow).AnyAsync(x => x.OrganizationId == schedule.OrganizationId, ct))
            return "trial_expired";
        if (!await db.RealmConnections.AnyAsync(x => x.RealmId == schedule.RealmId && x.OrganizationId == schedule.OrganizationId && x.IsConnected, ct))
            return "company_disconnected";
        if (!await db.Memberships.AnyAsync(x => x.OrganizationId == schedule.OrganizationId && x.UserId == schedule.CreatedByUserId &&
            (x.Role == "Owner" || x.Role == "Admin"), ct)) return "schedule_owner_access_removed";
        return null;
    }
}
