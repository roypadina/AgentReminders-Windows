namespace AgentReminders;

internal enum Tone { Turn, Fix, Waiting, Done, Quiet, News }
internal enum ActionKind
{
    None, Run, StartNewSession, Done, Dismiss, DismissAll, Snooze, SnoozeOptions, Details, CopyForAgent,
    Close, PreviewClose, Output, New, OpenMain, Pause, ResumeAlerts, Reopen, Edit, CopyID, Delete,
    Undo, Redo, Save, Duplicate, Settings, Guide, WhatsNew, Update, Report, RequestFeature, About, Support, Exit, SetUpAgents,
}

internal enum ButtonDisplay { Title, Icon, TitleAndIcon }

internal sealed record ActionButton(string Label, ActionKind Kind, bool Enabled = true, bool Busy = false,
    string? Short = null, bool Prominent = false, string? Tip = null, ValueList<MenuEntry>? Menu = null,
    string? Symbol = null, ButtonDisplay Display = ButtonDisplay.Title);
internal sealed record Pill(string Label, Tone Tone, string? Short = null, string? Symbol = null);
internal sealed record CardContent(string State, string Title, Tone Tone, string Symbol, string? Place = null,
    string? When = null, string? Subtitle = null, string? Quote = null, string? Headline = null,
    ActionButton? Primary = null, ValueList<ActionButton>? Actions = null, ActionButton? Close = null)
{
    internal IEnumerable<ActionButton> Buttons => (Primary is null ? Enumerable.Empty<ActionButton>() : [Primary]).Concat(Actions ?? []);
}

internal static class NotificationContent
{
    internal static CardContent Card(Store store, AlertItem item, PopupStyle style, bool row = false)
    {
        var oneLine = row || style == PopupStyle.Hairline;
        var content = item.Kind switch
        {
            NoticeKind.Reminder when item.Reminder is { } r => Due(store, r, oneLine),
            NoticeKind.Ran when item.Reminder is { } r => Ran(store, r, oneLine),
            NoticeKind.Mark when item.Reminder is { } r && item.Mark is { } mark => Mark(r, mark),
            NoticeKind.Note => new CardContent("File problem", item.Title ?? "", Tone.Fix, "exclamationmark.triangle",
                item.File ?? "reminders.json", Quote: item.Text, Close: new("Dismiss", ActionKind.Close, Tip: "Dismiss this note")),
            NoticeKind.Preview when item.Preview is { } @case => Preview(@case),
            _ => new CardContent("", "", Tone.Quiet, "bell"),
        };
        if (row || item.Kind == NoticeKind.Mark) return content;
        return style == PopupStyle.Capsule
            ? content with { Headline = content.Title, Title = content.Place ?? "", Place = null, Subtitle = Look.Line(content.When, content.Subtitle) }
            : content with { Headline = content.Title, Title = "" };
    }

    internal static CardContent Block(IReadOnlyCollection<PopupRow> rows)
    {
        var due = rows.Count(r => r.Item.Kind == NoticeKind.Reminder);
        return new(due == 0 ? $"{rows.Count} notices" : due == 1 ? "1 reminder due" : $"{due} reminders due", "",
            due == 0 ? Tone.News : Tone.Turn, "bell.badge", Primary: new("Open Agent Reminders", ActionKind.OpenMain, Prominent: true),
            Close: new("Dismiss All", ActionKind.DismissAll, rows.All(r => r.Content.Close?.Enabled != false),
                Tip: "Dismiss every reminder here: they will not happen. Reopen them from Dismissed."));
    }

    private static CardContent Due(Store store, Reminder r, bool oneLine)
    {
        var failure = store.Failures.GetValueOrDefault(r.Id);
        var busy = store.Launching.Contains(r.Id);
        var allowed = !store.ChangesOff;
        var run = r.Effective;
        var late = store.LateNote(r);
        var (word, symbol, tone) = State(PopupStyles.Of(r, store.Now), r.SnoozedUntil is not null);
        if (failure is not null)
            (word, symbol, tone) = failure.Automatic ? ("Automatic run failed", "bolt.trianglebadge.exclamationmark", Tone.Fix)
                : (Look.Failed(run).Label, "exclamationmark.triangle", Tone.Fix);
        else if (late is not null)
            (word, symbol) = r.AppliedRule is not null ? ("Late", "clock.badge.exclamationmark") : ("Not run automatically", "bolt.slash");
        var plain = run.Action == ReminderAction.Remind;
        var done = new ActionButton("Done", ActionKind.Done, allowed, Short: plain ? "Done" : null, Prominent: plain, Tip: "Mark as Done: it happened");
        var primary = plain ? done : RunButton(store, r);
        var actions = new List<ActionButton>();
        if (failure?.Output is not null) actions.Add(new("Show Output", ActionKind.Output, Tip: "Open the command's output"));
        if (failure?.Error?.OffersNewSession == true) actions.Add(new("Start New Session", ActionKind.StartNewSession, allowed && !busy,
            Tip: "Start a new session with the same prompt"));
        actions.Add(new("Snooze", ActionKind.Snooze, allowed, Tip: $"Snooze for {store.DefaultSnooze.Title().ToLowerInvariant()}"));
        actions.Add(new("Snooze Options", ActionKind.SnoozeOptions, allowed, Tip: "Snooze until another time", Menu: Menus.Snooze(allowed, true)));
        if (!plain) actions.Add(done);
        actions.Add(new("Details", ActionKind.Details, Tip: "Show the reminder and its full prompt"));
        var copied = store.CopiedForAgent == r.Id && store.Feedback == Store.CopyFeedback.Popup;
        actions.Add(new(copied ? "Copied" : Store.CopyForAgentTitle, ActionKind.CopyForAgent, store.CanCopyForAgent(r.Id),
            Tip: Store.CopyForAgentTip, Symbol: copied ? "checkmark" : "doc.on.doc", Display: ButtonDisplay.Icon));
        return new(word, r.Title, tone, symbol, oneLine ? Look.Summary(run, store.Home) : Look.Runs(run, store.Home),
            Look.DueLine(r, store.Now), oneLine ? null : Look.Line(r.SessionName, plain && r.SessionName is not null ? Look.BaseName(Look.OriginFolder(r, store.Home)) : null),
            Look.Join("\n", failure?.Message ?? late, plain ? run.Notes : null), Primary: primary, Actions: actions.ToValueList(),
            Close: new("Dismiss Reminder", ActionKind.Dismiss, allowed && !busy, Tip: "Dismiss Reminder: it will not happen"));
    }

