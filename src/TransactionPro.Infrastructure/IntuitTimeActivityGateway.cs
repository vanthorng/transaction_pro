using Intuit.Ipp.Data;
using Intuit.Ipp.DataService;
using TransactionPro.Application;
using Task = System.Threading.Tasks.Task;

namespace TransactionPro.Infrastructure;

public sealed partial class IntuitQboGateway : ITimeActivityGateway
{
    public async Task<IReadOnlySet<string>> ReadActiveWorkersAsync(string realmId, TimeWorkerType workerType,
        string[] ids, CancellationToken ct)
    {
        var context = await Context(realmId, ct);
        return workerType switch
        {
            TimeWorkerType.Employee => (await ReadActiveLedgerRecordsAsync<Employee>(context, "Employee", ids, ct)).Select(x => x.Id).ToHashSet(),
            TimeWorkerType.Vendor => (await ReadActiveLedgerRecordsAsync<Vendor>(context, "Vendor", ids, ct)).Select(x => x.Id).ToHashSet(),
            _ => throw new ArgumentOutOfRangeException(nameof(workerType))
        };
    }

    public async Task<string> CreateTimeActivityAsync(string realmId, PreparedTimeActivity activity, CancellationToken ct)
    {
        var service = new DataService(await Context(realmId, ct));
        var request = BuildTimeActivity(activity);
        try
        {
            var created = await Task.Run(() => service.Add(request), ct);
            const string unconfirmed = "QuickBooks did not confirm the requested worker, date, and duration.";
            if (created?.Id is not { Length: > 0 } id) throw new InvalidOperationException(unconfirmed);
            if (!MatchesTimeActivity(created, activity)) throw new QboUnconfirmedCreateException(id, unconfirmed);
            return id;
        }
        catch (Intuit.Ipp.Exception.ValidationException ex)
        {
            throw new QboRejectedException("QuickBooks rejected the time activity. Review the worker and company time settings.", ex);
        }
    }

    internal static TimeActivity BuildTimeActivity(PreparedTimeActivity activity)
    {
        var nameOf = activity.NameOf switch
        {
            TimeWorkerType.Employee => TimeActivityTypeEnum.Employee,
            TimeWorkerType.Vendor => TimeActivityTypeEnum.Vendor,
            _ => throw new ArgumentException("A worker type is required.", nameof(activity))
        };
        var worker = new ReferenceType { Value = activity.WorkerId };
        return new()
        {
            NameOf = nameOf,
            NameOfSpecified = true,
            AnyIntuitObject = worker,
            ItemElementName = nameOf == TimeActivityTypeEnum.Employee ? ItemChoiceType6.EmployeeRef : ItemChoiceType6.VendorRef,
            TxnDate = activity.TxnDate.ToDateTime(TimeOnly.MinValue),
            TxnDateSpecified = true,
            Hours = activity.Hours,
            HoursSpecified = true,
            Minutes = activity.Minutes,
            MinutesSpecified = true,
            BillableStatus = BillableStatusEnum.NotBillable,
            BillableStatusSpecified = true,
            Description = activity.Description.Length == 0 ? null : activity.Description
        };
    }

    internal static bool MatchesTimeActivity(TimeActivity result, PreparedTimeActivity activity)
    {
        return result.NameOf.ToString() == activity.NameOf?.ToString() && TimeActivityWorkerId(result) == activity.WorkerId &&
            result.TxnDateSpecified &&
            DateOnly.FromDateTime(result.TxnDate) == activity.TxnDate &&
            (result.HoursSpecified ? result.Hours : 0) == activity.Hours &&
            (result.MinutesSpecified ? result.Minutes : 0) == activity.Minutes &&
            (!result.BillableStatusSpecified || result.BillableStatus == BillableStatusEnum.NotBillable);
    }

    internal static string? TimeActivityWorkerId(TimeActivity activity) =>
        activity.NameOfSpecified && (activity.NameOf, activity.ItemElementName) is
            ((TimeActivityTypeEnum.Employee, ItemChoiceType6.EmployeeRef) or (TimeActivityTypeEnum.Vendor, ItemChoiceType6.VendorRef))
            ? activity.AnyIntuitObject?.Value : null;
}
