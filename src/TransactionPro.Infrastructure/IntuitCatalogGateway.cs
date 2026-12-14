using System.Reflection;
using System.Xml.Serialization;
using Intuit.Ipp.Core;
using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using Intuit.Ipp.QueryFilter;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : ICatalogGateway
{
    private static readonly Dictionary<string, string> CatalogSubtypes = Enum.GetNames<AccountSubTypeEnum>()
        .ToDictionary(x => CatalogKey(x), x => typeof(AccountSubTypeEnum).GetField(x)!
            .GetCustomAttribute<XmlEnumAttribute>()?.Name ?? x, StringComparer.Ordinal);

    public string? NormalizeAccountSubtype(string value) => CatalogSubtypes.GetValueOrDefault(CatalogKey(value));

    private static string CatalogKey(string value) =>
        string.Concat(value.Where(character => !char.IsWhiteSpace(character) && character != '-')).ToUpperInvariant();

    public async Task<IReadOnlyList<CatalogAccount>> GetActiveAccountsAsync(string realmId, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        return (await ReadCatalogAsync<Account>(context, "Account", "where Active = true", ct))
            .Where(x => !string.IsNullOrWhiteSpace(x.Id))
            .Select(x => new CatalogAccount(x.Id, x.Name ?? "", x.FullyQualifiedName ?? x.Name ?? "",
                x.AccountType.ToString(), x.AccountSubType)).ToArray();
    }

    public async Task<bool> InventoryEnabledAsync(string realmId, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var preferences = await Task.Run(() => new QueryService<Preferences>(context)
            .ExecuteIdsQuery("select * from Preferences maxresults 1").FirstOrDefault(), ct);
        return preferences?.ProductAndServicesPrefs is { QuantityOnHand: true, QuantityWithPriceAndRate: true };
    }

    public async Task<IReadOnlyList<CatalogIdentity>> FindExistingAsync(string realmId, CatalogEntity entity,
        IReadOnlyList<CatalogIdentity> candidates, CancellationToken ct)
    {
        if (candidates.Count == 0) return [];
        var context = await Context(realmId, ct);
        var names = candidates.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var numbers = candidates.Select(x => x.AccountNumber).Where(x => !string.IsNullOrEmpty(x)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (entity == CatalogEntity.Account && numbers.Count > 0)
        {
            // AcctNum is not query-filterable in QBO.
            return (await ReadCatalogAsync<Account>(context, "Account", "where Active IN (true, false)", ct))
                .Where(a => names.Contains(a.Name) || numbers.Contains(a.AcctNum))
                .Select(a => new CatalogIdentity(a.Name ?? "", a.AcctNum)).ToArray();
        }
        var existing = new List<CatalogIdentity>();
        foreach (var namesChunk in names.Chunk(20))
        {
            var namesFilter = string.Join(", ", namesChunk.Select(name => $"'{Escape(name)}'"));
            var filter = $"where Name IN ({namesFilter}) and Active IN (true, false)";
            if (entity == CatalogEntity.Item)
                existing.AddRange((await ReadCatalogAsync<Item>(context, "Item", filter, ct))
                    .Select(x => new CatalogIdentity(x.Name ?? "")));
            else
                existing.AddRange((await ReadCatalogAsync<Account>(context, "Account", filter, ct))
                    .Select(x => new CatalogIdentity(x.Name ?? "", x.AcctNum)));
        }
        return existing;
    }

    private static async Task<List<T>> ReadCatalogAsync<T>(ServiceContext context, string entity, string filter,
        CancellationToken ct) where T : IEntity
    {
        var rows = new List<T>();
        var service = new QueryService<T>(context);
        for (var offset = 1; offset <= 50_001; offset += 1000)
        {
            ct.ThrowIfCancellationRequested();
            var pageSize = offset > 50_000 ? 1 : 1000;
            var query = FormattableString.Invariant($"select * from {entity} {filter} startposition {offset} maxresults {pageSize}");
            var page = await Task.Run(() => service.ExecuteIdsQuery(query), ct);
            if (rows.Count + page.Count > 50_000) throw new InvalidDataException("The QBO lookup exceeds the 50,000 record validation limit");
            rows.AddRange(page);
            if (page.Count < pageSize) return rows;
        }
        return rows;
    }

    public async Task<string> CreateCatalogEntryAsync(string realmId, CatalogEntity entity, PreparedCatalogEntry entry, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        var service = new DataService(context);
        try
        {
            var id = await Task.Run(() => entity switch
            {
                CatalogEntity.Item => service.Add(IntuitCatalogFactory.BuildItem(entry)).Id,
                CatalogEntity.Account => service.Add(IntuitCatalogFactory.BuildAccount(entry)).Id,
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);
            return !string.IsNullOrEmpty(id) ? id : throw new InvalidOperationException("QBO did not return a record ID");
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException($"QuickBooks rejected the {entity}. Check its account settings and required fields.", ex);
        }
    }
}
