using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.Infrastructure;

public sealed class EfImportStore(ImportDbContext db) : IImportStore, IBillPreviewStore, IContactPreviewStore, ICatalogPreviewStore, ISalesDocumentPreviewStore, IPurchaseOrderPreviewStore, IPaymentPreviewStore, ILedgerPreviewStore, IVendorCreditPreviewStore, ITimeActivityPreviewStore, IClassificationPreviewStore
{
    // Separate states keep older workers from interpreting sales documents as invoices.
    private const string PendingSales = "PendingSalesDocument";
    private const string WorkingSales = "WorkingSalesDocument";
    private const string PendingOrder = "PendingOrderDocument";
    private const string WorkingOrder = "WorkingOrderDocument";
    private const string PendingPayment = "PendingPaymentImport";
    private const string PendingCreditPayment = "PendingCreditPaymentImport";
    private const string WorkingPayment = "WorkingPaymentImport";
    private const string WritingGuardedPayment = "WritingCustomerPaymentImport";
    private static readonly TimeSpan WorkingTimeout = TimeSpan.FromMinutes(5);
    private const string PendingLedger = "PendingLedgerImport";
    private const string WorkingLedger = "WorkingLedgerImport";
    private const string PendingClassification = "PendingClassificationImport";
    private const string WorkingClassification = "WorkingClassificationImport";

    private static Guid OrganizationFor(string operatorId) => operatorId == "admin" ? TenantIds.Legacy : Guid.Parse(operatorId);
    private static ImportJobSnapshot Snapshot(ImportJob job) => new(job.Id, job.RealmId, job.Status, job.PreviewVersion, job.PayloadJson, job.Entity);
    public Task<bool> RealmAllowedAsync(string operatorId, string realmId, CancellationToken ct) =>
        db.RealmConnections.AnyAsync(x => x.RealmId == realmId && x.OperatorId == operatorId && x.OrganizationId == OrganizationFor(operatorId) && x.IsConnected, ct);

    public Task<string?> GetPresetFieldsJsonAsync(Guid id, string realmId, Region region, CancellationToken ct) =>
        db.MappingPresets.Where(x => x.Id == id && x.RealmId == realmId && x.Region == region.ToString() && x.Entity == "Invoice")
            .Select(x => x.FieldsJson).SingleOrDefaultAsync(ct);

    public Task<(Guid JobId, int PreviewVersion)> SavePreviewAsync(string operatorId, string realmId, Region region,
        string fileName, string fileSha256, IReadOnlyList<PreparedInvoice> invoices, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, region, fileName, fileSha256, "Invoice", JsonSerializer.Serialize(invoices), ct);

    public Task<(Guid JobId, int PreviewVersion)> SaveBillPreviewAsync(string operatorId, string realmId, Region region,
        string fileName, string fileSha256, IReadOnlyList<PreparedBill> bills, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, region, fileName, fileSha256, "Bill", JsonSerializer.Serialize(bills), ct);

    public Task<(Guid JobId, int PreviewVersion)> SavePurchaseOrderPreviewAsync(string operatorId, string realmId, Region region,
        string fileName, string fileSha256, IReadOnlyList<PreparedBill> purchaseOrders, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, region, fileName, fileSha256, "PurchaseOrder", JsonSerializer.Serialize(purchaseOrders), ct);

    public Task<(Guid JobId, int PreviewVersion)> SaveVendorCreditPreviewAsync(string operatorId, string realmId, Region region,
        string fileName, string fileSha256, IReadOnlyList<PreparedBill> credits, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, region, fileName, fileSha256, "VendorCredit", JsonSerializer.Serialize(credits), ct);

    public Task<(Guid JobId, int PreviewVersion)> SaveContactPreviewAsync(string operatorId, string realmId, ContactEntity entity,
        string fileName, string fileSha256, IReadOnlyList<PreparedContact> contacts, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, null, fileName, fileSha256, entity.ToString(), JsonSerializer.Serialize(contacts), ct);

    public Task<(Guid JobId, int PreviewVersion)> SaveCatalogPreviewAsync(string operatorId, string realmId, CatalogEntity entity,
        string fileName, string fileSha256, IReadOnlyList<PreparedCatalogEntry> entries, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, null, fileName, fileSha256, entity.ToString(), JsonSerializer.Serialize(entries), ct);

