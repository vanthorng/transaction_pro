using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.Infrastructure;

public sealed class ImportService(ImportDbContext db, IQboGateway qbo)
{
    public async Task RetryAsync(string operatorId, string realmId, Guid jobId, string refNumber, CancellationToken ct)
    {
        var attempt = await db.InvoiceAttempts.AsNoTracking().Include(x => x.Job)
            .SingleOrDefaultAsync(x => x.JobId == jobId && x.RefNumber == refNumber && x.Job!.RealmId == realmId && x.Job.OperatorId == operatorId, ct)
            ?? throw new KeyNotFoundException("Invoice attempt not found");
        if (attempt.State != "NeedsReview") throw new InvalidOperationException("Only invoices needing review can be retried");
        if (await qbo.FindInvoiceIdAsync(realmId, refNumber, ct) is not null)
            throw new InvalidOperationException("Invoice exists in QBO; reconcile it manually before retry");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.InvoiceAttempts.Where(x => x.Id == attempt.Id && x.State == "NeedsReview")
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.State, "Pending").SetProperty(a => a.ErrorCode, (string?)null)
                .SetProperty(a => a.ErrorMessage, (string?)null).SetProperty(a => a.ClaimedAt, (DateTimeOffset?)null), ct);
        if (changed != 1) throw new InvalidOperationException("Invoice retry was already claimed");
        await db.ImportJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Queued"), ct);
        db.AuditEvents.Add(new AuditEvent { RealmId = realmId, OperatorId = operatorId, JobId = jobId, Action = "InvoiceRetried" });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<ImportJob> SubmitAsync(string operatorId, string realmId, Guid jobId, int expectedVersion, string[] selectedRefs, CancellationToken ct)
    {
        var job = await db.ImportJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == jobId && x.RealmId == realmId && x.OperatorId == operatorId, ct)
            ?? throw new KeyNotFoundException("Import job not found");
        if (job.PreviewVersion != expectedVersion) throw new InvalidOperationException("Preview version changed");
        if (job.Status != "Preview") return job;
        var candidates = JsonSerializer.Deserialize<List<PreparedInvoice>>(job.PayloadJson) ?? [];
        var selected = (selectedRefs ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) throw new InvalidOperationException("Select at least one invoice");
        var refs = new List<string>();
        foreach (var reference in selected)
        {
            var candidate = candidates.SingleOrDefault(x => string.Equals(x.RefNumber, reference, StringComparison.OrdinalIgnoreCase));
            if (candidate is null || candidate.Issues.Any(i => i.Severity == IssueSeverity.Error))
                throw new InvalidOperationException($"Invoice {reference} is missing or has preview errors");
            refs.Add(candidate.RefNumber);
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var claimed = await db.ImportJobs.Where(x => x.Id == jobId && x.Status == "Preview" && x.PreviewVersion == expectedVersion)
            .ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Queued"), ct);
        if (claimed == 1)
        {
            db.InvoiceAttempts.AddRange(refs.Select(r => new InvoiceAttempt { JobId = jobId, RealmId = realmId, RefNumber = r }));
            db.AuditEvents.Add(new AuditEvent { RealmId = realmId, OperatorId = operatorId, JobId = jobId, Action = "ImportSubmitted" });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                await transaction.RollbackAsync(ct);
                throw new InvalidOperationException("Invoice document number is already queued in this QBO company", ex);
            }
        }
        await transaction.CommitAsync(ct);
        return (await db.ImportJobs.AsNoTracking().SingleAsync(x => x.Id == jobId, ct));
    }

    public async Task<bool> RunOneAsync(CancellationToken ct)
    {
        var expired = await db.InvoiceAttempts.AsNoTracking().Where(x => x.State == "Working" && x.ClaimedAt < DateTimeOffset.UtcNow.AddMinutes(-5)).FirstOrDefaultAsync(ct);
        if (expired is not null)
        {
            await db.InvoiceAttempts.Where(x => x.Id == expired.Id && x.State == "Working" && x.ClaimedAt < DateTimeOffset.UtcNow.AddMinutes(-5))
                .ExecuteUpdateAsync(x => x.SetProperty(a => a.State, "NeedsReview").SetProperty(a => a.ErrorCode, "WORKER_INTERRUPTED")
                    .SetProperty(a => a.ErrorMessage, "Previous write outcome is uncertain; reconcile before retry"), ct);
            var unfinishedAfterExpiry = await db.InvoiceAttempts.AnyAsync(x => x.JobId == expired.JobId && (x.State == "Pending" || x.State == "Working"), ct);
            if (!unfinishedAfterExpiry) await db.ImportJobs.Where(x => x.Id == expired.JobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Completed"), ct);
            return true;
        }
        var next = await db.InvoiceAttempts.AsNoTracking().Where(x => x.State == "Pending")
            .OrderBy(x => x.Job!.CreatedAt).FirstOrDefaultAsync(ct);
        if (next is null) return false;
        var claimed = await db.InvoiceAttempts.Where(x => x.Id == next.Id && x.State == "Pending")
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.State, "Working").SetProperty(a => a.ClaimedAt, DateTimeOffset.UtcNow), ct);
        if (claimed == 0) return true;
        var job = await db.ImportJobs.AsNoTracking().SingleAsync(x => x.Id == next.JobId, ct);
        var candidate = (JsonSerializer.Deserialize<List<PreparedInvoice>>(job.PayloadJson) ?? []).Single(x => x.RefNumber == next.RefNumber);
        string state;
        string? qboId = null, errorCode = null, errorMessage = null;
        try
        {
            qboId = await qbo.FindInvoiceIdAsync(job.RealmId, candidate.RefNumber, ct);
            if (qboId is not null) { state = "NeedsReview"; errorCode = "DUPLICATE_DOC_NUMBER"; errorMessage = "Document exists in QBO; review before retry"; }
            else
            {
                try { qboId = await qbo.CreateInvoiceAsync(job.RealmId, candidate, ct); state = "Succeeded"; }
                catch (QboRejectedException ex) { state = "Failed"; errorCode = "QBO_REJECTED"; errorMessage = ex.Message; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { state = "NeedsReview"; errorCode = "QBO_WRITE_UNCERTAIN"; errorMessage = "QBO write failed or its outcome is uncertain; reconcile before retry"; }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state = "Failed";
            errorCode = "QBO_READ_FAILED";
            errorMessage = "Could not check QBO for an existing invoice; no create was attempted";
        }
        var saved = await db.InvoiceAttempts.Where(x => x.Id == next.Id && x.State == "Working").ExecuteUpdateAsync(x => x
            .SetProperty(a => a.State, state).SetProperty(a => a.QboId, qboId)
            .SetProperty(a => a.ErrorCode, errorCode).SetProperty(a => a.ErrorMessage, errorMessage), ct);
        if (saved == 0) return true;
        var unfinished = await db.InvoiceAttempts.AnyAsync(x => x.JobId == job.Id && (x.State == "Pending" || x.State == "Working"), ct);
        if (!unfinished) await db.ImportJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Completed"), ct);
        return true;
    }
}


