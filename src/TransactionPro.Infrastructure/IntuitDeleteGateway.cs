using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using Intuit.Ipp.QueryFilter;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IBulkDeleteGateway
{
    public async Task<IReadOnlyList<DeleteTransaction>> ReadAsync(string realmId, DeleteEntity entity, string[] ids, CancellationToken ct)
    {
        if (!BulkDelete.TryValidateIds(ids)) throw new ArgumentException("Invalid QuickBooks transaction IDs", nameof(ids));
        var context = await Context(realmId, ct);
        var filter = string.Join(", ", ids.Select(id => $"'{id}'"));
        return entity switch
        {
            DeleteEntity.Invoice => await Task.Run(() => new QueryService<Invoice>(context)
                .ExecuteIdsQuery($"select * from Invoice where Id IN ({filter}) maxresults {BulkDelete.Limit}")
                .Select(x => Map(x, x.DocNumber, x.CustomerRef, x.TotalAmtSpecified ? x.TotalAmt : null,
                    x.BalanceSpecified ? x.Balance : null)).ToArray(), ct),
            DeleteEntity.Bill => await Task.Run(() => new QueryService<Bill>(context)
                .ExecuteIdsQuery($"select * from Bill where Id IN ({filter}) maxresults {BulkDelete.Limit}")
                .Select(x => Map(x, x.DocNumber, x.VendorRef, x.TotalAmtSpecified ? x.TotalAmt : null,
                    x.BalanceSpecified ? x.Balance : null)).ToArray(), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
    }

    public async Task DeleteAsync(string realmId, DeleteEntity entity, string id, string syncToken, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var service = new DataService(context);
        try
        {
            var result = await Task.Run<IntuitEntity?>(() => entity switch
            {
                DeleteEntity.Invoice => service.Delete(new Invoice { Id = id, SyncToken = syncToken }),
                DeleteEntity.Bill => service.Delete(new Bill { Id = id, SyncToken = syncToken }),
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

    private static DeleteTransaction Map(Transaction row, string? docNumber, ReferenceType? payee, decimal? total, decimal? balance) =>
        new(row.Id, row.SyncToken, docNumber, row.TxnDateSpecified ? DateOnly.FromDateTime(row.TxnDate) : null,
            payee?.name ?? payee?.Value, total, balance, row.CurrencyRef?.Value,
            row.LinkedTxn is { Length: > 0 } || row.Line?.Any(x => x.LinkedTxn is { Length: > 0 }) == true);
}
