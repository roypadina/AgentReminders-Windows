namespace AgentReminders;

internal enum Tone { Turn, Fix, Waiting, Done, Quiet, News }
internal enum ActionKind
{
    None, Run, StartNewSession, Done, Dismiss, DismissAll, Snooze, SnoozeOptions, Details, CopyForAgent,
    Close, PreviewClose, Output, New, OpenMain, Pause, ResumeAlerts, Reopen, Edit, CopyID, Delete,
    Undo, Redo, Save, Duplicate, Settings, Guide, WhatsNew, Update, Report, RequestFeature, About, Support, Exit, SetUpAgents, History,
}

internal enum ButtonDisplay { Title, Icon, TitleAndIcon }

internal sealed record ActionButton(string Label, ActionKind Kind, bool Enabled = true, bool Busy = false,
    string? Short = null, bool Prominent = false, string? Tip = null, ValueList<MenuEntry>? Menu = null,
    string? Symbol = null, ButtonDisplay Display = ButtonDisplay.Title, ValueList<AlertItem>? Members = null);
internal sealed record Pill(string Label, Tone Tone, string? Short = null, string? Symbol = null);
internal sealed record CardContent(string State, string Title, Tone Tone, string Symbol, string? Place = null,
    string? When = null, string? Subtitle = null, string? Quote = null, string? Headline = null,
    ActionButton? Primary = null, ValueList<ActionButton>? Actions = null, ActionButton? Close = null, string? KindSymbol = null)
{
    internal IEnumerable<ActionButton> Buttons => (Primary is null ? Enumerable.Empty<ActionButton>() : [Primary]).Concat(Actions ?? []);
}

internal static class NotificationContent
{
    // Compare both the saved and effective actions: a late rule can change what a click runs.
    internal static bool Matches(Reminder shown, Reminder? current, ActionKind kind) =>
        current is not null && shown.Id == current.Id && shown.DueAt == current.DueAt && shown.FireAt == current.FireAt &&
        shown.Status == current.Status &&
        (kind is not (ActionKind.Run or ActionKind.StartNewSession) || shown.Notes == current.Notes) && (kind is not (ActionKind.Run or ActionKind.StartNewSession or ActionKind.Done or ActionKind.Dismiss)
            || shown.Title == current.Title && ActionOf(shown) == ActionOf(current) && ActionOf(shown.Effective) == ActionOf(current.Effective));

    private static (ReminderAction, string, string, string?, string?, AgentKind, string?, bool) ActionOf(Reminder r) =>
        (r.Action, r.Prompt, r.Command, r.Cwd, r.SessionID, r.Agent, r.ConfigDir, r.CloseWhenDone);

    internal static CardContent Card(Store store, AlertItem item, PopupStyle style, bool row = false)
    {
        var hairline = !row && style == PopupStyle.Hairline;
        var oneLine = row || hairline;
        var content = item.Kind switch
        {
            NoticeKind.Reminder when item.Reminder is { } r => Due(store, r, oneLine, hairline),
            NoticeKind.Ran when item.Reminder is { } r => Ran(store, r, oneLine, hairline),
            NoticeKind.Mark when item.Reminder is { } r && item.Mark is { } mark => Mark(r, mark),
            NoticeKind.Note => Note(item),
            NoticeKind.Preview when item.Preview is { } @case => Preview(@case, hairline),
            _ => new CardContent("", "", Tone.Quiet, "bell"),
        };
        if (row || item.Kind == NoticeKind.Mark) return content;
        return style == PopupStyle.Capsule
            ? content with { Headline = content.Title, Title = content.Place ?? "", Place = null, Subtitle = Look.Line(content.When, content.Subtitle) }
            : content with { Headline = content.Title, Title = "" };
    }

    private static CardContent Note(AlertItem item)
    {
        var fileProblem = item.File is "reminders.json" or "settings.json";
        return new(fileProblem ? "File problem" : "Reminder", item.Title ?? "", fileProblem ? Tone.Fix : Tone.News,
            fileProblem ? "exclamationmark.triangle" : "info.circle", item.File, Quote: item.Text,
            Close: new("Dismiss", ActionKind.Close, Tip: "Dismiss this note", Symbol: "xmark", Display: ButtonDisplay.Icon));
    }

    internal static CardContent Block(IReadOnlyCollection<PopupRow> rows)
    {
        var due = rows.Count(r => r.Item.Kind == NoticeKind.Reminder);
        return new(due == 0 ? $"{rows.Count} notices" : due == 1 ? "1 reminder due" : $"{due} reminders due", "",
            due == 0 ? Tone.News : Tone.Turn, "bell.badge", Primary: new("Open Agent Reminders", ActionKind.OpenMain, Prominent: true,
                Tip: "Open the window with every reminder", Symbol: "macwindow", Display: ButtonDisplay.TitleAndIcon),
            Close: new("Dismiss All", ActionKind.DismissAll, rows.All(r => r.Content.Close?.Enabled != false),
                Tip: "Dismiss every reminder here: they will not happen. Reopen them from Dismissed.",
                Members: rows.Select(row => row.Item).ToValueList()));
    }

