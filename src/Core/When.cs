using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentReminders;

/// <summary>--in and --at. No natural language is guessed.</summary>
internal static partial class When
{
    internal const double MinDuration = 60, MaxDuration = 366 * 86_400;
    internal sealed class Invalid(string message) : Exception(message);

    internal static double Duration(string text)
    {
        var raw = text.ToLowerInvariant();
        var seconds = 0.0;
        var end = 0;
        foreach (Match part in DurationPart().Matches(raw))
        {
            if (part.Index != end) break;
            var unit = part.Groups[2].Value[0];
            seconds += Number(part.Groups[1]) * (unit switch { 'm' => 60.0, 'h' => 3600, 'd' => 86_400, _ => 604_800 });
            end += part.Length;
        }
        if (end == 0 || end != raw.Length)
            throw new Invalid($"--in takes a duration like 90m, 3h, 2d, 1w or 1d12h, not '{text}'");
        if (seconds is < MinDuration or > MaxDuration) throw new Invalid("--in must be between 1 minute and 366 days");
        return seconds;
    }

    /// <summary>A full local date (9:00 by default), the next local time, or ISO 8601 with an offset.</summary>
    internal static DateTimeOffset Date(string text, DateTimeOffset now, TimeZoneInfo? calendar = null)
    {
        calendar ??= TimeZoneInfo.Local;
        var bad = new Invalid($"--at takes YYYY-MM-DD HH:MM, YYYY-MM-DD, HH:MM or an ISO 8601 time with an offset, not '{text}'");
        var raw = Text.TrimSpaces(text);
        DateTimeOffset? date;
        if (LocalForm().Match(raw) is { Success: true } local)
        {
            date = Local(Number(local.Groups[1]), Number(local.Groups[2]), Number(local.Groups[3]),
                local.Groups[4].Success ? Number(local.Groups[4]) : 9,
                local.Groups[5].Success ? Number(local.Groups[5]) : 0, calendar);
        }
        else if (TimeForm().Match(raw) is { Success: true } time)
        {
            var hour = Number(time.Groups[1]);
            var minute = Number(time.Groups[2]);
            if (hour >= 24 || minute >= 60) throw bad;
            date = NextTime(now, hour, minute, calendar);
        }
        else date = Dates.ParseIso(raw);

        if (date is null) throw bad;
        if (date <= now) throw new Invalid($"--at {text} is in the past");
        return date.Value;
    }

