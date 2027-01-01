namespace AgentReminders;

internal sealed record HeaderChip(string Label, int Count, Tone Tone);
internal sealed record PanelHeader(string Sentence, ValueList<HeaderChip> Chips, string? Paused);
internal sealed record PanelFact(string Label, string Value);
internal sealed record PanelRow(ReminderRow Row, string StatusSymbol, ActionButton Action, ActionButton? Done, string? Step, bool Expanded,
    ValueList<PanelFact> Facts, ValueList<MenuEntry> Menu, ValueList<ActionButton> Details);
internal sealed record PanelContent(PanelHeader Header, ValueList<PanelRow> Due, ValueList<ReminderRow> Upcoming, int UpcomingCount, int MoreUpcoming,
    string? UndoLine, string? CopyConfirmation, string? FileProblem, EmptyList? Empty);

internal sealed class StatusPanelView
{
    internal string? ExpandedID { get; private set; }

    internal void Toggle(string id) => ExpandedID = ExpandedID == id ? null : id;
    internal void Hide() => ExpandedID = null;
    internal PanelContent Content(Store store)
    {
        var due = store.Due.ToArray();
        var upcoming = store.Upcoming.ToArray();
        if (!due.Any(r => r.Id == ExpandedID)) ExpandedID = null;
        var failed = due.Count(r => store.Failures.ContainsKey(r.Id));
        var total = due.Length + upcoming.Length;
        var sentence = total == 0 ? "Nothing open" : due.Length == 0 ? "Nothing needs you" :
            $"{due.Length} of {total} {(due.Length == 1 ? "needs" : "need")} you";
        var header = new PanelHeader(sentence,
            [new("failed", failed, Tone.Fix), new("due", due.Length - failed, Tone.Turn), new("upcoming", upcoming.Length, Tone.Waiting)],
            store.IsPaused ? $"Paused until {Remind.Label(store.PausedUntil!.Value, store.Now, store.Calendar)}" : null);
        var rows = due.Select((r, i) => DueRow(store, r, i == 0, r.Id == ExpandedID)).ToValueList();
        var next = upcoming.Take(5).Select(r => MainView.Row(store, r, false) with
        {
            Place = Look.Summary(r.Effective, store.Home),
            Kind = r.SnoozedUntil is not null ? "Snoozed" : Look.ActionLabel(r),
        }).ToValueList();
        return new(header, rows, next, upcoming.Length, Math.Max(0, upcoming.Length - 5), store.UndoLine,
            store.UndoRefusal ?? (store.UndoLine is null && store.Feedback == Store.CopyFeedback.Menu ? Store.CopyForAgentConfirmation : null),
            FileBanner(store), total == 0 ? new("No reminders", "Your agents add them with agent-reminders add, or add one yourself.",
                [new("New Reminder", ActionKind.New, !store.ChangesOff)]) : null);
    }

    internal static string? FileBanner(Store store) => store.FileProblem is not { } warning ? null : store.ChangesOff
        ? $"Changes are off: {warning.TrimEnd('.')}. Fix the reminders file, then quit and reopen Agent Reminders." : warning;

    private static PanelRow DueRow(Store store, Reminder r, bool first, bool expanded)
    {
        var run = r.Effective;
        var plain = run.Action == ReminderAction.Remind;
        var failure = store.Failures.GetValueOrDefault(r.Id);
        var pending = store.PendingResultMessage(r.Id);
        var late = store.LateNote(r);
        var when = Look.DueLine(r, store.Now);
        var ago = when == "now" ? when : when[8..];
        var (pill, statusSymbol) = (pending, failure, late) switch
        {
            (not null, _, _) => (new Pill("Saving result", Tone.Waiting), "hourglass"),
            (_, not null, _) => (Look.Failed(run) with { Short = null }, "exclamationmark.triangle"),
            (_, _, not null) => (new Pill(late, Tone.Turn), "clock.badge.exclamationmark"),
            _ => (new Pill(when == "now" ? "Due now" : "Was" + when[3..], Tone.Turn), "bell.badge"),
        };
        var row = new ReminderRow(r.Id, r.Title, Look.ActionLabel(run), Look.Symbol(run), failure is null ? Tone.Turn : Tone.Fix,
            failure is not null || late is not null ? ago : "", failure is not null || plain && r.Notes.Length > 0 ? null : Look.Summary(run, store.Home),
            pending ?? failure?.Message ?? (plain && r.Notes.Length > 0 ? Look.Line(Look.Extras(r), Look.Context(run, store.Home)) : Look.Extras(r)),
            [pill], Strong: true);
        var step = pending ?? (failure is not null ? run.Action == ReminderAction.Command ? "See what went wrong, then run it again" : "Try again, or look at it in the window"
            : run.Action switch
            {
                ReminderAction.Resume => $"Let {run.Agent.Title()} pick it up again",
                ReminderAction.New => $"Let {run.Agent.Title()} start on it",
                ReminderAction.Command => "Run the command",
                _ => "Do it, then mark it done",
            });
        var done = new ActionButton("Done", ActionKind.Done, !store.ChangesOff, Prominent: plain && first,
            Tip: "Mark as Done: it happened", Symbol: "checkmark");
        var action = plain ? done : NotificationContent.RunButton(store, r, shortTitle: true, prominent: first) with
        {
            Symbol = store.Launching.Contains(r.Id) || store.RunningAutomatically(r.Id) ? "hourglass"
                : failure is not null ? "arrow.clockwise" : "play.fill",
        };
        var facts = new PanelFact?[] { failure is null ? null : new("Failed", failure.Message), late is null ? null : new("Late", late),
            new("Due", when == "now" ? "Now" : Remind.Label(r.FireAt, store.Now, store.Calendar)),
            new(plain ? "Notes" : "Runs", plain && r.Notes.Length > 0 ? r.Notes : Look.Context(run, store.Home)) }.OfType<PanelFact>().ToValueList();
        return new(row, statusSymbol, action,
            plain ? null : done, first ? step : null, expanded, facts, Menus.Reminder(store, r, primary: false),
            [new("Show Details", ActionKind.Details), new("Snooze", ActionKind.Snooze, !store.ChangesOff),
             new("Dismiss", ActionKind.Dismiss, !store.ChangesOff)]);
    }
}
