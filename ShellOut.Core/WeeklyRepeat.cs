using System.Globalization;

namespace ShellOut.Core;

/// <summary>Certain days of every week, at the same times by the clock, even when the clocks change.</summary>
/// <param name="Time">The only time on those days, or the first.</param>
/// <param name="TimeZone">The Windows ID of the time zone it was chosen in, because the server may be in another one.</param>
public sealed record WeeklyRepeat(DayOfWeek[] Days, TimeOnly Time, string TimeZone)
{
    /// <summary>Often enough for anything, without starting again before PCs that were off are tried again.</summary>
    public const int MinMinutes = 30, MaxMinutes = 720;

    /// <summary>How often to start again on the same day, or 0 for once a day.</summary>
    public int EveryMinutes { get; init; }
    /// <summary>The latest it can start again on the same day, or null for any time before midnight.</summary>
    public TimeOnly? Until { get; init; }

    /// <returns>What needs fixing, or null if nothing does.</returns>
    public string? GetProblem() =>
        Days is not { Length: > 0 } ? "Choose at least one day."
        : Days.Any(d => !Enum.IsDefined(d)) ? "Choose days of the week."
        : !TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone ?? "", out _) ? "The server doesn't know this PC's time zone."
        : EveryMinutes == 0 ? null
        : EveryMinutes is < MinMinutes or > MaxMinutes ? "Choose from every 30 minutes to every 12 hours."
        : Until <= Time ? "The last time has to be later in the day than the first."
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
            var next = GetTimes().Select(t => ToOffset(date + t.ToTimeSpan())).Where(t => t > after).DefaultIfEmpty().Min();
            if (next != default) return next;
        }

        DateTimeOffset ToOffset(DateTime at)
        {
            // Clocks skip an hour in spring, so it starts an hour later that day.
            if (zone.IsInvalidTime(at)) at = at.AddHours(1);
            return new(at, zone.GetUtcOffset(at));
        }
    }

    /// <summary>When it starts on each of the days.</summary>
    private IEnumerable<TimeOnly> GetTimes()
    {
        yield return Time;
        if (EveryMinutes <= 0) yield break;
        var last = (Until ?? TimeOnly.MaxValue).ToTimeSpan();
        for (var at = Time.ToTimeSpan() + TimeSpan.FromMinutes(EveryMinutes); at <= last; at += TimeSpan.FromMinutes(EveryMinutes))
            yield return TimeOnly.FromTimeSpan(at);
    }

    /// <summary>Such as "every Tuesday and Thursday at 2:00 AM" or "every weekday, every 2 hours from 9:00 AM to 5:00 PM".</summary>
    public string Describe()
    {
        var days = Days.Distinct().OrderBy(d => ((int)d + 6) % 7).ToArray(); // Monday first, so the weekend stays together.
        var names = days.Select(CultureInfo.CurrentCulture.DateTimeFormat.GetDayName).ToArray();
        var text = days.Length == 7 ? "day"
            : days is [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday] ? "weekday"
            : names.Length < 3 ? string.Join(" and ", names)
            : $"{string.Join(", ", names[..^1])}, and {names[^1]}";
        return EveryMinutes == 0 ? $"every {text} at {Time:t}"
            : $"every {text}, {DescribeInterval(EveryMinutes)} from {Time:t}{(Until is { } until ? $" to {until:t}" : "")}";
    }

    /// <summary>Such as "every 2 hours".</summary>
    public static string DescribeInterval(int minutes) => minutes == 60 ? "every hour"
        : minutes % 60 == 0 ? $"every {minutes / 60} hours" : $"every {minutes} minutes";
}