    internal static DateTimeOffset? Local(int year, int month, int day, int hour, int minute, TimeZoneInfo calendar)
    {
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) ||
            hour is < 0 or >= 24 || minute is < 0 or >= 60) return null;
        var wall = new DateTime(year, month, day, hour, minute, 0);
        var date = Dates.FromWall(wall, calendar);
        return Dates.Wall(date, calendar).Date == wall.Date ? date : null;
    }

    private static DateTimeOffset? NextTime(DateTimeOffset now, int hour, int minute, TimeZoneInfo calendar)
    {
        var day = Dates.Wall(now, calendar).Date;
        // Calendar.nextDate(matchingPolicy: .nextTime, repeatedTimePolicy: .first).
        while (true)
        {
            var wall = day.AddHours(hour).AddMinutes(minute);
            var first = Dates.FromWall(wall, calendar, startOfGap: true);
            if (first > now) return first;
            if (first < now && calendar.IsAmbiguousTime(wall))
            {
                var last = Dates.FromWall(wall, calendar, second: true);
                if (last > now) return last;
            }
            if (day == DateTime.MaxValue.Date) return null;
            day = day.AddDays(1);
        }
    }

    internal static string FiresIn(DateTimeOffset date, DateTimeOffset now)
    {
        var minutes = (long)Math.Round(date.Since(now) / 60, MidpointRounding.AwayFromZero);
        if (minutes <= 0) return "now";
        var (days, hours, rest) = (minutes / 1440, minutes % 1440 / 60, minutes % 60);
        if (days > 0) return hours > 0 ? FormattableString.Invariant($"{days}d {hours}h") : FormattableString.Invariant($"{days}d");
        if (hours > 0) return rest > 0 ? FormattableString.Invariant($"{hours}h {rest}m") : FormattableString.Invariant($"{hours}h");
        return FormattableString.Invariant($"{rest}m");
    }

    private static int Number(Group group) => int.Parse(group.ValueSpan, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"([0-9]{1,6})([mhdw])", RegexOptions.CultureInvariant)]
    private static partial Regex DurationPart();
    [GeneratedRegex(@"\A([0-9]{4})-([0-9]{2})-([0-9]{2})(?:[ T]([0-9]{2}):([0-9]{2}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex LocalForm();
    [GeneratedRegex(@"\A([0-9]{1,2}):([0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimeForm();
}

/// <summary>Snooze choices, the editor's quick times and short date labels.</summary>
internal static partial class Remind
{
    internal enum Option { Minutes10, Hour1, Hours3, Tomorrow, Days3, Week }

    internal static readonly ValueList<Option> Snooze = [Option.Minutes10, Option.Hour1, Option.Hours3, Option.Tomorrow];
    internal static readonly ValueList<Option> Quick = [Option.Hour1, Option.Tomorrow, Option.Days3, Option.Week];

    internal static string Title(this Option option) => option switch
    {
        Option.Minutes10 => "10 Minutes",
        Option.Hour1 => "1 Hour",
        Option.Hours3 => "3 Hours",
        Option.Tomorrow => "Tomorrow at 9:00",
        Option.Days3 => "In 3 Days",
        _ => "Next Week",
    };

    internal static DateTimeOffset Date(this Option option, DateTimeOffset now, TimeZoneInfo? calendar = null)
    {
        calendar ??= TimeZoneInfo.Local;
        DateTimeOffset Nine(int days)
        {
            var wall = Dates.Wall(Dates.AddDays(now, days, calendar) ?? now, calendar);
            return Dates.FromWall(wall.Date.AddHours(9), calendar, startOfGap: true);
        }
        return option switch
        {
            Option.Minutes10 => now.Plus(600),
            Option.Hour1 => now.Plus(3600),
            Option.Hours3 => now.Plus(3 * 3600),
            Option.Tomorrow => Nine(1),
            Option.Days3 => Nine(3),
            _ => Nine(7),
        };
    }

    internal static string Label(DateTimeOffset date, DateTimeOffset now, TimeZoneInfo? calendar = null, CultureInfo? culture = null)
    {
        calendar ??= TimeZoneInfo.Local;
        culture ??= CultureInfo.CurrentCulture;
        var local = Dates.Wall(date, calendar);
        var days = (local.Date - Dates.Wall(now, calendar).Date).Days;
        var label = days switch
        {
            0 => "Today",
            1 => "Tomorrow",
            >= 2 and < 7 => local.ToString("ddd", culture),
            _ => MonthDay(local, culture),
        };
        return $"{label}, {Time(local, culture)}";
    }

    /// <summary>Weekday, day, abbreviated month and time, as used when the CLI confirms a new reminder.</summary>
    internal static string Formatted(DateTimeOffset date, TimeZoneInfo? calendar = null, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var local = Dates.Wall(date, calendar ?? TimeZoneInfo.Local);
        var weekday = local.ToString("ddd", culture);
        var day = MonthDay(local, culture);
        var time = Time(local, culture);
        return culture.Name switch
        {
            "en-US" => $"{weekday}, {day} at {time}",
            "en-GB" => $"{weekday} {day} at {time}",
            _ => $"{weekday} {day}, {time}",
        };
    }

    private static string Time(DateTime local, CultureInfo culture)
    {
        var format = culture.DateTimeFormat.ShortTimePattern;
        if (culture.Name == "en-US" && format is "h:mm tt" or "h:mm\u202Ftt") format = "h:mm\u202Ftt";
        return local.ToString(format, culture);
    }

    private static string MonthDay(DateTime local, CultureInfo culture)
    {
        // Keep the culture's order and punctuation, but omit zero padding and abbreviate the month as Date.FormatStyle does.
        var pattern = MonthOrDay().Replace(culture.DateTimeFormat.MonthDayPattern,
            m => m.Value[0] == 'd' ? "d" : "MMM");
        return local.ToString(pattern, culture);
    }

    [GeneratedRegex(@"M{1,4}|d{1,2}", RegexOptions.CultureInvariant)]
    private static partial Regex MonthOrDay();
}
