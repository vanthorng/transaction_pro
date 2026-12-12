using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IBulkUpdateGateway
{
    async Task<IReadOnlyList<UpdateTransaction>> IBulkUpdateGateway.ReadAsync(string realmId, BulkEntity entity,
        string[] ids, CancellationToken ct)
    {
        if (!BulkAction.TryValidateIds(ids)) throw new ArgumentException("Invalid QuickBooks transaction IDs", nameof(ids));
        var context = await Context(realmId, ct);
        var filter = $"where Id IN ({IdList(ids)})";
        return entity switch
        {
            BulkEntity.Invoice => (await ReadCatalogAsync<Invoice>(context, "Invoice", filter, ct)).Select(MapUpdate).ToArray(),
            BulkEntity.Bill => (await ReadCatalogAsync<Bill>(context, "Bill", filter, ct)).Select(MapUpdate).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
    }

    async Task IBulkUpdateGateway.UpdateAsync(string realmId, BulkEntity entity, string id, string syncToken,
        BulkUpdateChanges changes, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var service = new DataService(context);
        var dueDate = changes.DueDate?.After?.ToDateTime(TimeOnly.MinValue);
        var note = changes.PrivateNote?.After;
        var patch = entity switch
        {
            BulkEntity.Invoice => (Transaction)new Invoice { DueDate = dueDate.GetValueOrDefault(), DueDateSpecified = dueDate.HasValue },
            BulkEntity.Bill => new Bill { DueDate = dueDate.GetValueOrDefault(), DueDateSpecified = dueDate.HasValue },
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
        patch.Id = id;
        patch.SyncToken = syncToken;
        patch.PrivateNote = note;
        patch.sparse = true;
        patch.sparseSpecified = true;
        try
        {
            var result = await Task.Run(() => patch switch
            {
                Invoice invoice => service.Update(invoice) is { } updated ? MapUpdate(updated) : null,
                Bill bill => service.Update(bill) is { } updated ? MapUpdate(updated) : null,
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);
            if (result?.Id != id || (changes.DueDate is { } due && result.DueDate != due.After) ||
                (changes.PrivateNote is { } memo && result.PrivateNote != memo.After))
                throw new InvalidOperationException("QuickBooks did not confirm the requested changes");
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the update", ex);
        }
    }

    private static UpdateTransaction MapUpdate(Invoice row) =>
        MapUpdate(row, row.DocNumber, row.CustomerRef, row.DueDateSpecified ? row.DueDate : null);

    private static UpdateTransaction MapUpdate(Bill row) =>
        MapUpdate(row, row.DocNumber, row.VendorRef, row.DueDateSpecified ? row.DueDate : null);

    private static UpdateTransaction MapUpdate(Transaction row, string? number, ReferenceType? payee, DateTime? dueDate) =>
        new(row.Id, row.SyncToken, number, row.TxnDateSpecified ? DateOnly.FromDateTime(row.TxnDate) : null,
            payee?.name ?? payee?.Value, dueDate is { } date ? DateOnly.FromDateTime(date) : null, row.PrivateNote);
}
