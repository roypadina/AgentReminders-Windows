using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentReminders;

/// <summary>How a reminder repeats. Its series starts at the first due time.</summary>
internal sealed partial record Repeat(Repeat.Rule Schedule, DateTimeOffset? Until = null, long? Left = null)
{
    internal enum Unit { H, D, W }
    internal abstract record Rule
    {
        private Rule() { }
        internal sealed record Every(int Count, Unit Unit) : Rule;
        internal sealed record Cron(AgentReminders.Cron Schedule) : Rule;
    }

    internal const int MaxCount = 999, MaxTimes = 9_999;

    internal static Repeat FromJson(JsonNode? json)
    {
        var o = Json.Object(json);
        Rule rule;
        if (o.Read("cron", Json.Text) is { } text)
        {
            try { rule = new Rule.Cron(new Cron(text)); }
            catch (When.Invalid e) { throw new DecodeException(e.Message, e); }
        }
        else
        {
            var count = o.Need("count", Json.Int);
            if (count is < 1 or > MaxCount) throw new DecodeException("a repeat count must be 1 to 999");
            rule = new Rule.Every(count, o.Need("unit", Json.Word<Unit>));
        }
        var until = o.Read("until", Json.IsoDate);
        var left = o.Read("left", Json.Long);
        if (left < 0) throw new DecodeException("left must not be negative");
        return new(rule, until, left);
    }

    internal JsonObject ToJson()
    {
        var o = Schedule is Rule.Every every
            ? Json.Object(("count", every.Count), ("unit", every.Unit.Raw()))
            : Json.Object(("cron", CronText));
        if (Until is { } until) o["until"] = until.Iso();
        if (Left is { } left) o["left"] = left;
        return o;
    }

    /// <summary>--every: one unit, 1 to 999.</summary>
    internal static Rule Every(string text)
    {
        var m = EveryForm().Match(text.ToLowerInvariant());
        if (!m.Success || Text.Int(m.Groups[1].Value) is not (>= 1 and <= MaxCount and var count))
            throw new When.Invalid($"--every takes a number and h, d or w, like 12h, 1d or 1w, not '{text}'");
        return new Rule.Every(count, RawValue.Parse<Unit>(m.Groups[2].Value)!.Value);
    }

    internal string Title
    {
        get
        {
            if (Schedule is not Rule.Every e) return $"cron {CronText}";
            var name = e.Unit switch { Unit.H => "hour", Unit.D => "day", _ => "week" };
            return e.Count == 1 ? $"every {name}" : FormattableString.Invariant($"every {e.Count} {name}s");
        }
    }

    internal string? EveryText => Schedule is Rule.Every e ? FormattableString.Invariant($"{e.Count}{e.Unit.Raw()}") : null;
    internal string? CronText => Schedule is Rule.Cron c ? c.Schedule.Text : null;

    /// <summary>The first slot after both base and now, within until.</summary>
    internal DateTimeOffset? Next(DateTimeOffset after, DateTimeOffset now, TimeZoneInfo? calendar = null)
    {
        calendar ??= TimeZoneInfo.Local;
        var slot = Schedule is Rule.Cron c ? c.Schedule.Next(after > now ? after : now, calendar) : EveryNext(after, now, calendar);
        return Until is null || slot <= Until ? slot : null;
    }

    /// <summary>The latest slot after base and no later than now or until.</summary>
    internal DateTimeOffset? Latest(DateTimeOffset after, DateTimeOffset notAfter, TimeZoneInfo? calendar = null)
    {
        calendar ??= TimeZoneInfo.Local;
        var end = Until is { } until && until < notAfter ? until : notAfter;
        var last = Schedule is Rule.Every e
            ? EveryNext(after, end, calendar) is { } next ? Step(after, -1, next, e, calendar) : null
            : ((Rule.Cron)Schedule).Schedule.Previous(end, calendar);
        return last > after ? last : null;
    }

    private static DateTimeOffset? Step(DateTimeOffset basis, long k, DateTimeOffset from, Rule.Every every, TimeZoneInfo calendar)
    {
        if (every.Unit == Unit.H) return from.Plus(k * every.Count * 3600.0);
        // From the original base. Adding a day to a slot moved by DST would keep the moved time.
        var days = Dates.DaysBetween(basis, from, calendar);
        return Dates.AddDays(basis, days + k * every.Count * (every.Unit == Unit.W ? 7 : 1), calendar);
    }

    private DateTimeOffset? EveryNext(DateTimeOffset after, DateTimeOffset now, TimeZoneInfo calendar)
    {
        if (Schedule is not Rule.Every e) return null;
        var size = e.Count * (e.Unit switch { Unit.H => 3600.0, Unit.D => 86_400, _ => 604_800 });
        // Jump close (a day can have 23 or 25 hours), then step.
        var jump = Math.Max(1, (long)(now.Since(after) / size) - 1);
        var slot = Step(after, jump, after, e, calendar);
        for (var steps = 0; slot is { } current && current <= now; steps++)
        {
            var moved = Step(after, 1, current, e, calendar);
            if (steps >= 10 || moved is null || moved <= current) return null;
            slot = moved;
        }
        return slot;
    }

