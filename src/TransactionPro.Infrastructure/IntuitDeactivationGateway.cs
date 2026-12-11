using Intuit.Ipp.Core;
using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IBulkDeactivationGateway
{
    private static readonly HashSet<string> ProtectedAccountTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "AccountsReceivable", "AccountsPayable", "OpeningBalanceEquity", "UndepositedFunds", "RetainedEarnings",
        "Inventory", "SalesTaxPayable", "CashReceiptIncome", "CashExpenditureExpense", "ExchangeGainOrLoss"
    };

    Task<IReadOnlyList<DeactivationRecord>> IBulkDeactivationGateway.ReadAsync(string realmId, BulkEntity entity,
        string[] ids, CancellationToken ct) => ReadDeactivationsAsync(realmId, entity, ids, ct);

    private async Task<IReadOnlyList<DeactivationRecord>> ReadDeactivationsAsync(string realmId, BulkEntity entity,
        string[] ids, CancellationToken ct)
    {
        if (!BulkAction.TryValidateIds(ids)) throw new ArgumentException("Invalid QuickBooks record IDs", nameof(ids));
        var context = await Context(realmId, ct);
        var filter = $"where Id IN ({IdList(ids)}) and Active IN (true, false)";
        var records = entity switch
        {
            BulkEntity.Customer => (await ReadCatalogAsync<Customer>(context, "Customer", filter, ct)).Select(x =>
                new DeactivationRecord(x.Id, x.SyncToken, x.DisplayName, ActiveFlag(x.Active, x.ActiveSpecified),
                    Balance: x.BalanceSpecified ? x.Balance : null, Currency: x.CurrencyRef?.Value, BalanceRequired: true,
                    ProtectionCode: x.IsProject ? "customer_project" : x.BalanceWithJobsSpecified && x.BalanceWithJobs != 0m ? "nonzero_balance" : null)).ToArray(),
            BulkEntity.Vendor => (await ReadCatalogAsync<Vendor>(context, "Vendor", filter, ct)).Select(x =>
                new DeactivationRecord(x.Id, x.SyncToken, x.DisplayName, ActiveFlag(x.Active, x.ActiveSpecified),
                    Balance: x.BalanceSpecified ? x.Balance : null, Currency: x.CurrencyRef?.Value, BalanceRequired: true)).ToArray(),
            BulkEntity.Item => (await ReadCatalogAsync<Item>(context, "Item", filter, ct)).Select(x =>
                new DeactivationRecord(x.Id, x.SyncToken, x.Name, ActiveFlag(x.Active, x.ActiveSpecified),
                    Type: x.TypeSpecified ? x.Type.ToString() : null, QuantityOnHand: x.QtyOnHandSpecified ? x.QtyOnHand : null,
                    ProtectionCode: !x.TypeSpecified ? "incomplete_record" : x.Type.ToString() == "Category" ? "item_category" : null)).ToArray(),
            BulkEntity.Account => (await ReadCatalogAsync<Account>(context, "Account", filter, ct)).Select(MapDeactivationAccount).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
        var candidates = records.Where(x => BulkDeactivation.EligibilityIssue(x) is null).Select(x => x.Id)
            .ToHashSet(StringComparer.Ordinal);
        if (candidates.Count == 0 || entity == BulkEntity.Vendor) return records;

        var parents = await FindParentIdsAsync(context, entity, candidates, ct);
        foreach (var parent in parents) candidates.Remove(parent);
        var assigned = entity == BulkEntity.Account && candidates.Count > 0
            ? await GetAccountsUsedByItemsAsync(context, candidates, ct) : [];
        return records.Select(x => parents.Contains(x.Id) ? x with { ProtectionCode = "has_child_records" }
            : assigned.Contains(x.Id) ? x with { ProtectionCode = "used_by_active_item" } : x).ToArray();
    }

    private static async Task<HashSet<string>> FindParentIdsAsync(ServiceContext context, BulkEntity entity,
        HashSet<string> candidates, CancellationToken ct)
    {
        const string all = "where Active IN (true, false)";
        // ParentRef is queryable for Accounts. Customer and Item hierarchies require a paged read.
        var parentIds = entity switch
        {
            BulkEntity.Customer => (await ReadCatalogAsync<Customer>(context, "Customer", all, ct)).Select(x => x.ParentRef?.Value),
            BulkEntity.Item => (await ReadCatalogAsync<Item>(context, "Item", all, ct)).Select(x => x.ParentRef?.Value),
            BulkEntity.Account => (await ReadCatalogAsync<Account>(context, "Account", $"{all} and ParentRef IN ({IdList(candidates)})", ct))
                .Select(x => x.ParentRef?.Value),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
        return parentIds.OfType<string>().Where(candidates.Contains).ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<HashSet<string>> GetAccountsUsedByItemsAsync(ServiceContext context, HashSet<string> ids, CancellationToken ct) =>
        (await ReadCatalogAsync<Item>(context, "Item", "where Active = true", ct))
            .SelectMany(x => new[] { x.IncomeAccountRef?.Value, x.ExpenseAccountRef?.Value, x.AssetAccountRef?.Value })
            .OfType<string>().Where(ids.Contains).ToHashSet(StringComparer.Ordinal);

    private static DeactivationRecord MapDeactivationAccount(Account account)
    {
        var type = account.AccountTypeSpecified ? account.AccountType.ToString() : null;
        var profitAndLoss = type is "Income" or "OtherIncome" or "CostofGoodsSold" or "Expense" or "OtherExpense";
        // A balance-sheet account must explicitly report zero before it can be processed.
        return new(account.Id, account.SyncToken, account.FullyQualifiedName ?? account.Name,
            ActiveFlag(account.Active, account.ActiveSpecified), type,
            Balance: account.CurrentBalanceSpecified ? account.CurrentBalance : null, Currency: account.CurrencyRef?.Value,
            BalanceRequired: !profitAndLoss, ProtectionCode: type is null ? "incomplete_record"
                : ProtectedAccountTypes.Contains(type) || (account.AccountSubType is { } subType && ProtectedAccountTypes.Contains(subType))
                    ? "protected_account" : null);
    }

    private static bool? ActiveFlag(bool active, bool specified) => specified ? active : null;
    private static string IdList(IEnumerable<string> ids) => string.Join(", ", ids.Select(id => $"'{id}'"));

    public Task DeactivateAsync(string realmId, BulkEntity entity, string id, string syncToken, CancellationToken ct) =>
        SetActiveAsync(realmId, entity, id, syncToken, false, ct);

    private async Task SetActiveAsync(string realmId, BulkEntity entity, string id, string syncToken, bool requestedActive, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var service = new DataService(context);
        var update = CreateActiveUpdate(entity, id, syncToken, requestedActive);
        var action = requestedActive ? "reactivation" : "deactivation";
        try
        {
            var (returnedId, active) = await Task.Run(() => update switch
            {
                Customer row => Result(service.Update(row), x => ActiveFlag(x.Active, x.ActiveSpecified)),
                Vendor row => Result(service.Update(row), x => ActiveFlag(x.Active, x.ActiveSpecified)),
                Item row => Result(service.Update(row), x => ActiveFlag(x.Active, x.ActiveSpecified)),
                Account row => Result(service.Update(row), x => ActiveFlag(x.Active, x.ActiveSpecified)),
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);
            if (returnedId != id || active != requestedActive) throw new InvalidOperationException($"QuickBooks did not confirm {action}");
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        { throw new QboRejectedException($"QuickBooks rejected the {action}", ex); }

        static (string?, bool?) Result<T>(T? row, Func<T, bool?> active) where T : IntuitEntity =>
            row is null ? (null, null) : (row.Id, active(row));
    }

    private static IntuitEntity CreateActiveUpdate(BulkEntity entity, string id, string syncToken, bool active)
    {
        IntuitEntity row = entity switch
        {
            BulkEntity.Customer => new Customer { Active = active, ActiveSpecified = true },
            BulkEntity.Vendor => new Vendor { Active = active, ActiveSpecified = true },
            BulkEntity.Item => new Item { Active = active, ActiveSpecified = true },
            BulkEntity.Account => new Account { Active = active, ActiveSpecified = true },
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
        row.Id = id;
        row.SyncToken = syncToken;
        row.sparse = true;
        row.sparseSpecified = true;
        return row;
    }
}
