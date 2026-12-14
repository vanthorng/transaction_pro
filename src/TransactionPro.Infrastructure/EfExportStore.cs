using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using TransactionPro.Application;

namespace TransactionPro.Infrastructure;

public sealed class EfExportStore(ImportDbContext db) : IExportStore
{
    public async Task<Guid> StartAsync(ExportCommand command, CancellationToken ct)
    {
        var job = new ExportJob
        {
            OrganizationId = command.OrganizationId, RealmId = command.RealmId,
            Entity = command.Spec.Entity, FieldsJson = JsonSerializer.Serialize(command.Spec.Fields),
            From = command.From, To = command.To, ScheduleId = command.ScheduleId,
            ClaimedAt = DateTimeOffset.UtcNow
        };
        db.ExportJobs.Add(job);
        await db.SaveChangesAsync(ct);
        return job.Id;
    }

    public Task CompleteAsync(Guid id, string csv, CancellationToken ct) =>
        db.ExportJobs.Where(x => x.Id == id).ExecuteUpdateAsync(x => x
            .SetProperty(j => j.Status, "Completed")
            .SetProperty(j => j.CsvData, csv)
            .SetProperty(j => j.CompletedAt, DateTimeOffset.UtcNow)
            .SetProperty(j => j.ExpiresAt, DateTimeOffset.UtcNow.AddDays(7)), ct);

    public Task FailAsync(Guid id, string error, CancellationToken ct) =>
        db.ExportJobs.Where(x => x.Id == id).ExecuteUpdateAsync(x => x
            .SetProperty(j => j.Status, "Failed")
            .SetProperty(j => j.Error, error.Length > 300 ? error[..300] : error)
            .SetProperty(j => j.CompletedAt, DateTimeOffset.UtcNow), ct);
}
