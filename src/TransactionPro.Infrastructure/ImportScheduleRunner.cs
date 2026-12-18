using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.Infrastructure;

public sealed class ImportScheduleRunner(ImportDbContext db, PreviewInvoices invoices, PreviewBills bills,
    PreviewContacts contacts, PreviewCatalog catalog, PreviewSalesDocuments sales, PreviewPaymentImports payments,
    PreviewLedgerImports ledger, ImportWorkflow imports)
{
    public async Task<bool> TickAsync(CancellationToken ct)
    {
        await ReconcileAsync(ct);
        var scheduled = await QueueDueAsync(ct);
        return await ProcessQueuedAsync(ct) || scheduled;
    }

    private async Task<bool> QueueDueAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var candidateId = await db.ImportSchedules.Where(x => x.Active && x.NextRunAt <= now).OrderBy(x => x.NextRunAt)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        if (candidateId is not Guid id) return false;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var schedule = await db.ImportSchedules.FromSqlInterpolated($"SELECT * FROM \"ImportSchedules\" WHERE \"Id\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (schedule is null || !schedule.Active || schedule.NextRunAt > now) return false;
        var due = schedule.NextRunAt;
        var next = ExportScheduleTime.Next(due, schedule.Frequency, schedule.TimeZoneId, schedule.DayOfMonth);
        while (next <= now) next = ExportScheduleTime.Next(next.Value, schedule.Frequency, schedule.TimeZoneId, schedule.DayOfMonth);

        var blocked = await ImportScheduleAccess.BlockReasonAsync(db, schedule, ct);
        var previousRunActive = await db.ImportScheduleRuns.AnyAsync(x => x.ScheduleId == id &&
            (x.Status == "Queued" || x.Status == "Preparing" || x.Status == "Submitted"), ct);
        var status = blocked is not null ? "Blocked" : previousRunActive ? "Skipped" : schedule.SourceBytes is null ? "NoSource" : "Queued";
        var run = new ImportScheduleRun
        {
            ScheduleId = id, ScheduledAt = due, Status = status, Error = blocked ?? (previousRunActive ? "previous_run_in_progress" : null),
            CompletedAt = status == "Queued" ? null : now
        };
        if (status is "Queued" or "Blocked")
        {
            run.SourceName = schedule.SourceName;
            run.SourceSheet = schedule.SourceSheet;
            run.SourceBytes = status == "Queued" ? schedule.SourceBytes : null;
            schedule.SourceName = null;
            schedule.SourceSheet = null;
            schedule.SourceBytes = null;
            schedule.SourceUploadedAt = null;
        }
        schedule.Active = blocked is null && next is not null;
        schedule.NextRunAt = next ?? due;
        db.ImportScheduleRuns.Add(run);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        // Subsequent worker steps update these rows directly with compare-and-set operations.
        db.ChangeTracker.Clear();
        return true;
    }

    private async Task<bool> ProcessQueuedAsync(CancellationToken ct)
    {
        var id = await db.ImportScheduleRuns.Where(x => x.Status == "Queued").OrderBy(x => x.ScheduledAt)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        if (id is null) return false;
        var changed = await db.ImportScheduleRuns.Where(x => x.Id == id && x.Status == "Queued")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Preparing").SetProperty(x => x.StartedAt, DateTimeOffset.UtcNow), ct);
        if (changed == 0) return true;
        var run = await db.ImportScheduleRuns.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        var schedule = await db.ImportSchedules.Where(x => x.Id == run.ScheduleId).Select(x => new ImportSchedule
        {
            OrganizationId = x.OrganizationId, CreatedByUserId = x.CreatedByUserId, RealmId = x.RealmId,
            Entity = x.Entity, Region = x.Region, MappingJson = x.MappingJson
        }).SingleAsync(ct);

        try
        {
            if (await ImportScheduleAccess.BlockReasonAsync(db, schedule, ct) is { } blocked)
            {
                await FinishAsync(run.Id, "Blocked", blocked, null, ct);
                return true;
            }

            var prepared = await PrepareAsync(schedule, run, ct);
            if (prepared is null)
            {
                await FinishAsync(run.Id, "Blocked", "company_disconnected", null, ct);
                return true;
            }

            var attached = await db.ImportScheduleRuns.Where(x => x.Id == run.Id && x.Status == "Preparing")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ImportJobId, prepared.JobId), ct);
            if (attached == 0) return true;
            var failures = prepared.Records.Where(x => x.Issues.Any(i => i.Severity == IssueSeverity.Error)).ToArray();
            if (failures.Length > 0)
                await FinishAsync(run.Id, "ValidationFailed", "preview_errors", JsonSerializer.Serialize(failures), ct);
            else if (await ImportScheduleAccess.BlockReasonAsync(db, schedule, ct) is { } lateBlock)
                await FinishAsync(run.Id, "Blocked", lateBlock, null, ct);
            else
                await imports.SubmitAsync(schedule.OrganizationId.ToString(), schedule.RealmId, prepared.JobId, prepared.Version,
                    prepared.Records.Select(x => x.RefNumber).ToArray(), ct, schedule.Entity, run.Id);
        }
        catch (InvalidDataException ex)
        {
            await FinishAsync(run.Id, "ValidationFailed", "invalid_source",
                JsonSerializer.Serialize(new[] { new ScheduledValidationIssue("", [new("INVALID_SOURCE", ex.Message, [])]) }), ct);
        }
        catch (InvalidOperationException)
        {
            await FinishAsync(run.Id, "Failed", "could_not_submit_import", null, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await FinishAsync(run.Id, "Failed", "import_preparation_failed", null, ct);
        }
        return true;
    }

    private async Task<ScheduledPreview?> PrepareAsync(ImportSchedule schedule, ImportScheduleRun run, CancellationToken ct)
    {
        using var file = new MemoryStream(run.SourceBytes!, writable: false);
        var operatorId = schedule.OrganizationId.ToString();
        var realmId = schedule.RealmId;
        var fileName = run.SourceName!;
        switch (schedule.Entity)
        {
            case "Invoice":
                var invoice = await invoices.ExecuteAsync(new(operatorId, realmId, Enum.Parse<Region>(schedule.Region), fileName,
                    file, run.SourceSheet, schedule.MappingJson, null, Scheduled: true), ct);
                return invoice is null ? null : new(invoice.JobId, invoice.PreviewVersion,
                    invoice.Invoices.Select(x => new ScheduledValidationIssue(x.RefNumber, x.Issues)).ToArray());
            case "Bill" or "PurchaseOrder" or "VendorCredit":
                var purchase = await bills.ExecuteAsync(operatorId, realmId, Enum.Parse<Region>(schedule.Region), fileName, file,
                    run.SourceSheet, ct, schedule.MappingJson, Enum.Parse<PurchaseDocumentEntity>(schedule.Entity));
                return new(purchase.JobId, purchase.PreviewVersion,
                    purchase.Bills.Select(x => new ScheduledValidationIssue(x.RefNumber, x.Issues)).ToArray());
            case "SalesReceipt" or "CreditMemo" or "Estimate" or "RefundReceipt":
                var salesDocument = await sales.ExecuteAsync(operatorId, realmId, Enum.Parse<Region>(schedule.Region),
                    Enum.Parse<SalesDocumentEntity>(schedule.Entity), fileName, file, run.SourceSheet, ct, schedule.MappingJson);
                return new(salesDocument.JobId, salesDocument.PreviewVersion,
                    salesDocument.Documents.Select(x => new ScheduledValidationIssue(x.RefNumber, x.Issues)).ToArray());
            case "Payment" or "BillPayment":
                var payment = await payments.ExecuteAsync(operatorId, realmId, Enum.Parse<PaymentImportEntity>(schedule.Entity),
                    fileName, file, run.SourceSheet, ct, schedule.MappingJson);
                return new(payment.JobId, payment.PreviewVersion,
                    payment.Documents.Select(x => new ScheduledValidationIssue(x.RefNumber, x.Issues)).ToArray());
            case "JournalEntry" or "Deposit" or "Transfer":
                var entryBatch = await ledger.ExecuteAsync(operatorId, realmId, Enum.Parse<LedgerImportEntity>(schedule.Entity),
                    fileName, file, run.SourceSheet, ct, schedule.MappingJson);
                return new(entryBatch.JobId, entryBatch.PreviewVersion,
                    entryBatch.Documents.Select(x => new ScheduledValidationIssue(x.RefNumber, x.Issues)).ToArray());
            case "Customer" or "Vendor":
                var contact = await contacts.ExecuteAsync(operatorId, realmId, Enum.Parse<ContactEntity>(schedule.Entity), fileName,
                    file, run.SourceSheet, ignoreUnsupportedFields: false, ct, schedule.MappingJson);
                return new(contact.JobId, contact.PreviewVersion,
                    contact.Contacts.Select(x => new ScheduledValidationIssue(x.DisplayName, x.Issues)).ToArray());
            case "Item" or "Account":
                var entry = await catalog.ExecuteAsync(operatorId, realmId, Enum.Parse<CatalogEntity>(schedule.Entity), fileName,
                    file, run.SourceSheet, ignoreUnsupportedFields: false, ct, schedule.MappingJson);
                return new(entry.JobId, entry.PreviewVersion, entry.Entries.Select(x => new ScheduledValidationIssue(x.Name, x.Issues)).ToArray());
            default:
                throw new InvalidDataException("Unsupported import entity");
        }
    }

    private sealed record ScheduledPreview(Guid JobId, int Version, ScheduledValidationIssue[] Records);

    private Task<int> FinishAsync(Guid id, string status, string error, string? validation, CancellationToken ct) =>
        db.ImportScheduleRuns.Where(x => x.Id == id && x.Status == "Preparing").ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, status).SetProperty(x => x.Error, error).SetProperty(x => x.ValidationJson, validation)
            .SetProperty(x => x.SourceBytes, (byte[]?)null).SetProperty(x => x.CompletedAt, DateTimeOffset.UtcNow), ct);

    private async Task ReconcileAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddMinutes(-15);
        await db.ImportScheduleRuns.Where(x => x.Status == "Preparing" && x.StartedAt <= cutoff)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Failed").SetProperty(x => x.Error, "worker_interrupted")
                .SetProperty(x => x.SourceBytes, (byte[]?)null).SetProperty(x => x.CompletedAt, now), ct);
        var completed = db.ImportScheduleRuns.Where(x => x.Status == "Submitted" && x.ImportJob!.Status == "Completed");
        await completed.Where(x => x.ImportJob!.Attempts.Any(a => a.State != "Succeeded"))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "CompletedWithIssues").SetProperty(x => x.CompletedAt, now), ct);
        await completed.ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Completed").SetProperty(x => x.CompletedAt, now), ct);
    }
}

public sealed record ScheduledValidationIssue(string RefNumber, IReadOnlyList<InvoiceIssue> Issues);
