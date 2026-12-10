namespace TransactionPro.Application;

public sealed record PlanDefinition(string Key, string Availability, int CompanyLimit,
    int? MonthlyRecordLimit, decimal? Price, IReadOnlyList<string> Intervals);

public static class PlanCatalog
{
    private static readonly IReadOnlyList<PlanDefinition> Plans =
    [
        new("trial", "Available", 1, null, 0m, ["Trial"]),
        new("essentials", "ComingSoon", 1, null, null, ["Monthly", "Annual"]),
        new("growth", "ComingSoon", 3, null, null, ["Monthly", "Annual"]),
        new("premium", "ComingSoon", 5, null, null, ["Monthly", "Annual"])
    ];

    public static IReadOnlyList<PlanDefinition> GetAll() => Plans;

    public static bool IsPaidSelection(string planKey, string interval) =>
        Plans.Skip(1).Any(x => x.Key == planKey && x.Intervals.Contains(interval, StringComparer.Ordinal));
}

public sealed record EntitlementSnapshot(string Status, bool CanStartWork, int CompanyCount,
    int CompanyLimit, int? MonthlyRecordLimit, DateTimeOffset? TrialEndsAt, int DaysRemaining);