    [GeneratedRegex(@"\A([0-9]{1,3})([hdw])\z", RegexOptions.CultureInvariant)]
    private static partial Regex EveryForm();
}

/// <summary>Standard five-field cron, in local time. A time DST skips does not fire that day.</summary>
internal sealed record Cron
{
    internal string Text { get; }
    private readonly ValueSet<int> minutes, hours, days, months, weekdays;
    private readonly bool anyDay, anyWeekday;

    private static readonly Dictionary<string, string> Macros = new(StringComparer.Ordinal)
    {
        ["@hourly"] = "0 * * * *", ["@daily"] = "0 0 * * *", ["@midnight"] = "0 0 * * *",
        ["@weekly"] = "0 0 * * 0", ["@monthly"] = "0 0 1 * *", ["@yearly"] = "0 0 1 1 *", ["@annually"] = "0 0 1 1 *",
    };
    private static readonly string[] MonthNames = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
    private static readonly string[] DayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    internal Cron(string raw)
    {
        var given = string.Join(' ', AgentReminders.Text.TrimSpaces(raw).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var lower = given.ToLowerInvariant();
        var fields = Macros.GetValueOrDefault(lower, lower).Split(' ');
        if (fields.Length != 5)
            throw new When.Invalid($"--cron takes 5 fields (minute hour day month weekday), like \"0 9 * * 1-5\", or @daily, not '{raw}'");
        Text = given.StartsWith('@') ? lower : given;
        minutes = Field(fields[0], 0, 59, "minute");
        hours = Field(fields[1], 0, 23, "hour");
        days = Field(fields[2], 1, 31, "day of month");
        months = Field(fields[3], 1, 12, "month", MonthNames, 1);
        weekdays = Field(fields[4], 0, 7, "weekday", DayNames).Select(x => x % 7).ToValueSet();
        (anyDay, anyWeekday) = (fields[2].StartsWith('*'), fields[4].StartsWith('*'));
    }

    private static ValueSet<int> Field(string text, int minimum, int maximum, string name, string[]? names = null, int offset = 0)
    {
        var bad = new When.Invalid(FormattableString.Invariant($"--cron: the {name} field '{text}' is not valid ({minimum}-{maximum})"));
        int Value(string s)
        {
            if (AgentReminders.Text.Long(s) is { } n && n >= minimum && n <= maximum) return (int)n;
            if (names is not null && Array.IndexOf(names, s) is >= 0 and var i) return i + offset;
            throw bad;
        }
        var values = new HashSet<int>();
        foreach (var item in text.Split(','))
        {
            var parts = item.Split('/', 2);
            var step = parts.Length == 1 ? 1 : AgentReminders.Text.Long(parts[1]) ?? 0;
            if (step <= 0) throw bad;
            var span = parts[0];
            var (low, high) = (minimum, maximum);
            if (span != "*")
            {
                var dash = span.IndexOf('-', StringComparison.Ordinal);
                if (dash >= 0) (low, high) = (Value(span[..dash]), Value(span[(dash + 1)..]));
                else
                {
                    low = Value(span);
                    if (parts.Length == 1) high = low;
                }
                if (low > high) throw bad;
            }
            for (var n = low; n <= high; n += (int)step)
            {
                values.Add(n);
                if (step > high - n) break;
            }
        }
        return values.ToValueSet();
    }

    internal bool Matches(int day, int month, int weekday)
    {
        if (!months.Contains(month)) return false;
        var (d, w) = (days.Contains(day), weekdays.Contains(weekday));
        // A field starting with '*' only narrows. Two restricted fields widen each other.
        return anyDay || anyWeekday ? d && w : d || w;
    }

    internal DateTimeOffset? Next(DateTimeOffset after, TimeZoneInfo? calendar = null) =>
        Search(after, true, calendar ?? TimeZoneInfo.Local);
    internal DateTimeOffset? Previous(DateTimeOffset notAfter, TimeZoneInfo? calendar = null) =>
        Search(notAfter, false, calendar ?? TimeZoneInfo.Local);

    private DateTimeOffset? Search(DateTimeOffset date, bool forward, TimeZoneInfo calendar)
    {
        var hourList = (forward ? hours.Order() : hours.OrderDescending()).ToArray();
        var minuteList = (forward ? minutes.Order() : minutes.OrderDescending()).ToArray();
        var start = Dates.FromWall(Dates.Wall(date, calendar).Date, calendar, startOfGap: true);
        for (var index = 0; index <= 8 * 366; index++)
        {
            if (Dates.AddDays(start, forward ? index : -index, calendar) is not { } dayStart) return null;
            var day = Dates.Wall(dayStart, calendar);
            if (!Matches(day.Day, day.Month, (int)day.DayOfWeek)) continue;
            foreach (var hour in hourList)
            foreach (var minute in minuteList)
            {
                var wall = day.Date.AddHours(hour).AddMinutes(minute);
                if (calendar.IsInvalidTime(wall)) continue;
                var at = Dates.FromWall(wall, calendar);
                if (forward ? at > date : at <= date) return at;
            }
        }
        return null;
    }
}
