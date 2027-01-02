using System.Text.Json.Nodes;

namespace AgentReminders;

/// <summary>The record beside the old marks. Array order is the order of attempts, even when the clock goes back.</summary>
internal sealed record RunRecord
{
    internal enum Result { Waiting, Started, Ran, Failed, Missed, Unknown, Doubt }
    internal enum Actor { App, User }

    internal sealed record Run(Guid Id, string Reminder, string Series, DateTimeOffset? Due, DateTimeOffset? Fire,
        DateTimeOffset At, Actor By, Result Result)
    {
        internal static Run FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            var due = o.Read("due", Json.IsoDate)?.WholeSecond();
            var fire = o.Read("fire", Json.IsoDate)?.WholeSecond();
            var result = RawValue.Parse<Result>(o.Need("result", Json.Text)) ?? Result.Unknown;
            if (!(due is not null && fire is not null || result == Result.Doubt && due is null && fire is null))
                throw new DecodeException("a run needs a planned time and a fire");
            var id = o.Need("id", Json.Guid);
            if (!o.Need("id", Json.Text).Equals(id.ToString("D"), StringComparison.OrdinalIgnoreCase)) throw new DecodeException("a run needs a plain id"); // .NET also reads spaces around it
            return new(id, o.Need("reminder", Json.Text), o.Need("series", Json.Text), due, fire,
                o.Need("at", Json.IsoDate).WholeSecond(), o.Need("by", Json.Word<Actor>), result);
        }

        internal JsonObject ToJson() => Json.Object(("id", Id.Upper()), ("reminder", Reminder), ("series", Series),
            ("due", Due?.Iso()), ("fire", Fire?.Iso()), ("at", At.Iso()), ("by", By.Raw()), ("result", Result.Raw()));
    }

    internal const int CurrentVersion = 0;
    internal ValueList<Run> Runs { get; private init; } = [];
    internal ValueMap<string, string> Series { get; private init; } = [];

    internal static RunRecord FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        if (o.Need("version", Json.Int) != CurrentVersion || o.ContainsKey("reminders"))
            throw new DecodeException("not a supported run record");
        var runs = o.Need("runs", x => Json.List(x, Run.FromJson));
        if (runs.Select(r => r.Id).Distinct().Count() != runs.Count) throw new DecodeException("duplicate run id");
        return new() { Runs = runs, Series = o.Need("series", x => Json.Map(x, Json.Text)) };
    }

    internal JsonObject ToJson() => Json.Object(("version", CurrentVersion), ("runs", Json.Array(Runs.Select(r => r.ToJson()))),
        ("series", Json.Map(Series, x => x)));

    private string Root(string id) => Series.Find(id) ?? id;

    private IEnumerable<Run> Matching(Reminder r, Guid? except = null)
    {
        var root = Root(r.Id);
        return Runs.Where(run => run.Id != except && run.Series == root);
    }

    internal bool Blocks(Reminder r, Guid? except = null)
    {
        var due = r.DueAt.WholeSecond();
        var fire = r.FireAt.WholeSecond();
        var entries = Matching(r, except).Reverse().ToArray();
        var clicked = false;
        foreach (var run in entries)
        {
            if (run.Due is null && !clicked || run.Due == due && (due == fire || run.Fire == fire)) return true;
            if (run.By == Actor.User) clicked = true;
        }
        return Interruption(due, entries) is not null;
    }

    internal Result? Interruption(Reminder r) => Interruption(r.DueAt.WholeSecond(), Matching(r).Reverse());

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

    internal bool IsSpent(Reminder r) => Matching(r).Any(run => run.Due == r.DueAt.WholeSecond() && Spent(run));

    internal ValueList<DateTimeOffset> SpentSlots(Reminder r, DateTimeOffset before, TimeZoneInfo? calendar = null)
    {
        if (r.Repeating is not { } repeat) return [];
        var due = r.DueAt.WholeSecond();
        var end = before.WholeSecond();
        return Matching(r).Where(Spent).Select(run => run.Due!.Value).Distinct()
            .Where(time => time > due && time < end && repeat.Latest(due, time, calendar)?.WholeSecond() == time)
            .Order().ToValueList();
    }

    internal RunRecord Begin(Reminder r, Actor by, Result result, DateTimeOffset at, out Guid id)
    {
        id = Guid.NewGuid();
        return this with { Runs = Runs.Add(new(id, r.Id, Root(r.Id), r.DueAt.WholeSecond(), r.FireAt.WholeSecond(),
            at.WholeSecond(), by, result)) };
    }

    internal RunRecord End(Guid id, Result? result)
    {
        var i = Runs.FindIndex(run => run.Id == id);
        if (i < 0) return this;
        var run = Runs[i];
        var runs = result is { } outcome ? Runs.SetItem(i, run with { Result = outcome }) : Runs.RemoveAt(i);
        if (run.By == Actor.User && result is Result.Ran or Result.Failed)
        {
            // An answered click resolves earlier uncertainty about the whole series.
            var resolved = Runs.Slice(0, i).Where(old => old.Series == run.Series && old.Due is null).Select(old => old.Id).ToHashSet();
            if (resolved.Count != 0) runs = runs.RemoveAll(old => resolved.Contains(old.Id));
        }
        return this with { Runs = runs };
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
        var cutoff = now.AddDays(-31).WholeSecond();
        var bySeries = reminders.ToLookup(r => Root(r.Id));
        var runs = Runs.RemoveAll(run => run.Due is { } due && due < cutoff && run.Fire < cutoff && run.At < cutoff &&
            !bySeries[run.Series].Any(r => r.DueAt.WholeSecond() == due || r.Repeating is not null && r.DueAt < due));
        var ids = reminders.Select(r => r.Id).Concat(runs.Select(run => run.Reminder)).ToHashSet(StringComparer.Ordinal);
        return this with { Runs = runs, Series = Series.Where(link => ids.Contains(link.Key)).ToValueMap() };
    }
}