    public Task<(Guid JobId, int PreviewVersion)> SaveSalesPreviewAsync(string operatorId, string realmId, Region region,
        SalesDocumentEntity entity, string fileName, string fileSha256, IReadOnlyList<PreparedSalesDocument> documents, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, region, fileName, fileSha256, entity.ToString(), JsonSerializer.Serialize(documents), ct);

    public Task<(Guid JobId, int PreviewVersion)> SavePaymentPreviewAsync(string operatorId, string realmId,
        PaymentImportEntity entity, string fileName, string fileSha256, IReadOnlyList<PreparedPayment> documents, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, null, fileName, fileSha256, entity.ToString(), JsonSerializer.Serialize(documents), ct);

    public Task<(Guid JobId, int PreviewVersion)> SaveLedgerPreviewAsync(string operatorId, string realmId,
        LedgerImportEntity entity, string fileName, string fileSha256, IReadOnlyList<PreparedLedgerDocument> documents, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, null, fileName, fileSha256, entity.ToString(), JsonSerializer.Serialize(documents), ct);

    public Task<(Guid JobId, int PreviewVersion)> SaveTimeActivityPreviewAsync(string operatorId, string realmId, string fileName,
        string fileSha256, IReadOnlyList<PreparedTimeActivity> activities, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, null, fileName, fileSha256, PreviewTimeActivities.Entity, JsonSerializer.Serialize(activities), ct);

    public Task<(Guid JobId, int PreviewVersion)> SaveClassificationPreviewAsync(string operatorId, string realmId, ClassificationEntity entity,
        string fileName, string fileSha256, IReadOnlyList<PreparedClassification> entries, CancellationToken ct) =>
        SaveAsync(operatorId, realmId, null, fileName, fileSha256, entity.ToString(), JsonSerializer.Serialize(entries), ct);

    private async Task<(Guid JobId, int PreviewVersion)> SaveAsync(string operatorId, string realmId, Region? region,
        string fileName, string fileSha256, string entity, string payload, CancellationToken ct)
    {
        var job = new ImportJob { OrganizationId = OrganizationFor(operatorId), RealmId = realmId, OperatorId = operatorId, Region = region?.ToString() ?? "",
            FileName = fileName, FileSha256 = fileSha256, Entity = entity, PayloadJson = payload };
        db.ImportJobs.Add(job);
        db.AuditEvents.Add(new AuditEvent { OrganizationId = job.OrganizationId, RealmId = realmId, OperatorId = operatorId, JobId = job.Id, Action = "PreviewCreated" });
        await db.SaveChangesAsync(ct);
        return (job.Id, job.PreviewVersion);
    }

