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

    private static async Task<IReadOnlyList<DeleteTransaction>> ReadSalesReceiptsForDeleteAsync(
        ServiceContext context, string filter, CancellationToken ct)
    {
        var rows = await Task.Run(() => new QueryService<SalesReceipt>(context)
            .ExecuteIdsQuery($"select * from SalesReceipt where Id IN ({filter}) maxresults {BulkAction.Limit}")
            .Select(MapSalesReceiptForDelete).ToArray(), ct);
        var candidates = rows.Where(x => BulkDelete.EligibilityIssue(BulkEntity.SalesReceipt, x) is null)
            .Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        if (candidates.Count == 0) return rows;

        // The bank deposit can hold the link even when the receipt itself has no LinkedTxn.
        var deposited = await FindDepositedReceiptsAsync(context, candidates, ct);
        return rows.Select(row => deposited.Contains(row.Id) ? row with { ProtectionCode = "linked_deposit" } : row).ToArray();
    }

    private static async Task<HashSet<string>> FindDepositedReceiptsAsync(ServiceContext context,
        HashSet<string> candidates, CancellationToken ct)
    {
        const int pageSize = 1_000;
        const int limit = 50_000;
        var deposited = new HashSet<string>(StringComparer.Ordinal);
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
                    if ((string.IsNullOrEmpty(link.TxnType) || link.TxnType.Equals("SalesReceipt", StringComparison.OrdinalIgnoreCase)) &&
                        link.TxnId is { } id && candidates.Contains(id))
                        deposited.Add(id);
                }
            }
            if (deposited.Count == candidates.Count || page.Count < count) return deposited;
        }
        throw new InvalidDataException("The QuickBooks deposit lookup exceeds the validation limit.");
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
