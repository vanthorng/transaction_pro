using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.Infrastructure;

public sealed class EfImportStore(ImportDbContext db) : IImportStore
{
    public Task<bool> RealmAllowedAsync(string operatorId, string realmId, CancellationToken ct) =>
        db.RealmConnections.AnyAsync(x => x.RealmId == realmId && x.OperatorId == operatorId, ct);

    public Task<string?> GetPresetFieldsJsonAsync(Guid id, string realmId, Region region, CancellationToken ct) =>
        db.MappingPresets.Where(x => x.Id == id && x.RealmId == realmId && x.Region == region.ToString())
            .Select(x => x.FieldsJson).SingleOrDefaultAsync(ct);

    public async Task<(Guid JobId, int PreviewVersion)> SavePreviewAsync(string operatorId, string realmId, Region region,
        string fileName, string fileSha256, IReadOnlyList<PreparedInvoice> invoices, CancellationToken ct)
    {
        var job = new ImportJob { RealmId = realmId, OperatorId = operatorId, Region = region.ToString(),
            FileName = fileName, FileSha256 = fileSha256, PayloadJson = JsonSerializer.Serialize(invoices) };
        db.ImportJobs.Add(job);
        db.AuditEvents.Add(new AuditEvent { RealmId = realmId, OperatorId = operatorId, JobId = job.Id, Action = "PreviewCreated" });
        await db.SaveChangesAsync(ct);
        return (job.Id, job.PreviewVersion);
    }
}
