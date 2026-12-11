using System.Text.Json;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public sealed class ImportWorkflow(IImportStore store, IQboGateway qbo, IBillGateway? bills = null, IContactGateway? contacts = null)
{
    public async Task<ImportJobSnapshot> SubmitAsync(string operatorId, string realmId, Guid jobId,
        int expectedVersion, string[] selectedRefs, CancellationToken ct, string entity = "Invoice")
    {
        var job = await store.GetJobAsync(operatorId, realmId, jobId, ct)
            ?? throw new KeyNotFoundException("Import job not found");
        if (job.Entity != entity) throw new KeyNotFoundException("Import job not found");
        if (job.PreviewVersion != expectedVersion) throw new InvalidOperationException("Preview version changed");
        if (job.Status != "Preview") return job;
        var candidates = entity switch
        {
            "Bill" => (JsonSerializer.Deserialize<PreparedBill[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.Issues)),
            "Customer" or "Vendor" => (JsonSerializer.Deserialize<PreparedContact[]>(job.PayloadJson) ?? []).Select(x => (RefNumber: x.DisplayName, x.Issues)),
            _ => (JsonSerializer.Deserialize<PreparedInvoice[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.Issues))
        };
        var byReference = candidates.ToDictionary(x => x.RefNumber, StringComparer.OrdinalIgnoreCase);
        var selected = (selectedRefs ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (selected.Length == 0) throw new InvalidOperationException($"Select at least one {entity}");
        var refs = new List<string>();
        foreach (var reference in selected)
        {
            if (reference is null || !byReference.TryGetValue(reference, out var candidate) ||
                candidate.Issues.Any(i => i.Severity == IssueSeverity.Error))
                throw new InvalidOperationException($"{entity} {reference} is missing or has preview errors");
            refs.Add(candidate.RefNumber);
        }
        return await store.TrySubmitAsync(operatorId, realmId, jobId, expectedVersion, refs, ct);
    }

    public async Task RetryAsync(string operatorId, string realmId, Guid jobId, string refNumber, CancellationToken ct)
    {
        var job = await store.GetJobAsync(operatorId, realmId, jobId, ct);
        if (job?.Entity != "Invoice") throw new KeyNotFoundException("Invoice job not found");
        var attempt = await store.GetAttemptAsync(operatorId, realmId, jobId, refNumber, ct)
            ?? throw new KeyNotFoundException("Invoice attempt not found");
        if (attempt.State != "NeedsReview") throw new InvalidOperationException("Only invoices needing review can be retried");
        if (await qbo.FindInvoiceIdAsync(realmId, refNumber, ct) is not null)
            throw new InvalidOperationException("Invoice exists in QBO; reconcile it manually before retry");
        if (!await store.TryRetryAsync(operatorId, realmId, jobId, attempt.Id, ct))
            throw new InvalidOperationException("Invoice retry was already claimed");
    }

    public async Task RetryBillAsync(string operatorId, string realmId, Guid jobId, string refNumber, CancellationToken ct)
    {
        var job = await store.GetJobAsync(operatorId, realmId, jobId, ct);
        if (job?.Entity != "Bill") throw new KeyNotFoundException("Bill job not found");
        var bill = (JsonSerializer.Deserialize<PreparedBill[]>(job.PayloadJson) ?? [])
            .SingleOrDefault(x => x.RefNumber.Equals(refNumber, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException("Bill not found");
        var attempt = await store.GetAttemptAsync(operatorId, realmId, jobId, bill.RefNumber, ct)
            ?? throw new KeyNotFoundException("Bill attempt not found");
        if (attempt.State != "NeedsReview") throw new InvalidOperationException("Only bills needing review can be retried");
        var gateway = bills ?? throw new InvalidOperationException("Bill gateway is unavailable");
        if (await gateway.FindBillIdAsync(realmId, bill.VendorId, bill.RefNumber, ct) is not null)
            throw new InvalidOperationException("This bill exists in QBO. Reconcile it manually before retrying.");
        if (!await store.TryRetryAsync(operatorId, realmId, jobId, attempt.Id, ct))
            throw new InvalidOperationException("Bill retry was already claimed");
    }

    public async Task<bool> RunOneAsync(CancellationToken ct)
    {
        if (await store.ReconcileExpiredWorkingAsync(ct)) return true;
        var claim = await store.ClaimNextAsync(ct);
        if (claim is null) return false;
        if (claim.Contact is not null)
        {
            await RunContactAsync(claim, claim.Contact, ct);
            return true;
        }
        var bill = claim.Bill;
        var invoice = claim.Invoice;
        var billGateway = bill is null ? null : bills ?? throw new InvalidOperationException("Bill gateway is unavailable");
        string state;
        string? qboId = null, errorCode = null, errorMessage = null;
        try
        {
            qboId = bill is null ? await qbo.FindInvoiceIdAsync(claim.RealmId, invoice!.RefNumber, ct)
                : await billGateway!.FindBillIdAsync(claim.RealmId, bill.VendorId, bill.RefNumber, ct);
            if (qboId is not null)
            { state = "NeedsReview"; errorCode = "DUPLICATE_DOC_NUMBER"; errorMessage = "Document exists in QBO; review before retry"; }
            else
            {
                try
                {
                    qboId = bill is null ? await qbo.CreateInvoiceAsync(claim.RealmId, invoice!, ct)
                        : await billGateway!.CreateBillAsync(claim.RealmId, bill, ct);
                    state = "Succeeded";
                }
                catch (QboRejectedException ex) { state = "Failed"; errorCode = "QBO_REJECTED"; errorMessage = ex.Message; }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { state = "NeedsReview"; errorCode = "QBO_WRITE_UNCERTAIN"; errorMessage = "QBO write failed or its outcome is uncertain; reconcile before retry"; }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            state = "Failed";
            errorCode = "QBO_READ_FAILED";
            errorMessage = "Could not check QBO for an existing document; no create was attempted";
        }
        await store.CompleteAttemptAsync(claim, state, qboId, errorCode, errorMessage, ct);
        return true;
    }

    private async Task RunContactAsync(ClaimedInvoice claim, PreparedContact contact, CancellationToken ct)
    {
        var gateway = contacts ?? throw new InvalidOperationException("Contact gateway is unavailable");
        var entity = claim.ContactType ?? throw new InvalidOperationException("Contact type is missing");
        IReadOnlyList<ContactConflict> conflicts;
        try { conflicts = await gateway.FindConflictsAsync(claim.RealmId, [contact.DisplayName], ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_READ_FAILED",
                "Could not check the display name in QBO. No create was attempted.", ct);
            return;
        }
        if (conflicts.Count > 0)
        {
            await store.CompleteAttemptAsync(claim, "NeedsReview", null, "DUPLICATE_NAME_IN_QBO",
                "This display name is already used in QBO. No create was attempted.", ct);
            return;
        }

        string id;
        try { id = await gateway.CreateContactAsync(claim.RealmId, entity, contact.Details, ct); }
        catch (QboRejectedException ex)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_REJECTED", ex.Message, ct);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "NeedsReview", null, "QBO_WRITE_UNCERTAIN",
                "The create outcome is uncertain. Check the display name in QBO before retrying.", ct);
            return;
        }
        await store.CompleteAttemptAsync(claim, "Succeeded", id, null, null, ct);
    }

    public async Task RetryContactAsync(string operatorId, string realmId, Guid jobId, string displayName,
        ContactEntity entity, CancellationToken ct)
    {
        var job = await store.GetJobAsync(operatorId, realmId, jobId, ct);
        if (job?.Entity != entity.ToString()) throw new KeyNotFoundException("Contact job not found");
        var attempt = await store.GetAttemptAsync(operatorId, realmId, jobId, displayName, ct)
            ?? throw new KeyNotFoundException("Contact attempt not found");
        if (attempt.State != "NeedsReview") throw new InvalidOperationException("Only contacts needing review can be retried");
        var gateway = contacts ?? throw new InvalidOperationException("Contact gateway is unavailable");
        if ((await gateway.FindConflictsAsync(realmId, [displayName], ct)).Count > 0)
            throw new InvalidOperationException("This display name is already used in QBO");
        if (!await store.TryRetryAsync(operatorId, realmId, jobId, attempt.Id, ct))
            throw new InvalidOperationException("Contact retry was already claimed");
    }
}

public sealed class QboRejectedException(string message, Exception inner) : Exception(message, inner);
