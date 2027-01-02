using System.Text.Json.Nodes;

namespace AgentReminders;

/// <summary>Array order is the order of attempts, even when the clock goes back.</summary>
internal sealed record RunRecord
{
    internal enum Result { Waiting, Started, Ran, Failed, Missed, Unknown, Doubt }
    internal enum Actor { App, User }

    internal sealed record Run(Guid Id, string Reminder, DateTimeOffset? Due, DateTimeOffset? Fire,
        DateTimeOffset At, Actor By, Result Result)
    {
        internal bool WaitsFor(Reminder r) => Result == Result.Waiting && r.Status == ReminderStatus.Scheduled &&
            Reminder == r.Id && Due == Second(r.DueAt) && Fire == Second(r.FireAt);

        internal bool AnswersDoubt => By == Actor.User && Result is Result.Ran or Result.Failed;

        internal static Run FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            var due = o.Read("due", Json.IsoDate) is { } d ? Second(d) : (DateTimeOffset?)null;
            var fire = o.Read("fire", Json.IsoDate) is { } f ? Second(f) : (DateTimeOffset?)null;
            var result = RawValue.Parse<Result>(o.Need("result", Json.Text)) ?? Result.Unknown;
            if (!(due is not null && fire is not null || result == Result.Doubt && due is null && fire is null))
                throw new DecodeException("a run needs a planned time and a fire");
            var id = o.Need("id", Json.Guid);
            if (!o.Need("id", Json.Text).Equals(id.ToString("D"), StringComparison.OrdinalIgnoreCase)) throw new DecodeException("a run needs a plain id"); // .NET also reads spaces around it
            return new(id, o.Need("reminder", Json.Text), due, fire,
                Second(o.Need("at", Json.IsoDate)), o.Need("by", Json.Word<Actor>), result);
        }

