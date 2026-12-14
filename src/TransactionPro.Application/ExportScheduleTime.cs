namespace TransactionPro.Application;

public static class ExportScheduleTime
{
    public static DateTimeOffset? Next(DateTimeOffset due, string frequency, string timeZoneId, int dayOfMonth)
    {
        if (frequency == "OneTime") return null;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var local = TimeZoneInfo.ConvertTime(due, zone).DateTime;
        var next = frequency switch
        {
            "Daily" => local.AddDays(1),
            "Weekly" => local.AddDays(7),
            "Monthly" => NextMonth(local, dayOfMonth),
            _ => throw new ArgumentOutOfRangeException(nameof(frequency))
        };
        while (zone.IsInvalidTime(next)) next = next.AddMinutes(1);
        if (zone.IsAmbiguousTime(next))
            return new DateTimeOffset(next, zone.GetAmbiguousTimeOffsets(next).Max()).ToUniversalTime();
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(next, zone), TimeSpan.Zero);
    }

    private static DateTime NextMonth(DateTime local, int dayOfMonth)
    {
        var first = new DateTime(local.Year, local.Month, 1, local.Hour, local.Minute, local.Second, DateTimeKind.Unspecified).AddMonths(1);
        return first.AddDays(Math.Min(dayOfMonth, DateTime.DaysInMonth(first.Year, first.Month)) - 1);
    }
}
