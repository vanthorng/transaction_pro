using Intuit.Ipp.Core;
using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : IClassificationImportGateway
{
    public async Task<IReadOnlyList<ClassificationRecord>> ReadClassificationsAsync(string realmId, ClassificationEntity entity,
        IReadOnlyList<PreparedClassification> candidates, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        return entity switch
        {
            ClassificationEntity.Class => await ReadClassificationsAsync<Class>(context, "Class", candidates, ct),
            ClassificationEntity.Location => await ReadClassificationsAsync<Department>(context, "Department", candidates, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
    }

    private static async Task<IReadOnlyList<ClassificationRecord>> ReadClassificationsAsync<T>(ServiceContext context,
        string entity, IReadOnlyList<PreparedClassification> candidates, CancellationToken ct) where T : IntuitEntity, IEntity
    {
        const string includeInactive = "Active IN (true, false)";
        var parents = new Dictionary<string, ClassificationRecord>();
        var parentIds = candidates.Select(x => x.ParentId).OfType<string>().Distinct();
        foreach (var chunk in parentIds.Chunk(25))
        {
            var records = await ReadCatalogAsync<T>(context, entity, $"where Id IN ({IdList(chunk)}) and {includeInactive}", ct);
            foreach (var parent in records.Select(ReadClassification).Where(x => x.Id.Length > 0))
                parents[parent.Id] = parent;
        }
        var qualifiedNames = candidates.Select(x => x.ParentId is null ? x.Name
                : parents.GetValueOrDefault(x.ParentId)?.QualifiedName is { Length: > 0 } path ? $"{path}:{x.Name}" : null)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
        var found = new List<ClassificationRecord>(parents.Values);
        foreach (var chunk in qualifiedNames.Chunk(20))
        {
            var list = string.Join(", ", chunk.Select(name => $"'{Escape(name)}'"));
            var records = await ReadCatalogAsync<T>(context, entity, $"where FullyQualifiedName IN ({list}) and {includeInactive}", ct);
            found.AddRange(records.Select(ReadClassification).Where(x => x.Id.Length > 0));
        }
        return found.DistinctBy(x => x.Id).ToArray();
    }

    public async Task<string> CreateClassificationAsync(string realmId, ClassificationEntity entity, PreparedClassification entry, CancellationToken ct)
    {
        var service = new DataService(await Context(realmId, ct));
        var request = BuildClassification(entity, entry);
        try
        {
            var created = await Task.Run<IntuitEntity?>(() => request switch
            {
                Class classification => service.Add(classification),
                Department department => service.Add(department),
                _ => throw new ArgumentOutOfRangeException(nameof(entity))
            }, ct);
            const string unconfirmed = "QuickBooks did not confirm the classification name and parent.";
            if (created?.Id is not { Length: > 0 } id) throw new InvalidOperationException(unconfirmed);
            if (!MatchesClassification(created, entry)) throw new QboUnconfirmedCreateException(id, unconfirmed);
            return id;
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException($"QuickBooks rejected the {entity}. Review the name, parent, and company settings.", ex);
        }
    }

    internal static IntuitEntity BuildClassification(ClassificationEntity entity, PreparedClassification entry)
    {
        var parent = entry.ParentId is { } id ? new ReferenceType { Value = id } : null;
        return entity switch
        {
            ClassificationEntity.Class => new Class { Name = entry.Name, ParentRef = parent },
            ClassificationEntity.Location => new Department { Name = entry.Name, ParentRef = parent },
            _ => throw new ArgumentOutOfRangeException(nameof(entity))
        };
    }

    internal static bool MatchesClassification(IntuitEntity result, PreparedClassification entry)
    {
        var (activeWasFalse, hierarchyMismatch) = result switch
        {
            Class row => (row.ActiveSpecified && !row.Active, row.SubClassSpecified && row.SubClass != (entry.ParentId is not null)),
            Department row => (row.ActiveSpecified && !row.Active, row.SubDepartmentSpecified && row.SubDepartment != (entry.ParentId is not null)),
            _ => (true, true)
        };
        if (activeWasFalse || hierarchyMismatch) return false;
        var observed = ReadClassification(result);
        return observed.Name.Equals(entry.Name, StringComparison.OrdinalIgnoreCase) && observed.ParentId == entry.ParentId &&
            (string.IsNullOrEmpty(observed.QualifiedName) || string.Equals(observed.QualifiedName, entry.QualifiedName, StringComparison.OrdinalIgnoreCase));
    }

    private static ClassificationRecord ReadClassification(IntuitEntity row) => row switch
    {
        Class item => new(item.Id ?? "", item.Name ?? "", item.ParentRef?.Value, item.FullyQualifiedName, item.ActiveSpecified && item.Active),
        Department item => new(item.Id ?? "", item.Name ?? "", item.ParentRef?.Value, item.FullyQualifiedName, item.ActiveSpecified && item.Active),
        _ => throw new ArgumentOutOfRangeException(nameof(row))
    };
}
