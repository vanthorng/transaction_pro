using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IBulkUpdateGateway
{
    async Task<IReadOnlyList<UpdateRecord>> IBulkUpdateGateway.ReadAsync(string realmId, BulkEntity entity,
        string[] ids, CancellationToken ct)
    {
        if (!BulkAction.TryValidateIds(ids)) throw new ArgumentException("Invalid QuickBooks record IDs", nameof(ids));
        var context = await Context(realmId, ct);
        var filter = $"where Id IN ({IdList(ids)})";
        var listFilter = filter + " and Active IN (true, false)";
        return entity switch
        {
            BulkEntity.Invoice => (await ReadCatalogAsync<Invoice>(context, "Invoice", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.Bill => (await ReadCatalogAsync<Bill>(context, "Bill", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.SalesReceipt => (await ReadCatalogAsync<SalesReceipt>(context, "SalesReceipt", filter, ct)).Select(MapSalesUpdate).ToArray(),
            BulkEntity.CreditMemo => (await ReadCatalogAsync<CreditMemo>(context, "CreditMemo", filter, ct)).Select(MapSalesUpdate).ToArray(),
            BulkEntity.Estimate => (await ReadCatalogAsync<Estimate>(context, "Estimate", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.PurchaseOrder => (await ReadCatalogAsync<PurchaseOrder>(context, "PurchaseOrder", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.Payment => (await ReadCatalogAsync<Payment>(context, "Payment", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.BillPayment => (await ReadCatalogAsync<BillPayment>(context, "BillPayment", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.RefundReceipt => (await ReadCatalogAsync<RefundReceipt>(context, "RefundReceipt", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.VendorCredit => (await ReadCatalogAsync<VendorCredit>(context, "VendorCredit", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.Transfer => (await ReadCatalogAsync<Transfer>(context, "Transfer", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.Customer => (await ReadCatalogAsync<Customer>(context, "Customer", listFilter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.Vendor => (await ReadCatalogAsync<Vendor>(context, "Vendor", listFilter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.Item => (await ReadCatalogAsync<Item>(context, "Item", listFilter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.Account => (await ReadCatalogAsync<Account>(context, "Account", listFilter, ct)).Select(MapUpdate).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
    }

    async Task IBulkUpdateGateway.UpdateAsync(string realmId, BulkEntity entity, string id, string syncToken,
        BulkUpdateChanges changes, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var service = new DataService(context);
        try
        {
            var patch = entity == BulkEntity.VendorCredit
                ? await Task.Run(() => PrepareVendorCreditUpdate(service.FindById(new VendorCredit { Id = id }), id, syncToken, changes), ct)
                : CreateUpdatePatch(entity, id, syncToken, changes);
            var result = await Task.Run(() => patch switch
            {
                Invoice invoice => MapResult(service.Update(invoice), MapUpdate),
                Bill bill => MapResult(service.Update(bill), MapUpdate),
                SalesReceipt receipt => MapResult(service.Update(receipt), MapSalesUpdate),
                CreditMemo memo => MapResult(service.Update(memo), MapSalesUpdate),
                Estimate estimate => MapResult(service.Update(estimate), MapUpdate),
                PurchaseOrder order => MapResult(service.Update(order), MapUpdate),
                Payment payment => MapResult(service.Update(payment), MapUpdate),
                BillPayment payment => MapResult(service.Update(payment), MapUpdate),
                RefundReceipt refund => MapResult(service.Update(refund), MapUpdate),
                VendorCredit credit => MapResult(service.Update(credit), MapUpdate),
                Transfer transfer => MapResult(service.Update(transfer), MapUpdate),
                Customer customer => MapResult(service.Update(customer), MapUpdate),
                Vendor vendor => MapResult(service.Update(vendor), MapUpdate),
                Item item => MapResult(service.Update(item), MapUpdate),
                Account account => MapResult(service.Update(account), MapUpdate),
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);
            if (result is null || result.Id != id || !MatchesChanges(result, changes))
                throw new InvalidOperationException("QuickBooks did not confirm the requested changes");
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the update", ex);
        }
    }

    internal static IntuitEntity CreateUpdatePatch(BulkEntity entity, string id, string syncToken, BulkUpdateChanges changes)
    {
        var dueDate = changes.DueDate?.After?.ToDateTime(TimeOnly.MinValue);
        var expirationDate = changes.ExpirationDate?.After?.ToDateTime(TimeOnly.MinValue);
        IntuitEntity patch = entity switch
        {
            BulkEntity.Invoice => new Invoice { DueDate = dueDate.GetValueOrDefault(), DueDateSpecified = dueDate.HasValue, PrivateNote = changes.PrivateNote?.After },
            BulkEntity.Bill => new Bill { DueDate = dueDate.GetValueOrDefault(), DueDateSpecified = dueDate.HasValue, PrivateNote = changes.PrivateNote?.After },
            BulkEntity.SalesReceipt => ApplySalesMemos(new SalesReceipt(), changes),
            BulkEntity.CreditMemo => ApplySalesMemos(new CreditMemo(), changes),
            BulkEntity.Estimate => ApplySalesMemos(new Estimate
            {
                ExpirationDate = expirationDate.GetValueOrDefault(), ExpirationDateSpecified = expirationDate.HasValue
            }, changes),
            BulkEntity.PurchaseOrder => new PurchaseOrder { PrivateNote = changes.PrivateNote?.After },
            BulkEntity.Payment => new Payment { PrivateNote = changes.PrivateNote?.After },
            BulkEntity.BillPayment => new BillPayment { PrivateNote = changes.PrivateNote?.After },
            BulkEntity.RefundReceipt => ApplySalesMemos(new RefundReceipt(), changes),
            BulkEntity.Transfer => new Transfer { PrivateNote = changes.PrivateNote?.After },
            BulkEntity.Customer => new Customer(),
            BulkEntity.Vendor => new Vendor(),
            BulkEntity.Item => new Item { Sku = changes.Sku?.After, Description = changes.SalesDescription?.After },
            BulkEntity.Account => new Account { Description = changes.Description?.After },
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
        if (patch is NameBase contact)
        {
            if (changes.PrimaryEmail?.After is { } email) contact.PrimaryEmailAddr = new EmailAddress { Address = email };
            if (changes.PhoneNumber?.After is { } phone) contact.PrimaryPhone = new TelephoneNumber { FreeFormNumber = phone };
        }
        patch.Id = id;
        patch.SyncToken = syncToken;
        patch.sparse = true;
        patch.sparseSpecified = true;
        return patch;
    }

    internal static VendorCredit PrepareVendorCreditUpdate(VendorCredit? credit, string id, string syncToken, BulkUpdateChanges changes)
    {
        if (credit is null || credit.Id != id || credit.SyncToken != syncToken ||
            BulkUpdate.EligibilityIssue(BulkEntity.VendorCredit, MapUpdate(credit)) is not null ||
            changes.PrivateNote is not { After: { Length: > 0 } note } || credit.PrivateNote != changes.PrivateNote.Before)
            throw new QboRejectedException("The vendor credit changed or is no longer eligible for update.",
                new InvalidOperationException("Vendor credit no longer matches the approved preview."));
        credit.PrivateNote = note;
        credit.sparse = false;
        credit.sparseSpecified = true;
        return credit;
    }

    private static SalesTransaction ApplySalesMemos(SalesTransaction patch, BulkUpdateChanges changes)
    {
        patch.PrivateNote = changes.PrivateNote?.After;
        if (changes.CustomerMemo?.After is { } memo) patch.CustomerMemo = new MemoRef { Value = memo };
        return patch;
    }

    private static UpdateRecord MapSalesUpdate(SalesTransaction row) =>
        MapUpdate(row, row.DocNumber, row.CustomerRef, null) with
        {
            CustomerMemo = row.CustomerMemo?.Value,
            ProtectionCode = IsVoidedSalesDocument(row) ? "voided_transaction" : null
        };

    private static bool IsVoidedSalesDocument(SalesTransaction row) =>
        IsVoidedForUpdate(row, row.TotalAmtSpecified && row.TotalAmt == 0m);

    private static bool IsVoidedForUpdate(Transaction row, bool zeroTotal) =>
        row.status == EntityStatusEnum.Voided || string.Equals(row.TxnStatus, "Voided", StringComparison.OrdinalIgnoreCase) ||
        (zeroTotal && row.PrivateNote is { } note &&
         (note.Equals("Voided", StringComparison.OrdinalIgnoreCase) || note.StartsWith("Voided ", StringComparison.OrdinalIgnoreCase)));

    private static bool MatchesChanges(UpdateRecord returned, BulkUpdateChanges changes) =>
        Matches(changes.DueDate, returned.DueDate) && Matches(changes.PrivateNote, returned.PrivateNote) &&
        Matches(changes.ExpirationDate, returned.ExpirationDate) && Matches(changes.CustomerMemo, returned.CustomerMemo) &&
        Matches(changes.PrimaryEmail, returned.PrimaryEmail) && Matches(changes.PhoneNumber, returned.PhoneNumber) &&
        Matches(changes.Sku, returned.Sku) && Matches(changes.SalesDescription, returned.SalesDescription) &&
        Matches(changes.Description, returned.Description);

    private static bool Matches<T>(UpdateField<T>? change, T result) =>
        change is null || EqualityComparer<T>.Default.Equals(change.After, result);

    private static UpdateRecord? MapResult<T>(T? row, Func<T, UpdateRecord> map) where T : IntuitEntity =>
        row is null ? null : map(row);

    private static UpdateRecord MapUpdate(Invoice row) =>
        MapUpdate(row, row.DocNumber, row.CustomerRef, row.DueDateSpecified ? row.DueDate : null);

    private static UpdateRecord MapUpdate(Bill row) =>
        MapUpdate(row, row.DocNumber, row.VendorRef, row.DueDateSpecified ? row.DueDate : null);

    private static UpdateRecord MapUpdate(Estimate row)
    {
        var estimate = MapSalesUpdate(row);
        return estimate with
        {
            ExpirationDate = row.ExpirationDateSpecified ? DateOnly.FromDateTime(row.ExpirationDate) : null,
            ProtectionCode = estimate.ProtectionCode ?? (string.Equals(row.TxnStatus, "Converted", StringComparison.OrdinalIgnoreCase)
                ? "converted_estimate" : null)
        };
    }

    private static UpdateRecord MapUpdate(PurchaseOrder row) => MapUpdate(row, row.DocNumber, row.VendorRef, null);

    internal static UpdateRecord MapUpdate(Payment row) =>
        MapUpdate(row, row.PaymentRefNum, row.CustomerRef, null) with
        {
            ProtectionCode = PaymentUpdateProtection(row, row.TotalAmtSpecified && row.TotalAmt == 0m, IsMerchantPayment(row))
        };

    internal static UpdateRecord MapUpdate(BillPayment row) =>
        MapUpdate(row, row.DocNumber, row.VendorRef, null) with
        {
            ProtectionCode = PaymentUpdateProtection(row, row.TotalAmtSpecified && row.TotalAmt == 0m, IsIntuitPayment(row))
        };

    internal static UpdateRecord MapUpdate(RefundReceipt row)
    {
        var refund = MapSalesUpdate(row);
        return refund with
        {
            ProtectionCode = refund.ProtectionCode ?? (IsProcessedRefund(row) ? "processed_refund" : null)
        };
    }

    internal static UpdateRecord MapUpdate(VendorCredit row) =>
        MapUpdate(row, row.DocNumber, row.VendorRef, null) with
        {
            ProtectionCode = IsVoidedForUpdate(row, row.TotalAmtSpecified && row.TotalAmt == 0m) ? "voided_transaction"
                : row.sparse || row.VendorRef?.Value is not { Length: > 0 } || row.Line is not { Length: > 0 }
                    ? "incomplete_transaction"
                    : BulkDelete.EligibilityIssue(BulkEntity.VendorCredit, MapVendorCreditForDelete(row))
        };

    internal static UpdateRecord MapUpdate(Transfer row) =>
        MapUpdate(row, row.DocNumber, null, null) with
        {
            ProtectionCode = IsVoidedForUpdate(row, row.AmountSpecified && row.Amount == 0m) ? "voided_transaction" : null
        };

    private static string? PaymentUpdateProtection(Transaction row, bool zeroTotal, bool processed)
    {
        if (IsVoidedForUpdate(row, zeroTotal)) return "voided_transaction";
        return processed ? "processed_payment" : null;
    }

    private static UpdateRecord MapUpdate(Transaction row, string? number, ReferenceType? payee, DateTime? dueDate) =>
        new(row.Id, row.SyncToken, number, row.TxnDateSpecified ? DateOnly.FromDateTime(row.TxnDate) : null,
            payee?.name ?? payee?.Value, dueDate is { } date ? DateOnly.FromDateTime(date) : null, row.PrivateNote);

    private static UpdateRecord MapUpdate(Customer row) =>
        MapContactUpdate(row) with { ProtectionCode = row.IsProject ? "customer_project" : null };

    private static UpdateRecord MapUpdate(Vendor row) => MapContactUpdate(row);

    private static UpdateRecord MapContactUpdate(NameBase row) => new(row.Id, row.SyncToken)
    {
        Name = row.DisplayName,
        Active = ActiveFlag(row.Active, row.ActiveSpecified),
        PrimaryEmail = row.PrimaryEmailAddr?.Address,
        PhoneNumber = row.PrimaryPhone?.FreeFormNumber
    };

    private static UpdateRecord MapUpdate(Item row)
    {
        var type = row.TypeSpecified ? row.Type.ToString() : null;
        return new(row.Id, row.SyncToken)
        {
            Name = row.FullyQualifiedName ?? row.Name,
            Active = ActiveFlag(row.Active, row.ActiveSpecified),
            Type = type,
            Sku = row.Sku,
            SalesDescription = row.Description,
            ProtectionCode = type is null ? "incomplete_record" : type is "Category" or "Group" ? "unsupported_item_type" : null
        };
    }

    private static UpdateRecord MapUpdate(Account row) => new(row.Id, row.SyncToken)
    {
        Name = row.FullyQualifiedName ?? row.Name,
        Active = ActiveFlag(row.Active, row.ActiveSpecified),
        Type = row.AccountTypeSpecified ? row.AccountType.ToString() : null,
        Description = row.Description
    };
}