    private static CardContent Due(Store store, Reminder r, bool oneLine, bool hairline)
    {
        var failure = store.Failures.GetValueOrDefault(r.Id);
        var pending = store.PendingResultMessage(r.Id);
        var run = r.Effective;
        var late = store.LateNote(r);
        var (word, symbol, tone) = State(PopupStyles.Of(r, store.Now), r.SnoozedUntil is not null);
        if (pending is not null)
            (word, symbol, tone) = ("Saving result", "hourglass", Tone.Waiting);
        else if (failure is not null)
            (word, symbol, tone) = failure.Automatic ? ("Automatic run failed", "bolt.trianglebadge.exclamationmark", Tone.Fix)
                : (Look.Failed(run).Label, "exclamationmark.triangle", Tone.Fix);
        else if (late is not null)
            (word, symbol) = r.AppliedRule is not null ? ("Late", "clock.badge.exclamationmark") : ("Not run automatically", "bolt.slash");
        var buttons = ReminderButtons(store, r, hairline);
        return new(word, r.Title, tone, symbol, oneLine ? Look.Summary(run, store.Home) : Look.Runs(run, store.Home),
            Look.DueLine(r, store.Now), oneLine ? null : Look.Line(r.SessionName, run.Action == ReminderAction.Remind && r.SessionName is not null ? Look.BaseName(Look.OriginFolder(r, store.Home)) : null),
            Look.Join("\n", pending ?? failure?.Message ?? late, run.Action == ReminderAction.Remind ? run.Notes : null), Primary: buttons.Primary, Actions: buttons.Actions,
            Close: buttons.Close, KindSymbol: Look.Symbol(run));
    }

    internal static (ActionButton Primary, ValueList<ActionButton> Actions, ActionButton Close) ReminderButtons(
        Store store, Reminder r, bool hairline, bool fromHistory = false)
    {
        var failure = store.Failures.GetValueOrDefault(r.Id);
        var busy = store.Launching.Contains(r.Id);
        var allowed = !store.ChangesOff;
        var plain = r.Effective.Action == ReminderAction.Remind;
        var newSession = failure?.Error?.OffersNewSession == true;
        var done = new ActionButton("Done", ActionKind.Done, allowed, Short: plain ? "Done" : null, Prominent: plain,
            Tip: "Mark as Done: it happened", Symbol: "checkmark", Display: plain ? ButtonDisplay.TitleAndIcon : ButtonDisplay.Title);
        var primary = plain ? done : RunButton(store, r) with
        {
            Symbol = failure is null ? "play.fill" : "arrow.clockwise",
            Display = ButtonDisplay.TitleAndIcon,
        };
        var actions = new List<ActionButton>();
        if (failure?.Output is not null)
            actions.Add(new("Show Output", ActionKind.Output, Tip: "Open the command's output", Symbol: "doc.text"));
        if (newSession)
            actions.Add(new("Start New Session", ActionKind.StartNewSession, allowed && !busy,
                Tip: "Start a new session with the same prompt", Symbol: "plus.bubble"));
        actions.Add(new("Snooze", ActionKind.Snooze, allowed, Tip: $"Snooze for {store.DefaultSnooze.Title().ToLowerInvariant()}", Symbol: "moon.zzz"));
        actions.Add(new("Snooze Options", ActionKind.SnoozeOptions, allowed, Tip: "Snooze until another time", Menu: Menus.Snooze(allowed, true),
            Symbol: "moon.zzz", Display: ButtonDisplay.Icon));
        if (!plain) actions.Add(done);
        actions.Add(Details(hairline || newSession, "Show the reminder and its full prompt"));
        var copied = store.CopiedForAgent == r.Id && store.Feedback == (fromHistory ? Store.CopyFeedback.Menu : Store.CopyFeedback.Popup);
        actions.Add(new(copied ? "Copied" : Store.CopyForAgentTitle, ActionKind.CopyForAgent, store.CanCopyForAgent(r.Id),
            Tip: Store.CopyForAgentTip, Symbol: copied ? "checkmark" : "doc.on.doc", Display: ButtonDisplay.Icon));
        return (primary, actions.ToValueList(),
            new("Dismiss Reminder", ActionKind.Dismiss, allowed && !busy, Tip: "Dismiss Reminder: it will not happen",
                Symbol: "xmark", Display: ButtonDisplay.Icon));
    }

