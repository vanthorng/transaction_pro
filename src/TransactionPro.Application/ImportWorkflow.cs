using System.Text.Json;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public sealed class ImportWorkflow(IImportStore store, IQboGateway qbo, IBillGateway? bills = null,
    IContactGateway? contacts = null, ICatalogGateway? catalog = null, ISalesDocumentGateway? sales = null,
    IPurchaseOrderGateway? purchaseOrders = null, IPaymentImportGateway? payments = null, ILedgerImportGateway? ledger = null,
    IVendorCreditGateway? vendorCredits = null, ITimeActivityGateway? timeActivities = null,
    IClassificationImportGateway? classifications = null)
{
    public async Task<ImportJobSnapshot> SubmitAsync(string operatorId, string realmId, Guid jobId,
        int expectedVersion, string[] selectedRefs, CancellationToken ct, string entity = "Invoice", Guid? scheduleRunId = null)
    {
        var job = await store.GetJobAsync(operatorId, realmId, jobId, ct)
            ?? throw new KeyNotFoundException("Import job not found");
        if (job.Entity != entity) throw new KeyNotFoundException("Import job not found");
        if (job.PreviewVersion != expectedVersion) throw new InvalidOperationException("Preview version changed");
        if (job.Status != "Preview") return job;
        var candidates = entity switch
        {
            "Payment" or "BillPayment" => (JsonSerializer.Deserialize<PreparedPayment[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.Issues)),
            "JournalEntry" or "Deposit" or "Transfer" or "Expense" or "CreditCardCredit" => (JsonSerializer.Deserialize<PreparedLedgerDocument[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.Issues)),
            PreviewTimeActivities.Entity => (JsonSerializer.Deserialize<PreparedTimeActivity[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.Issues)),
            "Class" or "Location" => (JsonSerializer.Deserialize<PreparedClassification[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.Issues)),
            "Bill" or "PurchaseOrder" or "VendorCredit" => (JsonSerializer.Deserialize<PreparedBill[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.Issues)),
            "SalesReceipt" or "CreditMemo" or "Estimate" or "RefundReceipt" => (JsonSerializer.Deserialize<PreparedSalesDocument[]>(job.PayloadJson) ?? []).Select(x => (x.RefNumber, x.Issues)),
            "Customer" or "Vendor" => (JsonSerializer.Deserialize<PreparedContact[]>(job.PayloadJson) ?? []).Select(x => (RefNumber: x.DisplayName, x.Issues)),
            "Item" or "Account" => (JsonSerializer.Deserialize<PreparedCatalogEntry[]>(job.PayloadJson) ?? []).Select(x => (RefNumber: x.Name, x.Issues)),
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
        return await store.TrySubmitAsync(operatorId, realmId, jobId, expectedVersion, refs, ct, scheduleRunId);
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
        if (claim.CatalogEntry is { } entry && claim.CatalogType is { } catalogType)
        {
            var gateway = catalog ?? throw new InvalidOperationException("Catalog gateway is unavailable");
            await RunNamedAsync(claim,
                async () => (await gateway.FindExistingAsync(claim.RealmId, catalogType, [entry.Identity], ct)).Count > 0,
                () => gateway.CreateCatalogEntryAsync(claim.RealmId, catalogType, entry, ct),
                catalogType == CatalogEntity.Account ? "DUPLICATE_ACCOUNT_IN_QBO" : "DUPLICATE_NAME_IN_QBO",
                catalogType == CatalogEntity.Account ? "The account name or number is already used in QBO."
                    : "The item name is already used in QBO.", ct);
            return true;
        }
        if (claim.SalesDocument is { } document && claim.SalesDocumentType is { } salesType)
        {
            await RunSalesDocumentAsync(claim, document, salesType, ct);
            return true;
        }
        if (claim.Payment is { } payment && claim.PaymentType is { } paymentType)
        {
            await RunPaymentAsync(claim, paymentType, payment, ct);
            return true;
        }
        if (claim.LedgerDocument is { } ledgerDocument && claim.LedgerType is { } ledgerType)
        {
            await RunLedgerImportAsync(claim, ledgerType, ledgerDocument, ct);
            return true;
        }
        if (claim.TimeActivity is { } activity)
        {
            await RunTimeActivityAsync(claim, activity, ct);
            return true;
        }
        if (claim.Classification is { } classification && claim.ClassificationType is { } classificationType)
        {
            await RunClassificationAsync(claim, classificationType, classification, ct);
            return true;
        }
        if (claim.PurchaseOrder is { } order)
        {
            await RunPurchaseOrderAsync(claim, order, ct);
            return true;
        }
        if (claim.VendorCredit is { } credit)
        {
            await RunVendorCreditAsync(claim, credit, ct);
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

    private async Task RunPaymentAsync(ClaimedInvoice claim, PaymentImportEntity entity, PreparedPayment payment, CancellationToken ct)
    {
        var gateway = payments ?? throw new InvalidOperationException("Payment import gateway is unavailable");
        var realm = claim.RealmId;
        bool valid;
        try
        {
            valid = await gateway.IsSingleCurrencyAsync(realm, ct) &&
                ((entity == PaymentImportEntity.Payment && payment.HasCreditMemos() &&
                    payment.GetReceivedAmount() == 0m && payment.AccountId.Length == 0) ||
                    await gateway.IsPaymentAccountEligibleAsync(realm, entity, payment.AccountId, payment.PayType, ct));
            var requireSourcePayableAccount = payment.HasVendorCredits();
            foreach (var allocation in payment.GetAllocations())
            {
                if (!valid) break;
                var current = await gateway.ReadPaymentTargetAsync(realm, entity, allocation.DocumentId,
                    requireSourcePayableAccount: requireSourcePayableAccount, ct);
                valid = current is not null && current == allocation.Target;
            }
            foreach (var credit in payment.GetCredits())
            {
                if (!valid) break;
                var current = await gateway.ReadVendorCreditTargetAsync(realm, credit.Id, ct);
                valid = current is not null && current == credit.Target;
            }
            foreach (var memo in payment.GetCreditMemos())
            {
                if (!valid) break;
                var current = await gateway.ReadCreditMemoTargetAsync(realm, memo.Id, ct);
                valid = current is not null && current == memo.Target;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_READ_FAILED",
                "Could not recheck the target document, applied credit, or payment account. No create was attempted.", ct);
            return;
        }
        if (!valid)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "PAYMENT_PREVIEW_STALE",
                "The document, applied credit, company currency settings, or payment account changed. Create a new preview.", ct);
            return;
        }

        await RunNamedAsync(claim,
            () => gateway.PaymentReferenceExistsAsync(realm, entity, payment.PayeeId, payment.RefNumber, ct),
            () => gateway.CreateRecordedPaymentAsync(realm, entity, payment, ct),
            "DUPLICATE_PAYMENT", "The reference already exists in QuickBooks. No create was attempted.", ct,
            beginGuardedPaymentWrite: true,
            duplicateIsDefinitive: payment.HasVendorCredits() || payment.HasCreditMemos());
    }

    private async Task RunLedgerImportAsync(ClaimedInvoice claim, LedgerImportEntity entity,
        PreparedLedgerDocument document, CancellationToken ct)
    {
        var gateway = ledger ?? throw new InvalidOperationException("Ledger gateway is unavailable");
        var useGlobalTax = false;
        var linkedDeposit = entity == LedgerImportEntity.Deposit && document.Lines.Any(line => line.LinkedTxn is not null);
        Dictionary<string, IReadOnlyList<InvoiceIssue>> issues;
        bool duplicateLinkedDeposit;
        Task<IReadOnlySet<string>> FindReferencesAsync() => gateway.FindLedgerReferencesAsync(claim.RealmId, entity, [document], ct);
        try
        {
            duplicateLinkedDeposit = linkedDeposit && (await FindReferencesAsync()).Contains(document.RefNumber);
            if (linkedDeposit && !duplicateLinkedDeposit) useGlobalTax = await UsesGlobalTaxAsync();
            issues = duplicateLinkedDeposit ? [] :
                await PreviewLedgerImports.ValidateReferencesAsync(gateway, claim.RealmId, entity, [document], ct);
            if (issues.Count == 0 && PreviewLedgerImports.IsPurchase(entity))
                useGlobalTax = await UsesGlobalTaxAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_READ_FAILED",
                "Could not revalidate the ledger references and company settings. No create was attempted.", ct);
            return;
        }
        const string duplicateCode = "DUPLICATE_REFERENCE_IN_QBO";
        const string duplicateMessage = "This transaction reference already exists in QuickBooks. No create was attempted.";
        if (duplicateLinkedDeposit)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, duplicateCode, duplicateMessage, ct);
            return;
        }
        if (issues.TryGetValue(document.RefNumber, out var errors))
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, errors[0].Code, errors[0].Message, ct);
            return;
        }
        await RunNamedAsync(claim,
            linkedDeposit ? null : async () => (await FindReferencesAsync()).Contains(document.RefNumber),
            () => gateway.CreateLedgerDocumentAsync(claim.RealmId, entity, document, useGlobalTax, ct),
            duplicateCode, duplicateMessage, ct);

        async Task<bool> UsesGlobalTaxAsync()
        {
            var country = (await gateway.GetCountryAsync(claim.RealmId, ct))?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(country))
                throw new InvalidOperationException("QuickBooks did not return a company country.");
            return country is not ("US" or "USA");
        }
    }

    private async Task RunPurchaseOrderAsync(ClaimedInvoice claim, PreparedBill order, CancellationToken ct)
    {
        var gateway = purchaseOrders ?? throw new InvalidOperationException("Purchase Order gateway is unavailable");
        PurchaseOrderPreferences preferences;
        try { preferences = await gateway.ReadPurchaseOrderPreferencesAsync(claim.RealmId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_READ_FAILED",
                "Could not check QuickBooks purchasing settings. No create was attempted.", ct);
            return;
        }
        if (preferences.BlockReason() is { } blocked)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, blocked.Code, blocked.Message, ct);
            return;
        }

        await RunNamedAsync(claim,
            async () => await gateway.FindPurchaseOrderIdAsync(claim.RealmId, order.RefNumber, ct) is not null,
            () => gateway.CreatePurchaseOrderAsync(claim.RealmId, order, ct),
            "DUPLICATE_DOC_NUMBER", "The purchase order number already exists in QuickBooks. No create was attempted.", ct);
    }

    private async Task RunSalesDocumentAsync(ClaimedInvoice claim, PreparedSalesDocument document, SalesDocumentEntity entity, CancellationToken ct)
    {
        var gateway = sales ?? throw new InvalidOperationException("Sales document gateway is unavailable");
        SalesImportPreferences preferences;
        bool accountCurrent;
        try
        {
            preferences = await gateway.ReadSalesImportPreferencesAsync(claim.RealmId, ct);
            accountCurrent = entity != SalesDocumentEntity.RefundReceipt ||
                (document.RefundAccountName is { Length: > 0 } name && document.DepositAccountId is { Length: > 0 } accountId &&
                 await gateway.FindDepositAccountIdAsync(claim.RealmId, name, ct) == accountId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_READ_FAILED",
                "Could not check QuickBooks sales settings. No create was attempted.", ct);
            return;
        }
        if (preferences.BlockReason(entity) is { } blocked)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, blocked.Code, blocked.Message, ct);
            return;
        }
        if (!accountCurrent)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "REFUND_ACCOUNT_CHANGED",
                "The refund funding account changed. Create a new preview.", ct);
            return;
        }

        await RunNamedAsync(claim,
            async () => await gateway.FindSalesDocumentIdAsync(claim.RealmId, entity, document.RefNumber, ct) is not null,
            () => gateway.CreateSalesDocumentAsync(claim.RealmId, entity, document, ct),
            "DUPLICATE_DOC_NUMBER", "The document number already exists in QuickBooks. No create was attempted.", ct);
    }

    private async Task RunVendorCreditAsync(ClaimedInvoice claim, PreparedBill credit, CancellationToken ct)
    {
        var gateway = vendorCredits ?? throw new InvalidOperationException("Vendor Credit gateway is unavailable");
        bool allowed;
        try { allowed = await gateway.CanImportVendorCreditsAsync(claim.RealmId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_READ_FAILED",
                "Could not check QuickBooks purchasing settings. No create was attempted.", ct);
            return;
        }
        if (!allowed)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "VENDOR_CREDIT_SETTINGS_UNSUPPORTED",
                PreviewBills.VendorCreditSettingsMessage, ct);
            return;
        }
        await RunNamedAsync(claim,
            async () => await gateway.FindVendorCreditIdAsync(claim.RealmId, credit.RefNumber, ct) is not null,
            () => gateway.CreateVendorCreditAsync(claim.RealmId, credit, ct),
            "DUPLICATE_VENDOR_CREDIT", "The vendor credit reference already exists in QuickBooks. No create was attempted.", ct);
    }

    private async Task RunContactAsync(ClaimedInvoice claim, PreparedContact contact, CancellationToken ct)
    {
        var gateway = contacts ?? throw new InvalidOperationException("Contact gateway is unavailable");
        var entity = claim.ContactType ?? throw new InvalidOperationException("Contact type is missing");
        await RunNamedAsync(claim,
            async () => (await gateway.FindConflictsAsync(claim.RealmId, [contact.DisplayName], ct)).Count > 0,
            () => gateway.CreateContactAsync(claim.RealmId, entity, contact.Details, ct),
            "DUPLICATE_NAME_IN_QBO", "This display name is already used in QBO. No create was attempted.", ct);
    }

    private async Task RunTimeActivityAsync(ClaimedInvoice claim, PreparedTimeActivity activity, CancellationToken ct)
    {
        var gateway = timeActivities ?? throw new InvalidOperationException("Time Activity gateway is unavailable");
        IReadOnlySet<string> workers;
        try
        {
            workers = await gateway.ReadActiveWorkersAsync(claim.RealmId, activity.NameOf!.Value, [activity.WorkerId], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_READ_FAILED",
                "Could not recheck the time activity worker. No create was attempted.", ct);
            return;
        }
        if (!workers.Contains(activity.WorkerId))
        {
            var issue = PreviewTimeActivities.InactiveWorker(activity.SourceRows);
            await store.CompleteAttemptAsync(claim, "Failed", null, issue.Code, issue.Message, ct);
            return;
        }
        var claimedAt = await store.TryBeginReferenceWriteAsync(claim, PreviewTimeActivities.Entity, ct);
        if (claimedAt is null) return;
        await CompleteNamedCreateAsync(claim with { ClaimedAt = claimedAt.Value },
            () => gateway.CreateTimeActivityAsync(claim.RealmId, activity, ct), ct);
    }

    private async Task RunClassificationAsync(ClaimedInvoice claim, ClassificationEntity entity, PreparedClassification entry, CancellationToken ct)
    {
        var gateway = classifications ?? throw new InvalidOperationException("Classification gateway is unavailable");
        IReadOnlyList<ClassificationRecord> current;
        try
        {
            current = await gateway.ReadClassificationsAsync(claim.RealmId, entity, [entry], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_READ_FAILED",
                "Could not recheck the classification in QuickBooks. No create was attempted.", ct);
            return;
        }
        var parent = entry.ParentId is { } parentId ? current.FirstOrDefault(x => x.Id == parentId) : null;
        var (qualifiedName, parentIssue) = PreviewClassifications.CheckParent(entry, parent);
        if (parentIssue is not null || qualifiedName != entry.QualifiedName)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "PARENT_PREVIEW_STALE",
                "The parent classification changed. Create a new preview.", ct);
            return;
        }
        if (current.Any(x => string.IsNullOrEmpty(x.QualifiedName)
            ? x.ParentId == entry.ParentId && x.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)
            : x.QualifiedName.Equals(qualifiedName, StringComparison.OrdinalIgnoreCase)))
        {
            var issue = PreviewClassifications.DuplicateInQbo(entry);
            await store.CompleteAttemptAsync(claim, "Failed", null, issue.Code, issue.Message, ct);
            return;
        }
        var claimedAt = await store.TryBeginReferenceWriteAsync(claim, entity.ToString(), ct);
        if (claimedAt is null) return;
        await CompleteNamedCreateAsync(claim with { ClaimedAt = claimedAt.Value },
            () => gateway.CreateClassificationAsync(claim.RealmId, entity, entry, ct), ct);
    }

    private async Task RunNamedAsync(ClaimedInvoice claim, Func<Task<bool>>? conflictCheck, Func<Task<string>> create,
        string duplicateCode, string duplicateMessage, CancellationToken ct, bool beginGuardedPaymentWrite = false, bool duplicateIsDefinitive = false)
    {
        bool duplicate;
        try { duplicate = conflictCheck is not null && await conflictCheck(); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_READ_FAILED",
                "Could not check for duplicates in QBO. No create was attempted.", ct);
            return;
        }
        if (duplicate)
        {
            await store.CompleteAttemptAsync(claim, duplicateIsDefinitive ? "Failed" : "NeedsReview", null, duplicateCode,
                duplicateMessage, ct);
            return;
        }

        if (beginGuardedPaymentWrite)
        {
            var claimedAt = await store.TryBeginGuardedPaymentWriteAsync(claim, ct);
            if (claimedAt is null) return;
            claim = claim with { ClaimedAt = claimedAt.Value };
        }

        await CompleteNamedCreateAsync(claim, create, ct);
    }

    private async Task CompleteNamedCreateAsync(ClaimedInvoice claim, Func<Task<string>> create, CancellationToken ct)
    {
        string id;
        try { id = await create(); }
        catch (QboRejectedException ex)
        {
            await store.CompleteAttemptAsync(claim, "Failed", null, "QBO_REJECTED", ex.Message, ct);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await store.CompleteAttemptAsync(claim, "NeedsReview", (ex as QboUnconfirmedCreateException)?.QboId, "QBO_WRITE_UNCERTAIN",
                "The create outcome is uncertain. Check QBO before retrying.", ct);
            return;
        }
        await store.CompleteAttemptAsync(claim, "Succeeded", id, null, null, ct);
    }

    public async Task RetryCatalogAsync(string operatorId, string realmId, Guid jobId, string name, CatalogEntity entity, CancellationToken ct)
    {
        var job = await store.GetJobAsync(operatorId, realmId, jobId, ct);
        if (job?.Entity != entity.ToString()) throw new KeyNotFoundException("Catalog job not found");
        var entry = (JsonSerializer.Deserialize<PreparedCatalogEntry[]>(job.PayloadJson) ?? [])
            .SingleOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException("Catalog record not found");
        var attempt = await store.GetAttemptAsync(operatorId, realmId, jobId, entry.Name, ct)
            ?? throw new KeyNotFoundException("Import attempt not found");
        if (attempt.State != "NeedsReview") throw new InvalidOperationException("Only records needing review can be retried");
        var gateway = catalog ?? throw new InvalidOperationException("Catalog gateway is unavailable");
        if ((await gateway.FindExistingAsync(realmId, entity, [entry.Identity], ct)).Count > 0)
            throw new InvalidOperationException("The name or account number is already used in QBO");
        if (!await store.TryRetryAsync(operatorId, realmId, jobId, attempt.Id, ct))
            throw new InvalidOperationException("Retry was already claimed");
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

public sealed class QboUnconfirmedCreateException(string qboId, string message) : Exception(message)
{
    public string QboId { get; } = qboId;
}

public sealed class QboRejectedException(string message, Exception inner) : Exception(message, inner);
