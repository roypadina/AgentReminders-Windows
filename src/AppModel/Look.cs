namespace AgentReminders;

internal static class Look
{
    internal const uint LightAccent = 0x9E1A7C, DarkAccent = 0xFF8AD4;
    internal static string? Join(string separator, params string?[] parts) =>
        string.Join(separator, parts.Where(p => !string.IsNullOrEmpty(p))) is { Length: > 0 } text ? text : null;
    internal static string? Line(params string?[] parts) => Join(" · ", parts);
    internal static string BaseName(string path) => Paths.Parts(path).LastOrDefault() ?? "";
    internal static string Folder(Reminder r, string home) => Abbreviate(r.Cwd ?? "", home);
    internal static string OriginFolder(Reminder r, string home) => Abbreviate(r.OriginCwd ?? r.Cwd ?? "", home);
    internal static string Abbreviate(string path, string home)
    {
        if (home.Length == 0 || path.Length == 0) return path;
        var root = Path.TrimEndingDirectorySeparator(home);
        if (Paths.Same(path, root)) return "~";
        return path.Length > root.Length && Paths.Inside(path, root) ? "~" + path[root.Length..] : path;
    }
    internal static string Primary(Reminder r, bool shortTitle = false) => r.Action switch
    {
        ReminderAction.Resume => shortTitle ? "Resume" : "Resume Session",
        ReminderAction.New => shortTitle ? "Start" : "Start Session",
        ReminderAction.Command => shortTitle ? "Run" : "Run Command",
        _ => "Done",
    };
    internal static string ActionLabel(Reminder r) => r.Action switch
    {
        ReminderAction.Resume => "Resumes a session",
        ReminderAction.New => "Starts a session",
        ReminderAction.Command => "Runs a command",
        _ => "Reminder only",
    };
    internal static string Symbol(Reminder r) => r.Action switch
    {
        ReminderAction.Resume => "arrow.uturn.backward",
        ReminderAction.New => "plus.bubble",
        ReminderAction.Command => "terminal",
        _ => "bell",
    };
    internal static string ActionText(Reminder r) => r.Action switch
    {
        ReminderAction.Resume => $"Resume {r.Agent.Title()} {Text.Prefix(r.SessionID ?? "", 4)}…",
        ReminderAction.New => $"New {r.Agent.Title()} session",
        ReminderAction.Command => "Run a command",
        _ => "Reminder only",
    };
    internal static string ListLine(Reminder r, string home) =>
        Line(ActionText(r), r.SessionName ?? (r.CreatedBy == "user" ? "by you" : "by agent"), BaseName(OriginFolder(r, home))) ?? "";
    internal static string Summary(Reminder r, string home) => r.Action == ReminderAction.Command ? Context(r, home) : ListLine(r, home);
    internal static string Context(Reminder r, string home)
    {
        if (r.Action != ReminderAction.Remind) return Line(Runs(r, home), r.SessionName) ?? "";
        var notes = FirstLine(r.Notes, "Reminder only");
        return r.SessionName is null ? notes : Line(r.SessionName, BaseName(OriginFolder(r, home)), notes) ?? "";
    }
    internal static string Runs(Reminder r, string home) => r.Action switch
    {
        ReminderAction.Resume => $"Resume {r.Agent.Title()} session {Text.Prefix(r.SessionID ?? "", 4)}… · {Folder(r, home)}",
        ReminderAction.New => $"New {r.Agent.Title()} session · {Folder(r, home)}",
        ReminderAction.Command => $"Run {FirstLine(r.Command, "")} · {Folder(r, home)}",
        _ => "Reminder only",
    };
    private static string FirstLine(string text, string fallback) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? fallback;
    internal static string AgentWho(Reminder r)
    {
        if (r.AgentBy is not { } by) return "The agent";
        if (by == r.LaunchedSessionID || by == r.SessionID || by == r.OriginSessionID) return r.SessionName ?? "The agent";
        return Text.Count(by) > 8 && LaunchPlanner.IsValidSessionID(by) ? $"Agent session {Text.Prefix(by, 8)}…" : by;
    }
    internal static string? AgentLine(Reminder r)
    {
        var note = r.AgentNote is null ? "" : $": {r.AgentNote}";
        return r.AgentPhase switch
        {
            Reminder.Phase.Started => "Session started · waiting for the agent",
            Reminder.Phase.Ran => "Automation ran · waiting for the agent",
            Reminder.Phase.Seen => $"Agent on it ({AgentWho(r)}){note}",
            Reminder.Phase.Done => $"Done by agent ({AgentWho(r)}){note}",
            _ => null,
        };
    }
    internal static string DueLine(Reminder r, DateTimeOffset now) =>
        now.Since(r.FireAt) < 60 ? "now" : $"was due {When.FiresIn(now, r.FireAt)} ago";
    internal static string? Extras(Reminder r) => Line(r.CloseWhenDone ? "closes when done" : null, r.Auto ? "Automatic" : null,
        r.Repeating is { } series ? char.ToUpper(series.Title[0], System.Globalization.CultureInfo.CurrentCulture) + series.Title[1..] : null);
    internal static Tone Role(ReminderState state, bool failed = false) => state switch
    {
        ReminderState.Due => failed ? Tone.Fix : Tone.Turn,
        ReminderState.Upcoming or ReminderState.Snoozed => Tone.Waiting,
        ReminderState.Done => Tone.Done,
        _ => Tone.Quiet,
    };
    internal static Pill Failed(Reminder r) => new(r.Action == ReminderAction.Command ? "Run failed" : "Launch failed", Tone.Fix, "Failed", "exclamationmark.triangle");
    internal static Pill? AgentPill(Reminder r) => r.AgentPhase switch
    {
        Reminder.Phase.Ran => new("Automation ran", Tone.Waiting, Symbol: "bolt.circle"),
        Reminder.Phase.Seen => new("Agent on it", Tone.Waiting, Symbol: "eye"),
        Reminder.Phase.Done => new("Agent done", Tone.Done, Symbol: "checkmark.circle"),
        _ => null,
    };
}
