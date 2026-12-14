using TransactionPro.Application;

namespace TransactionPro.UnitTests;

public sealed class ExportScheduleTimeTests
{
    [Theory]
    [InlineData("Daily", "2026-12-09T09:00:00+00:00", "2026-12-10T09:00:00+00:00")]
    [InlineData("Weekly", "2026-12-09T09:00:00+00:00", "2026-12-16T09:00:00+00:00")]
    [InlineData("Monthly", "2026-01-31T09:00:00+00:00", "2026-02-28T09:00:00+00:00")]
    public void NextOccurrenceUsesCalendarCadence(string frequency, string due, string expected)
    {
        var next = ExportScheduleTime.Next(DateTimeOffset.Parse(due), frequency, "UTC", 31);
        Assert.Equal(DateTimeOffset.Parse(expected), next);
    }

    [Fact]
    public void OneTimeHasNoNextOccurrence() =>
        Assert.Null(ExportScheduleTime.Next(DateTimeOffset.UtcNow, "OneTime", "UTC", 1));
}
