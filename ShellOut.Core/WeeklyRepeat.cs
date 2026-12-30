using System.Globalization;

namespace ShellOut.Core;

/// <summary>Certain days of every week, at the same time by the clock, even when the clocks change.</summary>
/// <param name="TimeZone">The Windows ID of the time zone it was chosen in, because the server may be in another one.</param>
public sealed record WeeklyRepeat(DayOfWeek[] Days, TimeOnly Time, string TimeZone)
{
    /// <returns>What needs fixing, or null if nothing does.</returns>
    public string? GetProblem() =>
        Days is not { Length: > 0 } ? "Choose at least one day."
        : Days.Any(d => !Enum.IsDefined(d)) ? "Choose days of the week."
        : !TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone ?? "", out _) ? "The server doesn't know this PC's time zone."
        : null;

    /// <summary>The first time after this one.</summary>
    public DateTimeOffset GetNext(DateTimeOffset after)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone);
        var today = TimeZoneInfo.ConvertTime(after, zone).Date;
        for (var i = 0; ; i++)
        {
            var date = today.AddDays(i);
            if (!Days.Contains(date.DayOfWeek)) continue;
            var at = date + Time.ToTimeSpan();
            // Clocks skip an hour in spring, so it starts an hour later that day.
            if (zone.IsInvalidTime(at)) at = at.AddHours(1);
            var next = new DateTimeOffset(at, zone.GetUtcOffset(at));
            if (next > after) return next;
        }
    }

    /// <summary>Such as "every Tuesday and Thursday at 2:00 AM".</summary>
    public string Describe()
    {
        var days = Days.Distinct().OrderBy(d => ((int)d + 6) % 7).ToArray(); // Monday first, so the weekend stays together.
        var names = days.Select(CultureInfo.CurrentCulture.DateTimeFormat.GetDayName).ToArray();
        var text = days.Length == 7 ? "day"
            : days is [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday] ? "weekday"
            : names.Length < 3 ? string.Join(" and ", names)
            : $"{string.Join(", ", names[..^1])}, and {names[^1]}";
        return $"every {text} at {Time:t}";
    }
}
