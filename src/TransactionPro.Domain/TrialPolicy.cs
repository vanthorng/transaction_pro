namespace TransactionPro.Domain;

public sealed record TrialPolicy(DateTimeOffset StartedAt, DateTimeOffset EndsAt)
{
    public int? MonthlyRecordLimit => null;

    public static TrialPolicy Start(DateTimeOffset startedAt) => new(startedAt, startedAt.AddDays(30));

    public bool CanStartWork(DateTimeOffset now) => now < EndsAt;
}