    public async Task<ImportJobSnapshot?> GetJobAsync(string operatorId, string realmId, Guid jobId, CancellationToken ct)
    {
        var job = await db.ImportJobs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == jobId && x.RealmId == realmId && x.OperatorId == operatorId, ct);
        return job is null ? null : Snapshot(job);
    }

    public async Task<ImportJobSnapshot> TrySubmitAsync(string operatorId, string realmId, Guid jobId, int expectedVersion,
        IReadOnlyList<string> refs, CancellationToken ct, Guid? scheduleRunId = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (scheduleRunId is Guid runId)
        {
            var cutoff = DateTimeOffset.UtcNow.AddMinutes(-15);
            var runClaimed = await db.ImportScheduleRuns.Where(x => x.Id == runId && x.ImportJobId == jobId &&
                    x.Status == "Preparing" && x.StartedAt > cutoff)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, "Submitted").SetProperty(r => r.SourceBytes, (byte[]?)null), ct);
            if (runClaimed != 1) throw new InvalidOperationException("The scheduled import is no longer available to submit");
        }
        else if (await db.ImportScheduleRuns.AnyAsync(x => x.ImportJobId == jobId, ct))
            throw new InvalidOperationException("Scheduled previews are submitted by their schedule");
        var claimed = await db.ImportJobs.Where(x => x.Id == jobId && x.RealmId == realmId && x.OperatorId == operatorId &&
                x.Status == "Preview" && x.PreviewVersion == expectedVersion)
            .ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Queued"), ct);
        if (claimed == 1)
        {
            var job = await db.ImportJobs.AsNoTracking().SingleAsync(x => x.Id == jobId, ct);
            var scopes = job.Entity == "Bill"
                ? (JsonSerializer.Deserialize<PreparedBill[]>(job.PayloadJson) ?? []).ToDictionary(x => x.RefNumber, x => "Bill:" + x.VendorId)
                : null;
            var defaultScope = job.Entity switch
            {
                "Customer" or "Vendor" => "ContactDisplayName",
                "Item" or "Account" or "SalesReceipt" or "CreditMemo" or "Estimate" or "RefundReceipt" or "PurchaseOrder" or "VendorCredit"
                    or "Payment" or "BillPayment" or "JournalEntry" or "Deposit" or "Transfer" or "Expense" or "CreditCardCredit"
                    or PreviewTimeActivities.Entity or "Class" or "Location" => job.Entity,
                _ => ""
            };
            var accountNumbers = job.Entity == "Account"
                ? (JsonSerializer.Deserialize<PreparedCatalogEntry[]>(job.PayloadJson) ?? [])
                    .Where(x => x.Account?.Number is { Length: > 0 })
                    .ToDictionary(x => x.Name, x => x.Account!.Number.ToUpperInvariant())
                : null;
            var payments = job.Entity is "Payment" or "BillPayment"
                ? (JsonSerializer.Deserialize<PreparedPayment[]>(job.PayloadJson) ?? []).ToDictionary(x => x.RefNumber)
                : null;
            var attempts = refs.Select(r => new InvoiceAttempt
            {
                JobId = jobId, RealmId = realmId, RefNumber = r, ReferenceScope = scopes?[r] ?? defaultScope,
                SecondaryKey = job.Entity == "BillPayment"
                    ? (payments![r].DocumentId is { Length: > 0 } billId ? billId : null)
                    : accountNumbers?.GetValueOrDefault(r),
                State = job.Entity switch
                {
                    "SalesReceipt" or "CreditMemo" or "RefundReceipt" => PendingSales,
                    "Estimate" or "PurchaseOrder" or "VendorCredit" => PendingOrder,
                    "Payment" when payments![r].HasCreditMemos() => PendingCreditPayment,
                    "Payment" or "BillPayment" => PendingPayment,
                    "JournalEntry" or "Deposit" or "Transfer" or "Expense" or "CreditCardCredit" or PreviewTimeActivities.Entity => PendingLedger,
                    "Class" or "Location" => PendingClassification,
                    _ => "Pending"
                }
            }).ToArray();
            db.InvoiceAttempts.AddRange(attempts);
            if (job.Entity == "Payment")
            {
                db.PaymentInvoiceReservations.AddRange(attempts.SelectMany(attempt => payments![attempt.RefNumber].GetAllocations()
                    .Select(line => new PaymentInvoiceReservation
                    {
                        RealmId = realmId, InvoiceId = line.DocumentId, AttemptId = attempt.Id
                    })));
                db.PaymentCreditMemoReservations.AddRange(attempts.SelectMany(attempt => payments![attempt.RefNumber].GetCreditMemos()
                    .Select(memo => new PaymentCreditMemoReservation
                    {
                        RealmId = realmId, CreditMemoId = memo.Id, AttemptId = attempt.Id
                    })));
            }
            if (job.Entity == "BillPayment")
            {
                db.BillPaymentBillReservations.AddRange(attempts.SelectMany(attempt => payments![attempt.RefNumber].GetAllocations()
                    .Select(line => new BillPaymentBillReservation
                    {
                        RealmId = realmId, BillId = line.DocumentId, AttemptId = attempt.Id
                    })));
                db.BillPaymentCreditReservations.AddRange(attempts.SelectMany(attempt => payments![attempt.RefNumber].GetCredits()
                    .Select(credit => new BillPaymentCreditReservation
                    {
                        RealmId = realmId, VendorCreditId = credit.Id, AttemptId = attempt.Id
                    })));
            }
            if (job.Entity == "Deposit")
            {
                var deposits = (JsonSerializer.Deserialize<PreparedLedgerDocument[]>(job.PayloadJson) ?? [])
                    .ToDictionary(document => document.RefNumber, StringComparer.Ordinal);
                db.DepositSourceReservations.AddRange(attempts.SelectMany(attempt => deposits[attempt.RefNumber].Lines
                    .Select(line => line.LinkedTxn).OfType<DepositSourceLink>()
                    .Select(link => new DepositSourceReservation
                    {
                        RealmId = realmId, SourceType = link.Type.ToString(), SourceId = link.Id, AttemptId = attempt.Id
                    })));
            }
            db.AuditEvents.Add(new AuditEvent { OrganizationId = OrganizationFor(operatorId), RealmId = realmId, OperatorId = operatorId, JobId = jobId, Action = "ImportSubmitted" });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                await transaction.RollbackAsync(ct);
                if (ex.InnerException is PostgresException { ConstraintName: "PK_BillPaymentBillReservations" })
                    throw new InvalidOperationException("A bill is already reserved by a Bill Payment import in this QBO company", ex);
                if (ex.InnerException is PostgresException { ConstraintName: "PK_BillPaymentCreditReservations" })
                    throw new InvalidOperationException("The Vendor Credit is already reserved by a Bill Payment import in this QBO company", ex);
                if (ex.InnerException is PostgresException { ConstraintName: "PK_PaymentCreditMemoReservations" })
                    throw new InvalidOperationException("A Credit Memo is already reserved by a customer payment import in this QBO company", ex);
                if (ex.InnerException is PostgresException { ConstraintName: "PK_PaymentInvoiceReservations" })
                    throw new InvalidOperationException("An invoice is already reserved by a customer payment import in this QBO company", ex);
                if (ex.InnerException is PostgresException { ConstraintName: "PK_DepositSourceReservations" })
                    throw new InvalidOperationException("A Payment or Sales Receipt is already reserved by another deposit import in this QBO company", ex);
                var message = job.Entity switch
                {
                    "Payment" or "BillPayment" => "This reference or target document is already reserved by a payment import",
                    PreviewTimeActivities.Entity => "This time activity reference is already reserved in this QBO company",
                    "Class" or "Location" => "This name and parent are already reserved for this record type in this QBO company",
                    "Bill" => "This vendor's bill reference is already reserved in this QBO company",
                    "Customer" or "Vendor" => "This display name is already reserved by a Customer or Vendor import in this QBO company",
                    "Account" => "This account name or number is already reserved by an Account import in this QBO company",
                    "Item" => "This item name is already reserved by an Item import in this QBO company",
                    "SalesReceipt" or "CreditMemo" or "Estimate" or "RefundReceipt" or "PurchaseOrder" or "VendorCredit"
                        or "JournalEntry" or "Deposit" or "Transfer" or "Expense" or "CreditCardCredit" => "This document number is already reserved for this document type in this QBO company",
                    _ => "Invoice document number is already queued in this QBO company"
                };
                throw new InvalidOperationException(message, ex);
            }
        }
        if (scheduleRunId is not null && claimed != 1) throw new InvalidOperationException("The scheduled import preview was already submitted");
        await transaction.CommitAsync(ct);
        return Snapshot(await db.ImportJobs.AsNoTracking().SingleAsync(x => x.Id == jobId, ct));
    }

    public async Task<AttemptSnapshot?> GetAttemptAsync(string operatorId, string realmId, Guid jobId, string refNumber, CancellationToken ct)
    {
        var attempt = await db.InvoiceAttempts.AsNoTracking().Include(x => x.Job)
            .SingleOrDefaultAsync(x => x.JobId == jobId && x.RefNumber == refNumber && x.Job!.RealmId == realmId &&
                x.Job.OperatorId == operatorId, ct);
        return attempt is null ? null : new(attempt.Id, attempt.State);
    }

    public async Task<bool> TryRetryAsync(string operatorId, string realmId, Guid jobId, Guid attemptId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockJobAsync(jobId, ct);
        var changed = await db.InvoiceAttempts.Where(x => x.Id == attemptId && x.JobId == jobId && x.RealmId == realmId &&
                x.Job!.OperatorId == operatorId && x.State == "NeedsReview")
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.State, "Pending").SetProperty(a => a.ErrorCode, (string?)null)
                .SetProperty(a => a.ErrorMessage, (string?)null).SetProperty(a => a.ClaimedAt, (DateTimeOffset?)null), ct);
        if (changed != 1) { await transaction.RollbackAsync(ct); return false; }
        await db.ImportJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Queued"), ct);
        await db.ImportScheduleRuns.Where(x => x.ImportJobId == jobId && x.Status == "CompletedWithIssues")
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, "Submitted").SetProperty(r => r.CompletedAt, (DateTimeOffset?)null), ct);
        var entity = await db.ImportJobs.Where(x => x.Id == jobId).Select(x => x.Entity).SingleAsync(ct);
        db.AuditEvents.Add(new AuditEvent { OrganizationId = OrganizationFor(operatorId), RealmId = realmId, OperatorId = operatorId, JobId = jobId, Action = entity + "Retried" });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<bool> ReconcileExpiredWorkingAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - WorkingTimeout;
        var expired = await db.InvoiceAttempts.AsNoTracking().Where(x => (x.State == "Working" || x.State == WorkingSales ||
            x.State == WorkingOrder || x.State == WorkingPayment || x.State == WritingGuardedPayment || x.State == WorkingLedger ||
            x.State == WorkingClassification) && x.ClaimedAt < cutoff).FirstOrDefaultAsync(ct);
        if (expired is null) return false;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockJobAsync(expired.JobId, ct);
        var changed = await db.InvoiceAttempts.Where(x => x.Id == expired.Id && x.State == expired.State && x.ClaimedAt == expired.ClaimedAt)
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.SecondaryKey, a => a.State == WorkingPayment ? null : a.SecondaryKey)
                .SetProperty(a => a.State, "NeedsReview").SetProperty(a => a.ErrorCode, "WORKER_INTERRUPTED")
                .SetProperty(a => a.ErrorMessage, "Previous write outcome is uncertain; reconcile before retry"), ct);
        if (changed != 0)
        {
            if (expired.ReferenceScope == "Payment" && expired.State == WorkingPayment)
                await ReleaseCustomerPaymentSourcesAsync(expired.Id, ct);
            if (expired.ReferenceScope == "BillPayment" && expired.State == WorkingPayment)
                await ReleaseBillPaymentSourcesAsync(expired.Id, ct);
            await CompleteJobIfFinishedAsync(expired.JobId, ct);
        }
        await transaction.CommitAsync(ct);
        return true;
    }

    public async Task<ClaimedInvoice?> ClaimNextAsync(CancellationToken ct)
    {
        var next = await db.InvoiceAttempts.AsNoTracking().Where(x => (x.State == "Pending" || x.State == PendingSales ||
            x.State == PendingOrder || x.State == PendingPayment || x.State == PendingCreditPayment || x.State == PendingLedger || x.State == PendingClassification) &&
            (x.State != "Pending" || db.RealmConnections.Any(c => c.RealmId == x.RealmId && c.IsConnected) ||
                db.ImportScheduleRuns.Any(r => r.ImportJobId == x.JobId)))
            .OrderBy(x => x.Job!.CreatedAt).FirstOrDefaultAsync(ct);
        if (next is null) return null;
        var claimedAt = DateTimeOffset.UtcNow;
        var working = next.State switch
        {
            PendingSales => WorkingSales,
            PendingOrder => WorkingOrder,
            PendingPayment or PendingCreditPayment => WorkingPayment,
            PendingLedger => WorkingLedger,
            PendingClassification => WorkingClassification,
            _ => "Working"
        };
        var claimed = await db.InvoiceAttempts.Where(x => x.Id == next.Id && x.State == next.State)
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.State, working).SetProperty(a => a.ClaimedAt, claimedAt), ct);
        if (claimed == 0) return null;
        var persistedClaimedAt = await db.InvoiceAttempts.AsNoTracking().Where(x => x.Id == next.Id)
            .Select(x => x.ClaimedAt).SingleAsync(ct) ?? throw new InvalidOperationException("Claim timestamp missing");
        var job = await db.ImportJobs.AsNoTracking().SingleAsync(x => x.Id == next.JobId, ct);
        var schedule = await db.ImportScheduleRuns.AsNoTracking().Where(x => x.ImportJobId == job.Id)
            .Select(x => new ImportSchedule { OrganizationId = x.Schedule.OrganizationId, RealmId = x.Schedule.RealmId,
                CreatedByUserId = x.Schedule.CreatedByUserId }).SingleOrDefaultAsync(ct);
        if (schedule is not null && await ImportScheduleAccess.BlockReasonAsync(db, schedule, ct) is { } blocked)
        {
            await CompleteAttemptAsync(new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null), "Failed", null,
                blocked, "Scheduled import access changed before the QuickBooks write", ct);
            return null;
        }
        if (job.Entity is "SalesReceipt" or "CreditMemo" or "Estimate" or "RefundReceipt" or "PurchaseOrder" or "VendorCredit"
            or "Payment" or "BillPayment" or "JournalEntry" or "Deposit" or "Transfer" or "Expense" or "CreditCardCredit"
            or PreviewTimeActivities.Entity or "Class" or "Location")
        {
            if (!await RealmAllowedAsync(job.OperatorId, job.RealmId, ct) ||
                !await SubscriptionStore.ActiveTrials(db, DateTimeOffset.UtcNow).AnyAsync(x => x.OrganizationId == job.OrganizationId, ct))
            {
                await CompleteAttemptAsync(new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null), "Failed", null,
                    "IMPORT_ACCESS_CHANGED", "The company connection or active trial changed before import.", ct);
                return null;
            }
            if (job.Entity is "Class" or "Location")
            {
                var entry = (JsonSerializer.Deserialize<PreparedClassification[]>(job.PayloadJson) ?? []).Single(x => x.RefNumber == next.RefNumber);
                return new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null,
                    Classification: entry, ClassificationType: Enum.Parse<ClassificationEntity>(job.Entity));
            }
            if (job.Entity == PreviewTimeActivities.Entity)
            {
                var activity = (JsonSerializer.Deserialize<PreparedTimeActivity[]>(job.PayloadJson) ?? []).Single(x => x.RefNumber == next.RefNumber);
                return new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null, TimeActivity: activity);
            }
            if (job.Entity is "Payment" or "BillPayment")
            {
                var payment = (JsonSerializer.Deserialize<PreparedPayment[]>(job.PayloadJson) ?? []).Single(x => x.RefNumber == next.RefNumber);
                return new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null,
                    Payment: payment, PaymentType: Enum.Parse<PaymentImportEntity>(job.Entity));
            }
            if (job.Entity is "JournalEntry" or "Deposit" or "Transfer" or "Expense" or "CreditCardCredit")
            {
                var ledgerDocument = (JsonSerializer.Deserialize<PreparedLedgerDocument[]>(job.PayloadJson) ?? []).Single(x => x.RefNumber == next.RefNumber);
                return new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null,
                    LedgerDocument: ledgerDocument, LedgerType: Enum.Parse<LedgerImportEntity>(job.Entity));
            }
            if (job.Entity is "PurchaseOrder" or "VendorCredit")
            {
                var order = (JsonSerializer.Deserialize<PreparedBill[]>(job.PayloadJson) ?? []).Single(x => x.RefNumber == next.RefNumber);
                return job.Entity == "PurchaseOrder"
                    ? new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null, PurchaseOrder: order)
                    : new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null, VendorCredit: order);
            }
            var document = (JsonSerializer.Deserialize<PreparedSalesDocument[]>(job.PayloadJson) ?? []).Single(x => x.RefNumber == next.RefNumber);
            return new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null,
                SalesDocument: document, SalesDocumentType: Enum.Parse<SalesDocumentEntity>(job.Entity));
        }
        if (job.Entity == "Bill")
        {
            var bill = (JsonSerializer.Deserialize<PreparedBill[]>(job.PayloadJson) ?? []).Single(x => x.RefNumber == next.RefNumber);
            return new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null, bill);
        }
        if (job.Entity is "Customer" or "Vendor")
        {
            var contact = (JsonSerializer.Deserialize<PreparedContact[]>(job.PayloadJson) ?? []).Single(x => x.DisplayName == next.RefNumber);
            return new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null, Contact: contact,
                ContactType: Enum.Parse<ContactEntity>(job.Entity));
        }
        if (job.Entity is "Item" or "Account")
        {
            var entry = (JsonSerializer.Deserialize<PreparedCatalogEntry[]>(job.PayloadJson) ?? []).Single(x => x.Name == next.RefNumber);
            return new(next.Id, job.Id, job.RealmId, persistedClaimedAt, null, CatalogEntry: entry,
                CatalogType: Enum.Parse<CatalogEntity>(job.Entity));
        }
        var invoice = (JsonSerializer.Deserialize<List<PreparedInvoice>>(job.PayloadJson) ?? [])
            .Single(x => x.RefNumber == next.RefNumber);
        return new(next.Id, job.Id, job.RealmId, persistedClaimedAt, invoice);
    }

    public async Task<DateTimeOffset?> TryBeginGuardedPaymentWriteAsync(ClaimedInvoice claim, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - WorkingTimeout;
        var scope = claim.PaymentType == PaymentImportEntity.BillPayment ? "BillPayment" : "Payment";
        var changed = await db.InvoiceAttempts.Where(x => x.Id == claim.AttemptId && x.ReferenceScope == scope &&
                x.State == WorkingPayment && x.ClaimedAt == claim.ClaimedAt && x.ClaimedAt >= cutoff)
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.State, WritingGuardedPayment).SetProperty(a => a.ClaimedAt, now), ct);
        return changed == 1
            ? await db.InvoiceAttempts.Where(x => x.Id == claim.AttemptId).Select(x => x.ClaimedAt).SingleAsync(ct)
            : null;
    }

    public async Task<DateTimeOffset?> TryBeginReferenceWriteAsync(ClaimedInvoice claim, string referenceScope, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - WorkingTimeout;
        var state = referenceScope == PreviewTimeActivities.Entity ? WorkingLedger : WorkingClassification;
        var changed = await db.InvoiceAttempts.Where(x => x.Id == claim.AttemptId &&
                x.ReferenceScope == referenceScope && x.State == state &&
                x.ClaimedAt == claim.ClaimedAt && x.ClaimedAt >= cutoff)
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.ClaimedAt, now), ct);
        return changed == 1
            ? await db.InvoiceAttempts.Where(x => x.Id == claim.AttemptId).Select(x => x.ClaimedAt).SingleAsync(ct)
            : null;
    }

    public async Task CompleteAttemptAsync(ClaimedInvoice claim, string state, string? qboId, string? errorCode, string? errorMessage, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockJobAsync(claim.JobId, ct);
        var saved = await db.InvoiceAttempts.Where(x => x.Id == claim.AttemptId && (x.State == "Working" || x.State == WorkingSales ||
                x.State == WorkingOrder || x.State == WorkingPayment || x.State == WritingGuardedPayment || x.State == WorkingLedger ||
                x.State == WorkingClassification) && x.ClaimedAt == claim.ClaimedAt)
            .ExecuteUpdateAsync(x => x.SetProperty(a => a.SecondaryKey, a => a.State == WorkingPayment || (a.State == WritingGuardedPayment && state != "NeedsReview") ? null : a.SecondaryKey)
                .SetProperty(a => a.State, state).SetProperty(a => a.QboId, qboId)
                .SetProperty(a => a.ErrorCode, errorCode).SetProperty(a => a.ErrorMessage, errorMessage), ct);
        if (saved != 0)
        {
            if (state == "Failed")
                await db.DepositSourceReservations.Where(x => x.AttemptId == claim.AttemptId).ExecuteDeleteAsync(ct);
            if (state == "Failed" || (claim.PaymentType == PaymentImportEntity.Payment && errorCode != "QBO_WRITE_UNCERTAIN"))
                await ReleaseCustomerPaymentSourcesAsync(claim.AttemptId, ct);
            if (state == "Failed" ||
                (claim.PaymentType == PaymentImportEntity.BillPayment && (state == "Succeeded" || errorCode == "DUPLICATE_PAYMENT")))
                await ReleaseBillPaymentSourcesAsync(claim.AttemptId, ct);
            await CompleteJobIfFinishedAsync(claim.JobId, ct);
        }
        await transaction.CommitAsync(ct);
    }

    private async Task ReleaseCustomerPaymentSourcesAsync(Guid attemptId, CancellationToken ct)
    {
        await db.PaymentInvoiceReservations.Where(x => x.AttemptId == attemptId).ExecuteDeleteAsync(ct);
        await db.PaymentCreditMemoReservations.Where(x => x.AttemptId == attemptId).ExecuteDeleteAsync(ct);
    }

    private async Task ReleaseBillPaymentSourcesAsync(Guid attemptId, CancellationToken ct)
    {
        await db.BillPaymentBillReservations.Where(x => x.AttemptId == attemptId).ExecuteDeleteAsync(ct);
        await db.BillPaymentCreditReservations.Where(x => x.AttemptId == attemptId).ExecuteDeleteAsync(ct);
    }

    private async Task LockJobAsync(Guid jobId, CancellationToken ct) =>
        _ = await db.ImportJobs.FromSqlInterpolated($"SELECT * FROM \"ImportJobs\" WHERE \"Id\" = {jobId} FOR UPDATE")
            .AsNoTracking().SingleAsync(ct);

    private async Task CompleteJobIfFinishedAsync(Guid jobId, CancellationToken ct)
    {
        var unfinished = await db.InvoiceAttempts.AnyAsync(x => x.JobId == jobId && (x.State == "Pending" || x.State == "Working" ||
            x.State == PendingSales || x.State == PendingOrder || x.State == PendingPayment || x.State == PendingCreditPayment || x.State == WorkingSales ||
            x.State == WorkingOrder || x.State == WorkingPayment || x.State == WritingGuardedPayment || x.State == PendingLedger ||
            x.State == WorkingLedger || x.State == PendingClassification || x.State == WorkingClassification), ct);
        if (!unfinished) await db.ImportJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(x => x.SetProperty(j => j.Status, "Completed"), ct);
    }

    public async Task<ImportStatus?> GetStatusAsync(string operatorId, string realmId, Guid jobId, CancellationToken ct)
    {
        var job = await db.ImportJobs.AsNoTracking().Include(x => x.Attempts)
            .SingleOrDefaultAsync(x => x.Id == jobId && x.RealmId == realmId && x.OperatorId == operatorId, ct);
        return job is null ? null : new(job.Id, job.Status, job.PreviewVersion, job.PayloadJson,
            job.Attempts.Select(a => new AttemptStatus(a.RefNumber, DisplayAttemptState(a.State), a.QboId, a.ErrorCode, a.ErrorMessage)).ToArray(), job.Entity);
    }

    private static string DisplayAttemptState(string state) => state switch
    {
        PendingSales or PendingOrder or PendingPayment or PendingCreditPayment or PendingLedger or PendingClassification => "Pending",
        WorkingSales or WorkingOrder or WorkingPayment or WritingGuardedPayment or WorkingLedger or WorkingClassification => "Working",
        _ => state
    };

    public async Task<IReadOnlyList<MappingPresetSnapshot>?> GetMappingsAsync(string operatorId, string realmId, CancellationToken ct)
    {
        if (!await RealmAllowedAsync(operatorId, realmId, ct)) return null;
        return await db.MappingPresets.Where(x => x.RealmId == realmId && x.OrganizationId == OrganizationFor(operatorId))
            .Select(x => new MappingPresetSnapshot(x.Id, x.Name, x.Region, x.FieldsJson, x.Entity)).ToListAsync(ct);
    }

    public async Task<Guid?> SaveMappingAsync(string operatorId, string realmId, string name, string region,
        IReadOnlyDictionary<string, string> fields, CancellationToken ct, string entity = "Invoice")
    {
        if (!await RealmAllowedAsync(operatorId, realmId, ct)) return null;
        var preset = new MappingPreset { OrganizationId = OrganizationFor(operatorId), RealmId = realmId, Name = name, Region = region,
            Entity = entity, FieldsJson = JsonSerializer.Serialize(fields) };
        db.MappingPresets.Add(preset);
        await db.SaveChangesAsync(ct);
        return preset.Id;
    }

    public async Task<IReadOnlyList<RealmConnectionSnapshot>> GetConnectionsAsync(string operatorId, CancellationToken ct) =>
        await db.RealmConnections.Where(x => x.OperatorId == operatorId && x.OrganizationId == OrganizationFor(operatorId))
            .Select(x => new RealmConnectionSnapshot(x.RealmId, x.IsSandbox, x.AccessExpiresAt, x.IsConnected)).ToListAsync(ct);
}