        internal JsonObject ToJson() => Json.Object(("id", Id.Upper()), ("reminder", Reminder),
            ("due", Due?.Iso()), ("fire", Fire?.Iso()), ("at", At.Iso()), ("by", By.Raw()), ("result", Result.Raw()));
    }

    internal const int CurrentVersion = 1;
    internal int Version { get; private init; } = CurrentVersion;
    internal ValueList<Run> Runs { get; private init; } = [];
    internal ValueMap<string, string> Series { get; private init; } = [];

    internal static RunRecord FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        if (o.ContainsKey("reminders")) throw new ReminderFile.ForeignFile();
        var version = o.Need("version", Json.Int);
        if (version == 0) return new() { Version = 0 };
        if (version > CurrentVersion) throw new ReminderFile.TooNew(version);
        if (version != CurrentVersion) throw new DecodeException("not a supported run record");
        var runs = o.Need("runs", x => Json.List(x, Run.FromJson));
        if (runs.Select(r => r.Id).Distinct().Count() != runs.Count) throw new DecodeException("duplicate run id");
        return new() { Runs = runs, Series = o.Need("series", x => Json.Map(x, Json.Text)) };
    }

    internal JsonObject ToJson() => Json.Object(("version", Version), ("runs", Json.Array(Runs.Select(r => r.ToJson()))),
        ("series", Json.Map(Series, x => x)));

    internal static DateTimeOffset Second(DateTimeOffset time) =>
        DateTimeOffset.FromUnixTimeSeconds((time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerSecond);

    internal string Root(string id) => Series.Find(id) ?? id;

    private IEnumerable<Run> Matching(Reminder r, Guid? except = null)
    {
        var root = Root(r.Id);
        return Runs.Where(run => run.Id != except && Root(run.Reminder) == root);
    }

    internal bool Blocks(Reminder r, Guid? except = null) => Blocks(r, Matching(r, except).Reverse().ToArray());

    internal bool BlockedByDoubt(Reminder r)
    {
        var entries = Matching(r).Reverse().ToArray();
        return entries.Any(run => run.Result == Result.Doubt) &&
            Blocks(r, entries) && !Blocks(r, entries.Where(run => run.Result != Result.Doubt).ToArray());
    }

    private static bool Blocks(Reminder r, Run[] entries)
    {
        var due = Second(r.DueAt);
        var fire = Second(r.FireAt);
        var clicked = false;
        foreach (var run in entries)
        {
            if (run.Due is null && !clicked || run.Due == due && (due == fire || run.Fire == fire)) return true;
            if (run.AnswersDoubt) clicked = true;
        }
        return Interruption(due, entries) is not null;
    }

    internal Result? Interruption(Reminder r) => Interruption(Second(r.DueAt), Matching(r).Reverse());

    private static Result? Interruption(DateTimeOffset due, IEnumerable<Run> newestFirst)
    {
        foreach (var run in newestFirst)
        {
            if (run.Due != due) continue;
            if (run.Result is Result.Missed or Result.Unknown) return run.Result;
            if (run.Result is Result.Ran or Result.Failed) return null;
        }
        return null;
    }

    private static bool Spent(Run run) => run.Result is Result.Started or Result.Ran or Result.Failed or Result.Unknown;

    internal bool IsSpent(Reminder r) => Matching(r).Any(run => run.Due == Second(r.DueAt) && Spent(run));

    internal ValueList<DateTimeOffset> SpentSlots(Reminder r, DateTimeOffset before, TimeZoneInfo? calendar = null)
    {
        if (r.Repeating is not { } repeat) return [];
        var due = Second(r.DueAt);
        var end = Second(before);
        return Matching(r).Where(Spent).Select(run => run.Due!.Value).Distinct()
            .Where(time => time > due && time < end && repeat.Latest(due, time, calendar) is { } slot && Second(slot) == time)
            .Order().ToValueList();
    }

    internal RunRecord Begin(Reminder r, Actor by, Result result, DateTimeOffset at, out Guid id)
    {
        id = Guid.NewGuid();
        return this with { Runs = Runs.Add(new(id, r.Id, Second(r.DueAt), Second(r.FireAt), Second(at), by, result)) };
    }

    internal RunRecord End(Guid id, Result? result)
    {
        var i = Runs.FindIndex(run => run.Id == id);
        if (i < 0) return this;
        return this with { Runs = result is { } outcome ? Runs.SetItem(i, Runs[i] with { Result = outcome }) : Runs.RemoveAt(i) };
    }

    internal bool IsWaiting(Guid id, Reminder r) => Runs.Any(run => run.Id == id && run.WaitsFor(r));

    internal RunRecord DiscardWaiting(Func<Run, bool> discard) => this with
    {
        Runs = Runs.RemoveAll(run => run.Result == Result.Waiting && discard(run)),
    };

    internal RunRecord EndWaiting(Guid id) => Runs.Any(run => run.Id == id && run.Result == Result.Waiting) ? End(id, null) : this;

    internal RunRecord Lost(IEnumerable<Reminder> reminders) => this with
    {
        Runs = Runs.AddRange(reminders.Select(r => new Run(Guid.NewGuid(), r.Id, null, null, Second(r.DueAt), Actor.App, Result.Doubt))),
    };

    internal RunRecord MovedOver(JsonNode? source)
    {
        var record = this;
        if (source.At("reminders") is not JsonArray rows) return record;
        foreach (var row in rows.OfType<JsonObject>())
        {
            if (row.Try("id", Json.Text) is not { } id || row.Try("dueAt", Json.IsoDate) is not { } due) continue;
            var r = new Reminder(id, "", due, due, "") { SnoozedUntil = row.Try("snoozedUntil", Json.IsoDate) };
            var planned = r with { SnoozedUntil = null };
            var launched = row.Try("launchedAt", Json.IsoDate);
            var handled = row.Try("handledAt", Json.IsoDate);
            var auto = row.Try("auto", Json.Flag) == true;
            var closedByLaunch = (row.Try("status", Json.Word<ReminderStatus>) ?? ReminderStatus.Scheduled) != ReminderStatus.Scheduled &&
                row.Try("closedBy", Json.Text) == "launch";
            var lastRunFor = row.Try("lastRunFor", Json.IsoDate);
            if (closedByLaunch) Add(r, Result.Ran, launched ?? row.Try("closedAt", Json.IsoDate) ?? due);
            if (lastRunFor is { } fire && fire >= due) Add(r with { SnoozedUntil = fire }, Result.Ran, fire);
            var times = row.Try("ranTimes", x => Json.List(x, Json.IsoDate));
            if (times is not null)
                foreach (var time in times)
                {
                    Add(planned with { DueAt = time }, Result.Ran, time);
                    if (Second(time) == Second(r.FireAt) && Second(time) != Second(due)) Add(r, Result.Doubt, time);
                }
            if (launched is { } launch && launch >= due) Add(launch >= r.FireAt ? r : planned, Result.Ran, launch);
            if (row.Try("lastRunAt", Json.IsoDate) is { } last && last >= due)
                Add(last >= r.FireAt ? r : planned, (row.Try("exitStatus", Json.Long) ?? 0) == 0 ? Result.Ran : Result.Failed, last);
            Result? claim = row.Try("claim", Json.Text) switch
            {
                "running" => Result.Started, "waiting" => Result.Waiting, "missed" => Result.Missed, "unknown" => Result.Unknown, _ => null,
            };
            if (claim is { } old) Add(r, old, handled ?? r.FireAt);
            if (row.ContainsKey("claim") && claim is null || row.ContainsKey("lastRunFor") && lastRunFor is null ||
                row.ContainsKey("ranTimes") && times is null || !closedByLaunch && launched < due || auto && handled >= due)
                Add(planned, Result.Doubt, due);
            if (auto && r.SnoozedUntil is not null && handled >= r.FireAt) Add(r, Result.Doubt, handled.Value);
        }
        return record;

        void Add(Reminder r, Result result, DateTimeOffset at) => record = record.Begin(r, Actor.App, result, at, out _);
    }

    internal RunRecord CutOff(IReadOnlySet<Guid> except) => this with
    {
        Runs = Runs.Select(run => except.Contains(run.Id) ? run : run.Result switch
        {
            Result.Waiting => run with { Result = Result.Missed },
            Result.Started => run with { Result = Result.Unknown },
            _ => run,
        }).ToValueList(),
    };

    internal RunRecord Follow(string child, string parent) => this with { Series = Series.SetItem(child, Root(parent)) };

    internal RunRecord Prune(IReadOnlyList<Reminder> reminders, DateTimeOffset now)
    {
        var cutoff = Second(now.AddDays(-31));
        var bySeries = reminders.ToLookup(r => Root(r.Id));
        var clicked = new HashSet<string>();
        var answered = new HashSet<Guid>();
        foreach (var run in Runs.Reverse())
        {
            var root = Root(run.Reminder);
            if (run.Due is null && clicked.Contains(root)) answered.Add(run.Id);
            if (run.AnswersDoubt) clicked.Add(root);
        }
        var runs = Runs.RemoveAll(run => answered.Contains(run.Id) ||
            run.Due is { } due && due < cutoff && run.Fire < cutoff && run.At < cutoff &&
            !bySeries[Root(run.Reminder)].Any(r => Second(r.DueAt) == due || r.Repeating is not null && r.DueAt < due));
        var ids = reminders.Select(r => r.Id).Concat(runs.Select(run => run.Reminder)).ToHashSet(StringComparer.Ordinal);
        return this with { Runs = runs, Series = Series.Where(link => ids.Contains(link.Key)).ToValueMap() };
    }
}
