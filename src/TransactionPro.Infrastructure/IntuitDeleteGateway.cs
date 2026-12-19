using Intuit.Ipp.Core;
using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using Intuit.Ipp.QueryFilter;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IBulkDeleteGateway
{
    public async Task<IReadOnlyList<DeleteTransaction>> ReadAsync(string realmId, BulkEntity entity, string[] ids, CancellationToken ct)
    {
        if (!BulkAction.TryValidateIds(ids)) throw new ArgumentException("Invalid QuickBooks transaction IDs", nameof(ids));
        var context = await Context(realmId, ct);
        var filter = IdList(ids);
        return entity switch
        {
            BulkEntity.Invoice => await Task.Run(() => new QueryService<Invoice>(context)
                .ExecuteIdsQuery($"select * from Invoice where Id IN ({filter}) maxresults {BulkAction.Limit}")
                .Select(x => Map(x, x.DocNumber, x.CustomerRef, x.TotalAmtSpecified ? x.TotalAmt : null,
                    x.BalanceSpecified ? x.Balance : null)).ToArray(), ct),
            BulkEntity.Bill => await Task.Run(() => new QueryService<Bill>(context)
                .ExecuteIdsQuery($"select * from Bill where Id IN ({filter}) maxresults {BulkAction.Limit}")
                .Select(x => Map(x, x.DocNumber, x.VendorRef, x.TotalAmtSpecified ? x.TotalAmt : null,
                    x.BalanceSpecified ? x.Balance : null)).ToArray(), ct),
            BulkEntity.SalesReceipt => await ReadSalesReceiptsForDeleteAsync(context, filter, ct),
            BulkEntity.Payment => await ReadPaymentsForDeleteAsync(context, filter, ct),
            BulkEntity.RefundReceipt => await ReadDepositableForDeleteAsync<RefundReceipt>(
                context, entity, filter, MapRefundReceiptForDelete, ct),
            BulkEntity.Transfer => await ReadDepositableForDeleteAsync<Transfer>(
                context, entity, filter, MapTransferForDelete, ct),
            BulkEntity.VendorCredit => await Task.Run(() => new QueryService<VendorCredit>(context)
                .ExecuteIdsQuery($"select * from VendorCredit where Id IN ({filter}) maxresults {BulkAction.Limit}")
                .Select(MapVendorCreditForDelete).ToArray(), ct),
            BulkEntity.BillPayment => await Task.Run(() => new QueryService<BillPayment>(context)
                .ExecuteIdsQuery($"select * from BillPayment where Id IN ({filter}) maxresults {BulkAction.Limit}")
                .Select(MapBillPaymentForDelete).ToArray(), ct),
            BulkEntity.CreditMemo => await Task.Run(() => new QueryService<CreditMemo>(context)
                .ExecuteIdsQuery($"select * from CreditMemo where Id IN ({filter}) maxresults {BulkAction.Limit}")
                .Select(MapCreditMemoForDelete).ToArray(), ct),
            BulkEntity.Estimate => await Task.Run(() => new QueryService<Estimate>(context)
                .ExecuteIdsQuery($"select * from Estimate where Id IN ({filter}) maxresults {BulkAction.Limit}")
                .Select(x => Map(x, x.DocNumber, x.CustomerRef, x.TotalAmtSpecified ? x.TotalAmt : null, null) with
                {
                    TransactionStatus = x.TxnStatus
                }).ToArray(), ct),
            BulkEntity.PurchaseOrder => await Task.Run(() => new QueryService<PurchaseOrder>(context)
                .ExecuteIdsQuery($"select * from PurchaseOrder where Id IN ({filter}) maxresults {BulkAction.Limit}")
                .Select(x => Map(x, x.DocNumber, x.VendorRef, x.TotalAmtSpecified ? x.TotalAmt : null, null) with
                {
                    TransactionStatus = x.POStatusSpecified ? x.POStatus.ToString() : null
                }).ToArray(), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
    }

    public async Task DeleteAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var service = new DataService(context);
        try
        {
            var result = await Task.Run<IntuitEntity?>(() => entity switch
            {
                BulkEntity.Invoice => service.Delete(new Invoice { Id = id, SyncToken = syncToken }),
                BulkEntity.Bill => service.Delete(new Bill { Id = id, SyncToken = syncToken }),
                BulkEntity.SalesReceipt => service.Delete(new SalesReceipt { Id = id, SyncToken = syncToken }),
                BulkEntity.CreditMemo => service.Delete(new CreditMemo { Id = id, SyncToken = syncToken }),
                BulkEntity.Estimate => service.Delete(new Estimate { Id = id, SyncToken = syncToken }),
                BulkEntity.PurchaseOrder => service.Delete(new PurchaseOrder { Id = id, SyncToken = syncToken }),
                BulkEntity.Payment => service.Delete(new Payment { Id = id, SyncToken = syncToken }),
                BulkEntity.BillPayment => service.Delete(new BillPayment { Id = id, SyncToken = syncToken }),
                BulkEntity.RefundReceipt => service.Delete(new RefundReceipt { Id = id, SyncToken = syncToken }),
                BulkEntity.VendorCredit => service.Delete(new VendorCredit { Id = id, SyncToken = syncToken }),
                // Transfers require the complete record, with the same version that was previewed.
                BulkEntity.Transfer => service.Delete(ValidateTransferForDelete(
                    service.FindById(new Transfer { Id = id }), id, syncToken)),
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);
            if (result?.Id != id || result.status != EntityStatusEnum.Deleted)
                throw new InvalidOperationException("QuickBooks did not confirm deletion");
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the deletion", ex);
        }
    }

    internal static Transfer ValidateTransferForDelete(Transfer? transfer, string id, string syncToken)
    {
        if (transfer is null || transfer.Id != id || transfer.SyncToken != syncToken ||
            BulkDelete.EligibilityIssue(BulkEntity.Transfer, MapTransferForDelete(transfer)) is not null)
            throw new QboRejectedException("The transfer changed or is no longer eligible for deletion.",
                new InvalidOperationException("Transfer no longer matches the approved version."));
        return transfer;
    }

    private static async Task<IReadOnlyList<DeleteTransaction>> ReadDepositableForDeleteAsync<T>(
        ServiceContext context, BulkEntity entity, string filter, Func<T, DeleteTransaction> map, CancellationToken ct) where T : IEntity
    {
        var rows = await Task.Run(() => new QueryService<T>(context)
            .ExecuteIdsQuery($"select * from {entity} where Id IN ({filter}) maxresults {BulkAction.Limit}")
            .Select(map).ToArray(), ct);
        return await MarkDepositedAsync(context, entity, rows, ct);
    }

    private static async Task<IReadOnlyList<DeleteTransaction>> ReadSalesReceiptsForDeleteAsync(
        ServiceContext context, string filter, CancellationToken ct)
    {
        var rows = await Task.Run(() => new QueryService<SalesReceipt>(context)
            .ExecuteIdsQuery($"select * from SalesReceipt where Id IN ({filter}) maxresults {BulkAction.Limit}")
            .Select(MapSalesReceiptForDelete).ToArray(), ct);
        return await MarkDepositedAsync(context, BulkEntity.SalesReceipt, rows, ct);
    }

    private static async Task<IReadOnlyList<DeleteTransaction>> ReadPaymentsForDeleteAsync(
        ServiceContext context, string filter, CancellationToken ct)
    {
        var rows = await Task.Run(() => new QueryService<Payment>(context)
            .ExecuteIdsQuery($"select * from Payment where Id IN ({filter}) maxresults {BulkAction.Limit}")
            .Select(MapPaymentForDelete).ToArray(), ct);
        return await MarkDepositedAsync(context, BulkEntity.Payment, rows, ct);
    }

    private static async Task<IReadOnlyList<DeleteTransaction>> MarkDepositedAsync(ServiceContext context,
        BulkEntity entity, IReadOnlyList<DeleteTransaction> rows, CancellationToken ct)
    {
        var candidates = rows.Where(x => BulkDelete.EligibilityIssue(entity, x) is null)
            .Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        if (candidates.Count == 0) return rows;

        // A bank deposit can hold the link even when the payment or receipt does not report it.
        var transactionType = entity.ToString();
        var deposited = await FindDepositedTransactionsAsync(context, candidates.Select(id => (transactionType, id)).ToHashSet(), ct);
        return rows.Select(row => deposited.Contains((transactionType, row.Id)) ? row with { ProtectionCode = "linked_deposit" } : row).ToArray();
    }

    private static async Task<HashSet<(string Type, string Id)>> FindDepositedTransactionsAsync(ServiceContext context,
        HashSet<(string Type, string Id)> candidates, CancellationToken ct)
    {
        const int pageSize = 1_000;
        const int limit = 50_000;
        var deposited = new HashSet<(string Type, string Id)>();
        if (candidates.Count == 0) return deposited;
        var byId = candidates.ToLookup(x => x.Id, StringComparer.Ordinal);
        var service = new QueryService<Deposit>(context);
        for (var start = 1; start <= limit + 1; start += pageSize)
        {
            var count = start <= limit ? pageSize : 1;
            var query = FormattableString.Invariant($"select * from Deposit startposition {start} maxresults {count}");
            var page = await Task.Run(() => service.ExecuteIdsQuery(query), ct);
            foreach (var deposit in page)
            {
                foreach (var link in (deposit.LinkedTxn ?? []).Concat(LineLinks(deposit.Line)))
                {
                    if (link.TxnId is not { } id) continue;
                    foreach (var candidate in byId[id])
                        if (string.IsNullOrEmpty(link.TxnType) || link.TxnType.Equals(candidate.Type, StringComparison.OrdinalIgnoreCase))
                            deposited.Add(candidate);
                }
            }
            if (deposited.Count == candidates.Count || page.Count < count) return deposited;
        }
        throw new InvalidDataException("The QuickBooks deposit lookup exceeds the validation limit.");
    }

    internal static DeleteTransaction MapPaymentForDelete(Payment row)
    {
        decimal? total = row.TotalAmtSpecified ? row.TotalAmt : null;
        decimal? unapplied = row.UnappliedAmtSpecified ? row.UnappliedAmt : null;
        var applications = ReadApplications(row, "Invoice", total, unapplied);
        return Map(row, row.PaymentRefNum, row.CustomerRef, total, unapplied) with
        {
            HasLinks = false,
            ProtectionCode = IsMerchantPayment(row) ? "processed_payment" : PaymentProtection(row, applications),
            DepositAccountId = row.DepositToAccountRef?.Value,
            TransactionStatus = row.TxnStatus,
            Applications = applications
        };
    }

    internal static DeleteTransaction MapBillPaymentForDelete(BillPayment row)
    {
        decimal? total = row.TotalAmtSpecified ? row.TotalAmt : null;
        var applications = ReadApplications(row, "Bill", total, 0m);
        var check = row.PayTypeSpecified && row.PayType == BillPaymentTypeEnum.Check &&
            row.AnyIntuitObject is BillPaymentCheck { BankAccountRef.Value.Length: > 0 };
        return Map(row, row.DocNumber, row.VendorRef, total, null) with
        {
            HasLinks = false,
            ProtectionCode = check && !IsIntuitPayment(row) ? PaymentProtection(row, applications) : "unsupported_bill_payment_method",
            TransactionStatus = row.TxnStatus,
            Applications = applications
        };
    }

    private static bool IsMerchantPayment(Payment row) =>
        row.ProcessPayment || IsIntuitPayment(row) || row.AnyIntuitObject is CreditCardPayment ||
        (row.PaymentTypeSpecified && row.PaymentType == PaymentTypeEnum.CreditCard);

    private static bool IsIntuitPayment(Transaction row) =>
        string.Equals(Convert.ToString(row.TxnSource), "IntuitPayment", StringComparison.OrdinalIgnoreCase);

    private static string? PaymentProtection(Transaction row, PaymentApplication[]? applications)
    {
        if (IsVoided(row)) return "voided_transaction";
        return applications is null ? "unsupported_payment_links" : null;
    }

    private static bool IsVoided(Transaction row) =>
        row.status == EntityStatusEnum.Voided || string.Equals(row.TxnStatus, "Voided", StringComparison.OrdinalIgnoreCase);

    internal static DeleteTransaction MapRefundReceiptForDelete(RefundReceipt row) =>
        Map(row, row.DocNumber ?? row.PaymentRefNum, row.CustomerRef, row.TotalAmtSpecified ? row.TotalAmt : null,
            row.BalanceSpecified ? row.Balance : null) with
        {
            ProtectionCode = IsProcessedRefund(row)
                ? "processed_refund" : IsVoided(row) ? "voided_transaction" : null,
            DepositAccountId = row.DepositToAccountRef?.Value
        };

    private static bool IsProcessedRefund(RefundReceipt row) =>
        IsIntuitPayment(row) || row.AnyIntuitObject is CreditCardPayment ||
        (row.PaymentTypeSpecified && row.PaymentType == PaymentTypeEnum.CreditCard);

    internal static DeleteTransaction MapVendorCreditForDelete(VendorCredit row) =>
        Map(row, row.DocNumber, row.VendorRef, row.TotalAmtSpecified ? row.TotalAmt : null,
            row.BalanceSpecified ? row.Balance : null) with
        {
            ProtectionCode = IsVoided(row) ? "voided_transaction" : null
        };

    internal static DeleteTransaction MapTransferForDelete(Transfer row) =>
        Map(row, row.DocNumber, null, row.AmountSpecified ? row.Amount : null, null) with
        {
            FromAccountId = row.FromAccountRef?.Value,
            ToAccountId = row.ToAccountRef?.Value,
            ProtectionCode = IsVoided(row) ? "voided_transaction" : null
        };

    private static PaymentApplication[]? ReadApplications(Transaction row, string documentType, decimal? total, decimal? unapplied)
    {
        if (total is null || unapplied < 0) return null;
        var applications = new List<PaymentApplication>();
        foreach (var line in row.Line ?? [])
        {
            if (line is not { AmountSpecified: true, Amount: > 0m, LinkedTxn: [{ TxnId: { Length: > 0 } id } link] } ||
                !string.Equals(link.TxnType, documentType, StringComparison.OrdinalIgnoreCase))
                return null;
            applications.Add(new(id, line.Amount));
        }

        if (applications.Sum(x => x.Amount) != total - (unapplied ?? 0m)) return null;
        if ((row.LinkedTxn ?? []).Any(link =>
            !string.Equals(link.TxnType, documentType, StringComparison.OrdinalIgnoreCase) ||
            !applications.Any(x => x.DocumentId == link.TxnId)))
            return null;
        return applications.OrderBy(x => x.DocumentId, StringComparer.Ordinal).ThenBy(x => x.Amount).ToArray();
    }

    private static DeleteTransaction MapSalesReceiptForDelete(SalesReceipt row) =>
        Map(row, row.DocNumber, row.CustomerRef, row.TotalAmtSpecified ? row.TotalAmt : null,
            row.BalanceSpecified ? row.Balance : null) with
        {
            ProtectionCode = row.AnyIntuitObject is CreditCardPayment || (row.PaymentTypeSpecified && row.PaymentType == PaymentTypeEnum.CreditCard)
                ? "card_payment" : null,
            DepositAccountId = row.DepositToAccountRef?.Value
        };

    private static DeleteTransaction MapCreditMemoForDelete(CreditMemo row) =>
        Map(row, row.DocNumber, row.CustomerRef, row.TotalAmtSpecified ? row.TotalAmt : null,
            row.BalanceSpecified ? row.Balance : row.RemainingCreditSpecified ? row.RemainingCredit : null) with
        {
            ProtectionCode = row.TotalAmtSpecified && row.RemainingCreditSpecified && row.RemainingCredit != row.TotalAmt
                ? "applied_payment_or_credit" : null
        };

    private static DeleteTransaction Map(Transaction row, string? docNumber, ReferenceType? payee, decimal? total, decimal? balance) =>
        new(row.Id, row.SyncToken, docNumber, row.TxnDateSpecified ? DateOnly.FromDateTime(row.TxnDate) : null,
            payee?.name ?? payee?.Value, total, balance, row.CurrencyRef?.Value,
            row.LinkedTxn is { Length: > 0 } || LineLinks(row.Line).Any());

    private static IEnumerable<LinkedTxn> LineLinks(Line[]? lines)
    {
        foreach (var line in lines ?? [])
        {
            foreach (var link in line.LinkedTxn ?? []) yield return link;
            if (line.AnyIntuitObject is GroupLineDetail group)
                foreach (var link in LineLinks(group.Line)) yield return link;
        }
    }
}
