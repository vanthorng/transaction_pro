using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using TransactionPro.Domain;

namespace TransactionPro.Application;

[JsonConverter(typeof(JsonStringEnumConverter<TimeWorkerType>))]
public enum TimeWorkerType { Employee, Vendor }

public sealed record PreparedTimeActivity(string RefNumber, TimeWorkerType? NameOf, string WorkerId, DateOnly TxnDate,
    int Hours, int Minutes, string Description, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues);

public sealed record TimeActivityPreview(Guid JobId, int PreviewVersion, string Entity, string[] SheetNames,
    string[] Headers, IReadOnlyList<PreparedTimeActivity> Documents);

public interface ITimeActivityGateway
{
    Task<IReadOnlySet<string>> ReadActiveWorkersAsync(string realmId, TimeWorkerType workerType, string[] ids, CancellationToken ct);
    Task<string> CreateTimeActivityAsync(string realmId, PreparedTimeActivity activity, CancellationToken ct);
}

public interface ITimeActivityPreviewStore
{
    Task<(Guid JobId, int PreviewVersion)> SaveTimeActivityPreviewAsync(string operatorId, string realmId, string fileName,
        string fileSha256, IReadOnlyList<PreparedTimeActivity> activities, CancellationToken ct);
}

public sealed class PreviewTimeActivities(ITabularReader reader, ITimeActivityGateway qbo, ITimeActivityPreviewStore store)
{
    public const string Entity = "TimeActivity";
    internal static readonly string[] RequiredFields = ["RefNumber", "NameOf", "TxnDate", "WorkerId", "Hours", "Minutes"];

    public async Task<TimeActivityPreview> ExecuteAsync(string operatorId, string realmId, string fileName, Stream file,
        string? sheetName, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var hash = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        buffer.Position = 0;
        var tabular = reader.Read(buffer, fileName, sheetName, PreviewLedgerImports.MaxRows);
        if (tabular.Rows.Count == 0) throw new InvalidDataException("The file contains no time activities.");
        var headers = tabular.Headers.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!headers.IsSupersetOf(RequiredFields) || !headers.IsSubsetOf(RequiredFields.Append("Description")))
            throw new InvalidDataException("Use RefNumber, NameOf, TxnDate, WorkerId, Hours, Minutes, and optional Description.");

        var activities = tabular.Rows.GroupBy(row => row.Get("RefNumber"), StringComparer.OrdinalIgnoreCase).Select(Parse).ToArray();
        var activeWorkers = new Dictionary<TimeWorkerType, IReadOnlySet<string>>();
        foreach (var group in activities.Where(x => x.Issues.Count == 0).GroupBy(x => x.NameOf!.Value))
            activeWorkers[group.Key] = await qbo.ReadActiveWorkersAsync(realmId, group.Key,
                group.Select(x => x.WorkerId).Distinct().ToArray(), ct);
        for (var index = 0; index < activities.Length; index++)
        {
            var activity = activities[index];
            if (activity.Issues.Count == 0 && !activeWorkers[activity.NameOf!.Value].Contains(activity.WorkerId))
                activities[index] = activity with { Issues = [InactiveWorker(activity.SourceRows)] };
        }

        var saved = await store.SaveTimeActivityPreviewAsync(operatorId, realmId, Path.GetFileName(fileName), hash, activities, ct);
        return new(saved.JobId, saved.PreviewVersion, Entity, tabular.SheetNames, tabular.Headers, activities);
    }

    internal static InvoiceIssue InactiveWorker(int[] rows) =>
        new("INACTIVE_WORKER", "Use an active QuickBooks worker ID matching NameOf.", rows);

    private static PreparedTimeActivity Parse(IGrouping<string, SourceRow> group)
    {
        var rows = group.Select(row => row.Number).ToArray();
        var row = group.First();
        var issues = new List<InvoiceIssue>();
        void Issue(string code, string message) => issues.Add(new(code, message, rows));
        if (rows.Length > 1) Issue("DUPLICATE_REFERENCE", "Use a unique RefNumber for each time activity.");
        if (group.Key.Length is 0 or > 50 || group.Key.Any(char.IsControl))
            Issue("INVALID_REFERENCE", "Use a reference of 1 to 50 characters.");
        TimeWorkerType? workerType = row.Get("NameOf").ToUpperInvariant() switch
        {
            "EMPLOYEE" => TimeWorkerType.Employee,
            "VENDOR" => TimeWorkerType.Vendor,
            _ => null
        };
        if (workerType is null) Issue("INVALID_WORKER_TYPE", "NameOf must be Employee or Vendor.");
        var workerId = row.Get("WorkerId");
        if (workerId.Length is 0 or > 32 || workerId[0] == '0' || !workerId.All(char.IsAsciiDigit))
            Issue("INVALID_WORKER_ID", "Use a numeric QuickBooks worker ID.");
        if (!DateOnly.TryParseExact(row.Get("TxnDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            Issue("INVALID_DATE", "TxnDate must be YYYY-MM-DD or an XLSX date cell.");
        var validHours = int.TryParse(row.Get("Hours"), NumberStyles.None, CultureInfo.InvariantCulture, out var hours);
        var validMinutes = int.TryParse(row.Get("Minutes"), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes);
        if (!validHours || !validMinutes || minutes > 59 || (hours == 0 && minutes == 0) ||
            hours > 8760 || (hours == 8760 && minutes != 0))
            Issue("INVALID_DURATION", "Use a positive duration up to 8760 hours, with whole hours and 0 to 59 minutes.");
        var description = row.Get("Description");
        if (description.Length > 4000) Issue("DESCRIPTION_TOO_LONG", "Description may contain up to 4000 characters.");
        return new(group.Key, workerType, workerId, date, hours, minutes, description, rows, issues);
    }
}
