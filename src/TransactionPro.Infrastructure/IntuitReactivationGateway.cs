using Intuit.Ipp.Core;
using Intuit.Ipp.Data;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IBulkReactivationGateway
{
    Task<IReadOnlyList<ReactivationRecord>> IBulkReactivationGateway.ReadAsync(string realmId, BulkEntity entity,
        string[] ids, CancellationToken ct) => ReadReactivationsAsync(realmId, entity, ids, ct);

    private async Task<IReadOnlyList<ReactivationRecord>> ReadReactivationsAsync(string realmId, BulkEntity entity,
        string[] ids, CancellationToken ct)
    {
        if (!BulkAction.TryValidateIds(ids)) throw new ArgumentException("Invalid QuickBooks record IDs", nameof(ids));
        var context = await Context(realmId, ct);
        var filter = $"where Id IN ({IdList(ids)}) and Active IN (true, false)";
        var candidates = entity switch
        {
            BulkEntity.Customer => (await ReadCatalogAsync<Customer>(context, "Customer", filter, ct)).Select(x =>
                new ReactivationCandidate(new(x.Id, x.SyncToken, x.DisplayName, ActiveFlag(x.Active, x.ActiveSpecified),
                    Balance: x.BalanceSpecified ? x.Balance : null, Currency: x.CurrencyRef?.Value,
                    ProtectionCode: x.IsProject ? "customer_project" : MissingParent(x.Job, x.ParentRef)), x.ParentRef?.Value, [])).ToArray(),
            BulkEntity.Vendor => (await ReadCatalogAsync<Vendor>(context, "Vendor", filter, ct)).Select(x =>
                new ReactivationCandidate(new(x.Id, x.SyncToken, x.DisplayName, ActiveFlag(x.Active, x.ActiveSpecified),
                    Balance: x.BalanceSpecified ? x.Balance : null, Currency: x.CurrencyRef?.Value), null, [])).ToArray(),
            BulkEntity.Item => (await ReadCatalogAsync<Item>(context, "Item", filter, ct)).Select(MapReactivationItem).ToArray(),
            BulkEntity.Account => (await ReadCatalogAsync<Account>(context, "Account", filter, ct)).Select(x =>
                new ReactivationCandidate(new(x.Id, x.SyncToken, x.FullyQualifiedName ?? x.Name, ActiveFlag(x.Active, x.ActiveSpecified),
                    Type: x.AccountTypeSpecified ? x.AccountType.ToString() : null,
                    Balance: x.CurrentBalanceSpecified ? x.CurrentBalance : null, Currency: x.CurrencyRef?.Value,
                    ProtectionCode: MissingParent(x.SubAccount, x.ParentRef)), x.ParentRef?.Value, [])).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };

        var eligible = candidates.Where(x => BulkReactivation.EligibilityIssue(x.Record) is null).ToArray();
        var activeParents = await ReadActiveDependenciesAsync(context, entity, eligible.Select(x => x.ParentId).OfType<string>(), ct);
        var activeAccounts = await ReadActiveDependenciesAsync(context, BulkEntity.Account, eligible.SelectMany(x => x.AccountIds), ct);
        return candidates.Select(x =>
        {
            if (BulkReactivation.EligibilityIssue(x.Record) is not null) return x.Record;
            if (x.ParentId is string parent && !string.IsNullOrWhiteSpace(parent) && !activeParents.Contains(parent))
                return x.Record with { ProtectionCode = "inactive_or_missing_parent" };
            return x.AccountIds.Any(id => !activeAccounts.Contains(id))
                ? x.Record with { ProtectionCode = "inactive_or_missing_item_account" } : x.Record;
        }).ToArray();
    }

    private static ReactivationCandidate MapReactivationItem(Item row)
    {
        var type = row.TypeSpecified ? row.Type.ToString() : null;
        var accounts = new[] { row.IncomeAccountRef?.Value, row.ExpenseAccountRef?.Value, row.AssetAccountRef?.Value };
        var protection = type switch
        {
            null => "incomplete_record",
            "Category" => "item_category",
            "Inventory" when accounts.Any(string.IsNullOrWhiteSpace) => "item_accounts_unavailable",
            _ => MissingParent(row.SubItem, row.ParentRef)
        };
        return new(new(row.Id, row.SyncToken, row.Name, ActiveFlag(row.Active, row.ActiveSpecified), type,
            QuantityOnHand: row.QtyOnHandSpecified ? row.QtyOnHand : null, ProtectionCode: protection),
            row.ParentRef?.Value, accounts.OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id)).ToArray());
    }

    private static string? MissingParent(bool isChild, ReferenceType? parent) =>
        isChild && string.IsNullOrWhiteSpace(parent?.Value) ? "parent_unavailable" : null;

    private static async Task<HashSet<string>> ReadActiveDependenciesAsync(ServiceContext context, BulkEntity entity,
        IEnumerable<string> ids, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in ids.Distinct(StringComparer.Ordinal).Where(id => id.Length is > 0 and <= 32 && id.All(char.IsAsciiDigit)).Chunk(BulkAction.Limit))
        {
            var filter = $"where Id IN ({IdList(chunk)}) and Active = true";
            var active = entity switch
            {
                BulkEntity.Customer => (await ReadCatalogAsync<Customer>(context, "Customer", filter, ct)).Where(x => x.ActiveSpecified && x.Active).Select(x => x.Id),
                BulkEntity.Item => (await ReadCatalogAsync<Item>(context, "Item", filter, ct)).Where(x => x.ActiveSpecified && x.Active).Select(x => x.Id),
                BulkEntity.Account => (await ReadCatalogAsync<Account>(context, "Account", filter, ct)).Where(x => x.ActiveSpecified && x.Active).Select(x => x.Id),
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            };
            found.UnionWith(active);
        }
        return found;
    }

    public Task ReactivateAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct) =>
        SetActiveAsync(realmId, entity, id, syncToken, true, ct);

    private sealed record ReactivationCandidate(ReactivationRecord Record, string? ParentId, string[] AccountIds);
}