    internal static ActionButton RunButton(Store store, Reminder r, bool shortTitle = false, bool prominent = true)
    {
        var run = r.Effective;
        var command = run.Action == ReminderAction.Command;
        var active = store.Launching.Contains(r.Id);
        var waiting = !active && store.WaitingForTurn(r);
        var busy = active || waiting;
        var failed = store.Failures.ContainsKey(r.Id);
        var again = command ? "Run Again" : "Try Again";
        var starting = store.ResultPending(r.Id) ? "Saving result…" : waiting ? "Runs after the one before it" : command ? "Running…" : "Starting…";
        var shortLabel = busy ? starting : failed ? again : Look.Primary(run, shortTitle: true);
        return new(shortTitle ? shortLabel : busy ? starting : failed ? again : Look.Primary(run), ActionKind.Run,
            !store.ChangesOff && !busy, busy, shortLabel, prominent,
            waiting ? "This reminder will run after the one before it." : $"{Look.Primary(run)}: {Look.Context(run, store.Home)}");
    }

    private static CardContent Ran(Store store, Reminder r, bool oneLine, bool hairline)
    {
        var (word, symbol, tone) = State(PopupCase.RanAutomatically, snoozed: false);
        return new(r.AgentPhase is null ? word : "Automation ran", r.Title, tone, symbol,
            oneLine ? Look.Summary(r.Effective, store.Home) : Look.Runs(r.Effective, store.Home),
            r.LaunchedAt is { } at ? Remind.Label(at, store.Now, store.Calendar) : null,
            Look.Line(r.AgentPhase == Reminder.Phase.Ran ? "Waiting for the agent" : null, oneLine ? null : r.SessionName),
            Primary: store.OutputLog(r) is null ? null : new("Show Output", ActionKind.Output, Short: "Output", Prominent: true,
                Tip: "Open the command's output", Symbol: "doc.text", Display: ButtonDisplay.TitleAndIcon),
            Actions: [Details(hairline, "Show the reminder")],
            Close: new("Close", ActionKind.Close, Tip: "Close this note", Symbol: "xmark", Display: ButtonDisplay.Icon),
            KindSymbol: Look.Symbol(r));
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
            Close: new("Close", ActionKind.Close, Tip: "Close this note", Symbol: "xmark", Display: ButtonDisplay.Icon));
    }

    private static ActionButton Details(bool icon, string tip, ActionKind kind = ActionKind.Details) =>
        new("Details", kind, Tip: tip, Symbol: "info.circle", Display: icon ? ButtonDisplay.Icon : ButtonDisplay.Title);

    private static CardContent Preview(PopupCase @case, bool hairline)
    {
        var (word, symbol, tone) = State(@case, snoozed: true);
        var ran = @case == PopupCase.RanAutomatically;
        const string tip = "Preview: closes it";
        var buttons = new List<ActionButton>();
        if (!ran)
        {
            buttons.Add(new("Snooze", ActionKind.PreviewClose, Tip: tip, Symbol: "moon.zzz"));
            buttons.Add(new("Snooze Options", ActionKind.SnoozeOptions, Tip: tip,
                Menu: Remind.Snooze.Select(o => new MenuEntry(o.Title(), ActionKind.PreviewClose)).ToValueList(),
                Symbol: "moon.zzz", Display: ButtonDisplay.Icon));
            buttons.Add(new("Done", ActionKind.PreviewClose, Tip: tip, Symbol: "checkmark"));
        }
        buttons.Add(Details(hairline, tip, ActionKind.PreviewClose));
        return new(word, ran ? "Back up the notes folder" : "Check the deploy soak on staging", tone, symbol,
            ran ? "Run robocopy ~/Notes/ ~/Backups/Notes/ · ~/Code/app" : "Resume Claude session 0f3c… · ~/Code/app",
            @case == PopupCase.Returned ? "was due 1h ago" : "now",
            Primary: new(ran ? "Show Output" : "Resume Session", ActionKind.PreviewClose, Short: ran ? "Output" : "Resume",
                Prominent: true, Tip: tip, Symbol: ran ? "doc.text" : "play.fill", Display: ButtonDisplay.TitleAndIcon),
            Actions: buttons.ToValueList(),
            Close: new("Close Preview", ActionKind.PreviewClose, Tip: "Close the preview", Symbol: "xmark", Display: ButtonDisplay.Icon),
            KindSymbol: ran ? "terminal" : "arrow.uturn.backward");
    }

    private static (string Word, string Symbol, Tone Tone) State(PopupCase @case, bool snoozed) => @case switch
    {
        PopupCase.Due => ("Reminder due", "clock.arrow.circlepath", Tone.Turn),
        PopupCase.Returned when snoozed => ("Back from snooze", "arrow.uturn.backward.circle", Tone.Turn),
        PopupCase.Returned => ("Still due", "exclamationmark.circle", Tone.Turn),
        _ => ("Ran automatically", "bolt.circle", Tone.News),
    };
}
