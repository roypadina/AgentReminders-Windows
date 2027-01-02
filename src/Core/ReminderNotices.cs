using PadinaKit;

namespace AgentReminders;

internal static class ReminderNotices
{
    internal enum Origin { App, Cli, Clock, Undo }
    internal sealed record Change(NoticeEntry Entry, NoticeStep Step, bool StartsEntry = false);

    internal static string Seconds(DateTimeOffset time) => FormattableString.Invariant($"{(long)time.Unix()}");
    internal static Guid Id(Reminder r) => Id($"{r.Id}@{Seconds(r.DueAt)}");
    internal static Guid Id(string reference) => NoticeHistory.Id(reference);
    internal static (Guid Id, string At) Fire(Reminder r) => (Id(r), Seconds(r.FireAt));

    internal static string? HistoryPath(string? store)
    {
        if (store is null) return null;
        try
        {
            if (Reserved(store) || Reserved(AppHome.Resolved(store))) return null;
            var path = Path.Combine(Path.GetDirectoryName(store)!, "notices.jsonl");
            AppHome.Guard(path);
            return path;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return null; }

        static bool Reserved(string path) => Path.GetFileName(path).ToLowerInvariant() is
            "notices.jsonl" or "notices.jsonl.lock" or "notices.broken.jsonl";
    }

    internal static NoticeEntry Entry(Reminder r)
    {
        var action = r.Action switch
        {
            ReminderAction.Resume => $"Resume {r.Agent.Title()}",
            ReminderAction.New => $"Start {r.Agent.Title()}",
            ReminderAction.Command => "Run a command",
            _ => "Reminder only",
        };
        return new()
        {
            Id = Id(r), Kind = r.Action.Raw(), Title = r.Title,
            Place = string.IsNullOrEmpty(r.SessionName) ? action : $"{action} · {r.SessionName}",
            Refs = new Dictionary<string, string> { ["reminder"] = r.Id, ["due"] = Seconds(r.DueAt) },
        };
    }

    internal static IEnumerable<Change> Steps(IReadOnlyList<Reminder> old, IReadOnlyList<Reminder> next,
        Origin origin, DateTimeOffset now, AgentKind? caller = null)
    {
        var before = old.ToLookup(r => r.Id, StringComparer.Ordinal);
        if (origin == Origin.Undo)
        {
            var after = next.ToLookup(r => r.Id, StringComparer.Ordinal);
            foreach (var r in old.Concat(next).Where(r => before[r.Id].FirstOrDefault() != after[r.Id].FirstOrDefault()).DistinctBy(Id))
                yield return new(Entry(r), new(now, NoticeWhat.Acted, NoticeWho.You, "undone"));
            yield break;
        }

        var actor = Who("", origin);
        foreach (var r in next)
        {
            if (before[r.Id].FirstOrDefault() is not { } previous || previous == r) continue;
            var moved = Id(previous) != Id(r);
            if (moved)
                yield return origin == Origin.Clock
                    ? new(Entry(previous), new(now, NoticeWhat.Replaced, NoticeWho.Rule, "nextTime"))
                    : new(Entry(previous), new(now, NoticeWhat.Resolved, actor, "rescheduled"));
            else if (r.SnoozedUntil is { } until && until != previous.SnoozedUntil)
                yield return new(Entry(r), new(now, NoticeWhat.Snoozed, actor, Until: until));

            if (r.Status == ReminderStatus.Expired && r.ClosedBy == "rule" && (moved || previous.Status != r.Status))
            {
                yield return new(Entry(r), new(now, NoticeWhat.NotShown, NoticeWho.Rule, "expired"), true);
                continue;
            }

            // The launcher records its own result against the occurrence that actually ran.
            if (r.Status != previous.Status)
            {
                if (r.Status == ReminderStatus.Scheduled)
                    yield return new(Entry(r), new(now, NoticeWhat.Acted, actor, "reopened"));
                else if (r.Status == ReminderStatus.Dismissed)
                    yield return new(Entry(r), new(now, NoticeWhat.Dismissed, Who(r.ClosedBy, origin)));
                else if (r.Status == ReminderStatus.Done && r.AgentDoneAt is null && r.ClosedBy != "launch")
                    yield return new(Entry(r), new(now, NoticeWhat.Acted, Who(r.ClosedBy, origin), "done"));
            }
            foreach (var (code, at, oldAt) in new[] { ("seen", r.SeenAt, previous.SeenAt), ("done", r.AgentDoneAt, previous.AgentDoneAt) })
                if (at is not null && at != oldAt)
                {
                    var who = Who(r.AgentBy ?? "", origin);
                    yield return new(Entry(r), new(now, NoticeWhat.AgentMark, who, code, who == NoticeWho.Agent ? caller?.Title() : null));
                }
        }
    }

    private static string Who(string by, Origin origin) => by.ToLowerInvariant() switch
    {
        "rule" => NoticeWho.Rule,
        "cli" => NoticeWho.Elsewhere,
        "" or "user" or "launch" => origin == Origin.Cli ? NoticeWho.Elsewhere : NoticeWho.You,
        _ => NoticeWho.Agent,
    };

    internal static NoticeStep RunStarted(Reminder r, ReminderAction action, bool automatic, DateTimeOffset now) =>
        new(now, NoticeWhat.RunStarted, automatic ? NoticeWho.Rule : NoticeWho.You, action.Raw(), r.SessionName);

    internal static string FailureCode(LaunchError? error) => error?.Kind switch
    {
        LaunchError.Kinds.BadWorkingDirectory or LaunchError.Kinds.FolderGone => "folder",
        LaunchError.Kinds.BadSessionID or LaunchError.Kinds.SessionGone => "session",
        _ => "launcher",
    };

    internal static void Record(NoticeHistory history, Change change, bool synchronously = false)
    {
        if (change.StartsEntry)
        {
            var entry = change.Entry with { Steps = [change.Step] };
            if (synchronously) history.BeginNow(entry);
            else history.Begin(entry);
        }
        else if (synchronously) history.StepNow(change.Entry.Id, change.Step);
        else history.Step(change.Entry.Id, change.Step);
    }

    internal static IReadOnlyList<NoticeEntry> Remove(NoticeHistory history, IReadOnlySet<string> ids) =>
        history.Remove(entry => entry.Refs.TryGetValue("reminder", out var id) && ids.Contains(id));
}
