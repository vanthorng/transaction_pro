using System.Text.Json;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public sealed class ImportWorkflow(IImportStore store, IQboGateway qbo)
{
    public async Task<ImportJobSnapshot> SubmitAsync(string operatorId, string realmId, Guid jobId,
        int expectedVersion, string[] selectedRefs, CancellationToken ct)
    {
        var job = await store.GetJobAsync(operatorId, realmId, jobId, ct)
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
        return await store.TrySubmitAsync(operatorId, realmId, jobId, expectedVersion, refs, ct);
    }

    public async Task RetryAsync(string operatorId, string realmId, Guid jobId, string refNumber, CancellationToken ct)
    {
        var attempt = await store.GetAttemptAsync(operatorId, realmId, jobId, refNumber, ct)
            ?? throw new KeyNotFoundException("Invoice attempt not found");
        if (attempt.State != "NeedsReview") throw new InvalidOperationException("Only invoices needing review can be retried");
        if (await qbo.FindInvoiceIdAsync(realmId, refNumber, ct) is not null)
            throw new InvalidOperationException("Invoice exists in QBO; reconcile it manually before retry");
        if (!await store.TryRetryAsync(operatorId, realmId, jobId, attempt.Id, ct))
            throw new InvalidOperationException("Invoice retry was already claimed");
    }

    public async Task<bool> RunOneAsync(CancellationToken ct)
    {
        if (await store.ReconcileExpiredWorkingAsync(ct)) return true;
        var claim = await store.ClaimNextAsync(ct);
        if (claim is null) return false;
        string state;
        string? qboId = null, errorCode = null, errorMessage = null;
        try
        {
            qboId = await qbo.FindInvoiceIdAsync(claim.RealmId, claim.Invoice.RefNumber, ct);
            if (qboId is not null)
            { state = "NeedsReview"; errorCode = "DUPLICATE_DOC_NUMBER"; errorMessage = "Document exists in QBO; review before retry"; }
            else
            {
                try { qboId = await qbo.CreateInvoiceAsync(claim.RealmId, claim.Invoice, ct); state = "Succeeded"; }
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
        await store.CompleteAttemptAsync(claim, state, qboId, errorCode, errorMessage, ct);
        return true;
    }
}

public sealed class QboRejectedException(string message, Exception inner) : Exception(message, inner);