    internal static ActionButton RunButton(Store store, Reminder r, bool shortTitle = false, bool prominent = true)
    {
        var run = r.Effective;
        var command = run.Action == ReminderAction.Command;
        var busy = store.Launching.Contains(r.Id) || store.RunningAutomatically(r.Id);
        var failed = store.Failures.ContainsKey(r.Id);
        var again = command ? "Run Again" : "Try Again";
        var starting = command ? "Running…" : "Starting…";
        var shortLabel = busy ? starting : failed ? again : Look.Primary(run, shortTitle: true);
        return new(shortTitle ? shortLabel : busy ? starting : failed ? again : Look.Primary(run), ActionKind.Run,
            !store.ChangesOff && !busy, busy, shortLabel, prominent, $"{Look.Primary(run)}: {Look.Context(run, store.Home)}");
    }

    private static CardContent Ran(Store store, Reminder r, bool oneLine)
    {
        var (word, symbol, tone) = State(PopupCase.RanAutomatically, snoozed: false);
        return new(r.AgentPhase is null ? word : "Automation ran", r.Title, tone, symbol,
            oneLine ? Look.Summary(r.Effective, store.Home) : Look.Runs(r.Effective, store.Home),
            r.LaunchedAt is { } at ? Remind.Label(at, store.Now, store.Calendar) : null,
            Look.Line(r.AgentPhase == Reminder.Phase.Ran ? "Waiting for the agent" : null, oneLine ? null : r.SessionName),
            Primary: store.OutputLog(r) is null ? null : new("Show Output", ActionKind.Output, Short: "Output", Prominent: true),
            Actions: [new("Details", ActionKind.Details, Tip: "Show the reminder")],
            Close: new("Close", ActionKind.Close, Tip: "Close this note"));
    }

    internal static string MarkWord(Reminder.AgentMark mark) => mark switch
    {
        Reminder.AgentMark.Seen => "Agent on it",
        Reminder.AgentMark.Done => "Done by agent",
        _ => "Dismissed by agent",
    };

    private static CardContent Mark(Reminder r, Reminder.AgentMark mark)
    {
        var (symbol, tone) = mark switch
        {
            Reminder.AgentMark.Seen => ("eye", Tone.Waiting),
            Reminder.AgentMark.Done => ("checkmark.circle", Tone.Done),
            _ => ("xmark.circle", Tone.Quiet),
        };
        return new(MarkWord(mark), r.Title, tone, symbol, Quote: r.AgentNote ?? Look.AgentWho(r),
            Close: new("Close", ActionKind.Close, Tip: "Close this note"));
    }

    private static CardContent Preview(PopupCase @case)
    {
        var (word, symbol, tone) = State(@case, snoozed: true);
        var ran = @case == PopupCase.RanAutomatically;
        var buttons = new List<ActionButton>();
        if (!ran)
        {
            buttons.Add(new("Snooze", ActionKind.PreviewClose, Tip: "Preview: closes it"));
            buttons.Add(new("Snooze Options", ActionKind.SnoozeOptions, Tip: "Preview: closes it",
                Menu: Remind.Snooze.Select(o => new MenuEntry(o.Title(), ActionKind.PreviewClose)).ToValueList()));
            buttons.Add(new("Done", ActionKind.PreviewClose, Tip: "Preview: closes it"));
        }
        buttons.Add(new("Details", ActionKind.PreviewClose, Tip: "Preview: closes it"));
        return new(word, ran ? "Back up the notes folder" : "Check the deploy soak on staging", tone, symbol,
            ran ? "Run robocopy ~/Notes/ ~/Backups/Notes/ · ~/Code/app" : "Resume Claude session 0f3c… · ~/Code/app",
            @case == PopupCase.Returned ? "was due 1h ago" : "now",
            Primary: new(ran ? "Show Output" : "Resume Session", ActionKind.PreviewClose, Short: ran ? "Output" : "Resume",
                Prominent: true, Tip: "Preview: closes it"), Actions: buttons.ToValueList(),
            Close: new("Close Preview", ActionKind.PreviewClose, Tip: "Close the preview"));
    }

    private static (string Word, string Symbol, Tone Tone) State(PopupCase @case, bool snoozed) => @case switch
    {
        PopupCase.Due => ("Reminder due", "clock.arrow.circlepath", Tone.Turn),
        PopupCase.Returned when snoozed => ("Back from snooze", "arrow.uturn.backward.circle", Tone.Turn),
        PopupCase.Returned => ("Still due", "exclamationmark.circle", Tone.Turn),
        _ => ("Ran automatically", "bolt.circle", Tone.News),
    };
}
