using System.Security.Cryptography;
using TransactionPro.Domain;

namespace TransactionPro.Application;

public enum ClassificationEntity { Class, Location }

public sealed record ClassificationRecord(string Id, string Name, string? ParentId, string? QualifiedName, bool Active);

public sealed record PreparedClassification(string RefNumber, string Name, string? ParentId, string? QualifiedName,
    int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues)
{
    public static string Reference(string name, string? parentId) => parentId is null ? name : $"{parentId}:{name}";
}

public sealed record ClassificationPreview(Guid JobId, int PreviewVersion, string Entity, string[] SheetNames,
    string[] Headers, IReadOnlyList<PreparedClassification> Documents);

public interface IClassificationImportGateway
{
    Task<IReadOnlyList<ClassificationRecord>> ReadClassificationsAsync(string realmId, ClassificationEntity entity,
        IReadOnlyList<PreparedClassification> candidates, CancellationToken ct);
    Task<string> CreateClassificationAsync(string realmId, ClassificationEntity entity, PreparedClassification entry, CancellationToken ct);
}

public interface IClassificationPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SaveClassificationPreviewAsync(string operatorId, string realmId, ClassificationEntity entity,
        string fileName, string fileSha256, IReadOnlyList<PreparedClassification> entries, CancellationToken ct);
}

public sealed class PreviewClassifications(ITabularReader reader, IClassificationImportGateway qbo, IClassificationPreviewStore store)
{
    internal static readonly string[] Fields = ["Name", "ParentId"];

    public async Task<ClassificationPreview> ExecuteAsync(string operatorId, string realmId, ClassificationEntity entity, string fileName,
        Stream file, string? sheetName, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var hash = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        buffer.Position = 0;
        var table = reader.Read(buffer, fileName, sheetName, ImportScheduleMapping.MaxListRows);
        if (table.Rows.Count == 0) throw new InvalidDataException("The file contains no classifications.");
        var headers = table.Headers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!headers.Contains("Name") || !headers.IsSubsetOf(Fields))
            throw new InvalidDataException("Use the Name and optional ParentId columns.");

        var entries = table.Rows.Select(Parse).GroupBy(x => x.RefNumber, StringComparer.OrdinalIgnoreCase).Select(group =>
        {
            var first = group.First();
            var rows = group.SelectMany(x => x.SourceRows).ToArray();
            return rows.Length == 1 ? first : first with
            {
                SourceRows = rows,
                Issues = [new("DUPLICATE_NAME_IN_FILE", "This name appears more than once under the same parent.", rows)]
            };
        }).ToArray();

        var candidates = entries.Where(x => x.Issues.Count == 0).ToArray();
        if (candidates.Length > 0)
        {
            var existing = await qbo.ReadClassificationsAsync(realmId, entity, candidates, ct);
            var parents = existing.ToLookup(x => x.Id);
            var qualifiedNames = existing.Select(x => x.QualifiedName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var references = existing.Where(x => string.IsNullOrEmpty(x.QualifiedName))
                .Select(x => PreparedClassification.Reference(x.Name, x.ParentId)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < entries.Length; index++)
            {
                var entry = entries[index];
                if (entry.Issues.Count != 0) continue;
                var parent = entry.ParentId is { } parentId ? parents[parentId].FirstOrDefault() : null;
                var (qualifiedName, parentIssue) = CheckParent(entry, parent);
                var exists = (qualifiedName is not null && qualifiedNames.Contains(qualifiedName)) || references.Contains(entry.RefNumber);
                var issue = parentIssue ?? (exists ? DuplicateInQbo(entry) : null);
                entries[index] = entry with { QualifiedName = qualifiedName, Issues = issue is null ? [] : [issue] };
            }
        }

        var saved = await store.SaveClassificationPreviewAsync(operatorId, realmId, entity, Path.GetFileName(fileName), hash, entries, ct);
        return new(saved.JobId, saved.PreviewVersion, entity.ToString(), table.SheetNames, table.Headers, entries);
    }

    private static PreparedClassification Parse(SourceRow row)
    {
        var name = row.Get("Name");
        var parentId = row.Get("ParentId");
        var issues = new List<InvoiceIssue>();
        int[] rows = [row.Number];
        if (name.Length is 0 or > 100 || name.Any(c => c is ':' or '"' || char.IsControl(c)))
            issues.Add(new("INVALID_NAME", "Name must be 1 to 100 characters without colons, quotes or control characters.", rows));
        if (parentId.Length != 0 && (parentId.Length > 32 || parentId[0] == '0' || !parentId.All(char.IsAsciiDigit)))
            issues.Add(new("INVALID_PARENT_ID", "ParentId must be a numeric QuickBooks ID.", rows));

        var parent = parentId.Length == 0 ? null : parentId;
        var reference = issues.Count == 0 ? PreparedClassification.Reference(name, parent) : $"invalid:{row.Number}";
        return new(reference, name, parent, null, rows, issues);
    }

    internal static (string? QualifiedName, InvoiceIssue? Issue) CheckParent(PreparedClassification entry, ClassificationRecord? parent)
    {
        if (entry.ParentId is null) return (entry.Name, null);
        if (parent is not { Active: true, QualifiedName.Length: > 0 })
            return (null, new("PARENT_NOT_AVAILABLE", "Select an existing active QuickBooks parent with a known name.", entry.SourceRows));
        if (parent.QualifiedName.Count(c => c == ':') >= 4)
            return (null, new("PARENT_TOO_DEEP", "A classification can have at most five levels.", entry.SourceRows));
        return ($"{parent.QualifiedName}:{entry.Name}", null);
    }

    internal static InvoiceIssue DuplicateInQbo(PreparedClassification entry) =>
        new("DUPLICATE_NAME_IN_QBO", "This name already exists under the same parent in QuickBooks.", entry.SourceRows);
}
