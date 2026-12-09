using TransactionPro.Domain;

namespace TransactionPro.UnitTests;

public sealed class TrialPolicyTests
{
    [Fact]
    public void TrialLastsThirtyDaysAndHasNoRecordQuota()
    {
        var started = new DateTimeOffset(2026, 12, 9, 1, 2, 3, TimeSpan.Zero);
        var trial = TrialPolicy.Start(started);

        Assert.Equal(started.AddDays(30), trial.EndsAt);
        Assert.True(trial.CanStartWork(trial.EndsAt.AddTicks(-1)));
        Assert.False(trial.CanStartWork(trial.EndsAt));
        Assert.Null(trial.MonthlyRecordLimit);
    }
}
