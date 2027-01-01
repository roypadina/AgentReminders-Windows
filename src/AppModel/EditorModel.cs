namespace AgentReminders;

internal enum LateUnit { Minutes, Hours, Days }

internal sealed class EditorModel
{
    private readonly Store store;
    private readonly EditorRequest request;
    private readonly Reminder opened;
    private readonly Reminder? savedWhenOpened;
    internal const string ReloadMessage = "The saved reminder changed while this editor was open.";
    internal bool SavedChanged => savedWhenOpened is not null && Original != savedWhenOpened;
    internal bool CanReload => SavedChanged && Original is not null && !Running;
    internal bool Running { get; private set; }
    internal Reminder? ShownLateAction => savedWhenOpened is { } r && RunContent(r) != RunContent(r.Effective) ? r.Effective : null;
    internal static (ReminderAction Action, string Prompt, string Command) RunContent(Reminder r) => (r.Action, r.Prompt, r.Command);
    internal Reminder Draft { get; private set; }
    internal string? Refusal { get; private set; }
    internal ValueList<ClaudeSessions.RecentSession> Recents { get; }
    internal Reminder? Original => request.ReminderID is { } id ? store.Reminder(id) : null;
    internal bool ReadOnly => Original is { Status: not ReminderStatus.Scheduled };
    internal string Heading => Original is null ? "New Reminder" : ReadOnly ? "Reminder" : "Edit Reminder";
    internal bool Dirty => Draft != opened;
    internal bool HasCommandRule => Draft.LateRules.Any(r => r.Then == LateRule.Kind.Command);
    internal bool ShowFolder => Draft.Action != ReminderAction.Remind || HasCommandRule;
    internal bool ShowSession => Draft.Action is ReminderAction.Resume or ReminderAction.New;
    internal bool ShowRecents => Draft.Action == ReminderAction.Resume && Draft.Agent == AgentKind.Claude;
    internal bool ShowAuto => Draft.Action != ReminderAction.Remind;
    internal bool Push => Draft.Push == true;
    internal bool CanAddRule => !ReadOnly && Draft.LateRules.Count < Reminder.MaxLateRules;
    internal bool CanSave => !Running && !ReadOnly && !store.ChangesOff && Problems.Count == 0 && (request.ReminderID is null || Original is not null);
    internal ValueList<(Reminder.Field Field, string Message)> Problems =>
        (ShowFolder ? Draft : Draft with { Cwd = null }).Problems(Original?.DueAt == Draft.DueAt ? null : store.CurrentTime, store.Home);

    internal const string CommandCaption = "Runs in PowerShell in this folder, without the agent's variables. Stopped after 10 minutes; its output is kept for 7 days.";
    internal const string LateCaption = "Missed while the PC slept or Agent Reminders was closed, it comes as soon as Agent Reminders can. A rule changes what happens when it is at least that late; the longest one that fits wins.";
    internal string AutoCaption => store.AllowsAutomaticRuns
        ? "When it is due, Agent Reminders runs it without asking and shows that it ran."
        : "When it is due, Agent Reminders runs it without asking, once you turn on Settings › Agents › Allow automatic runs. Until then it shows a pop-up.";
    internal string PhoneCaption => store.Settings.PhoneReady
        ? "The phone gets the title, the kind of action, the folder's name and how late — never the prompt or the command."
        : "Nothing goes to the phone until you add a topic in Settings › Phone.";

    internal EditorModel(Store store, EditorRequest request, IEnumerable<ClaudeSessions.RecentSession>? recent = null)
    {
        (this.store, this.request) = (store, request);
        var now = store.CurrentTime;
        var tomorrow = Remind.Option.Tomorrow.Date(now, store.Calendar);
        savedWhenOpened = Original;
        var draft = savedWhenOpened ?? request.Template ?? new("", "", tomorrow, now, "user");
        if (request.Template is not null && draft.DueAt <= now) draft = draft with { DueAt = tomorrow };
        if (draft.Cwd is { } cwd) draft = draft with { Cwd = Look.Abbreviate(cwd, store.Home) };
        Draft = opened = draft;
        Recents = ReadOnly ? [] : (recent ?? []).OrderByDescending(s => s.ModifiedAt).Take(15).ToValueList();
    }

    internal void Update(Func<Reminder, Reminder> edit)
    {
        if (!ReadOnly && !Running) Draft = edit(Draft);
    }

    internal void Quick(Remind.Option option) => Update(r => r with { DueAt = option.Date(store.CurrentTime, store.Calendar) });
    internal static string QuickTitle(Remind.Option option) => option switch
    {
        Remind.Option.Hour1 => "In 1 Hour",
        Remind.Option.Tomorrow => "Tomorrow 9:00",
        _ => option.Title(),
    };

    internal static string ActionTitle(ReminderAction action) => action switch
    {
        ReminderAction.Remind => "Just remind me",
        ReminderAction.Resume => "Resume a session",
        ReminderAction.New => "Start a new session",
        _ => "Run a command",
    };

    internal static string RuleTitle(LateRule.Kind kind) => kind switch
    {
        LateRule.Kind.Run => "Run as planned",
        LateRule.Kind.Remind => "Remind only",
        LateRule.Kind.Prompt => "Use another prompt",
        LateRule.Kind.Command => "Run another command",
        _ => "Expire it",
    };

    internal static double Seconds(LateUnit unit) => unit switch { LateUnit.Days => 86_400, LateUnit.Hours => 3600, _ => 60 };
    internal static LateUnit Unit(double seconds) =>
        seconds % 86_400 == 0 ? LateUnit.Days : seconds % 3600 == 0 ? LateUnit.Hours : LateUnit.Minutes;

    internal void AddRule()
    {
        if (!CanAddRule) return;
        var highest = Draft.LateRules.Select(r => r.After).DefaultIfEmpty().Max();
        var after = Math.Min(highest + (Draft.LateRules.Count == 0 ? 3600 : 86_400), When.MaxDuration);
        Update(r => r with { LateRules = r.LateRules.Append(new LateRule(after, LateRule.Kind.Remind)).ToValueList() });
    }

    internal void ChangeRule(int index, Func<LateRule, LateRule> edit) =>
        Update(r => r with { LateRules = r.LateRules.Select((rule, i) => i == index ? edit(rule) : rule).ToValueList() });

    internal void RemoveRule(int index) =>
        Update(r => r with { LateRules = r.LateRules.Where((_, i) => i != index).ToValueList() });

    internal string RecentTitle(ClaudeSessions.RecentSession s)
    {
        var folder = s.Cwd is { } cwd ? Look.Abbreviate(cwd, store.Home) : "?";
        return $"{s.Title ?? Text.Prefix(s.SessionID, 8)} — {folder} — {When.FiresIn(s.ModifiedAt, store.CurrentTime)} ago";
    }

    internal void PickRecent(ClaudeSessions.RecentSession s)
    {
        if (ShowRecents) Update(r => r with { SessionID = s.SessionID, Cwd = s.Cwd is { } cwd ? Look.Abbreviate(cwd, store.Home) : null });
    }

    internal ActionButton? RunButton
    {
        get
        {
            if (savedWhenOpened is not { Status: ReminderStatus.Scheduled } r || r.Effective.Action == ReminderAction.Remind) return null;
            if (SavedChanged) return new("Run Now", ActionKind.Run, Enabled: false, Tip: ReloadMessage);
            var button = NotificationContent.RunButton(store, r, prominent: false);
            return button with
            {
                Label = button.Busy || r.State(store.Now) == ReminderState.Due ? button.Label : "Run Now",
                Enabled = button.Enabled && !Dirty && !Running, Tip = Dirty ? "Save or undo your changes first" : Look.Context(r, store.Home),
            };
        }
    }

    internal ValueList<ActionButton> Buttons
    {
        get
        {
            var buttons = new List<ActionButton>();
            if (RunButton is { } run) buttons.Add(run);
            if (Original is { } original)
                buttons.Add(new(store.CopiedForAgent == original.Id && store.Feedback == Store.CopyFeedback.Editor ? "Copied" : Store.CopyForAgentTitle,
                    ActionKind.CopyForAgent, store.CanCopyForAgent(original.Id), Tip: Store.CopyForAgentTip));
            if (ReadOnly)
                buttons.AddRange([new("Duplicate…", ActionKind.Duplicate, !store.ChangesOff), new("Reopen", ActionKind.Reopen, !store.ChangesOff),
                    new("Close", ActionKind.Close, Prominent: true)]);
            else
                buttons.AddRange([new("Cancel", ActionKind.Close), new("Save", ActionKind.Save, CanSave, Prominent: true)]);
            return buttons.ToValueList();
        }
    }

    internal async Task<bool> RunNow()
    {
        if (RunButton?.Enabled != true || savedWhenOpened is not { } r) return false;
        Running = true;
        try
        {
            var task = store.Run(r.Id, expected: r);
            Refusal = task is null ? store.Failures.GetValueOrDefault(r.Id)?.Message ?? store.ChangeRefusal : await task;
            return task is not null && Refusal is null && !Dirty;
        }
        finally { Running = false; }
    }

    internal EditorRequest? Duplicate() => ReadOnly && !store.ChangesOff && Original is { } r ? new(Template: r) : null;
    internal bool Reopen() => ReadOnly && Original is { } r && store.Reopen([r.Id]);
    internal async Task<bool> CopyForAgent()
    {
        if (Original is not { } r) return false;
        var copied = await store.CopyForAgent(r.Id, Store.CopyFeedback.Editor);
        Refusal = copied ? null : Store.ClipboardBusy;
        return copied;
    }

    internal bool Save()
    {
        if (!CanSave) return false;
        var r = Draft with
        {
            Title = Reminder.CleanTitle(Draft.Title), Notes = Reminder.CleanNotes(Draft.Notes),
            LateRules = Draft.LateRules.Select(rule => new LateRule(rule.After, rule.Then, rule.Text))
                .OrderBy(rule => rule.After).ToValueList(),
        };
        r = r.Action switch
        {
            ReminderAction.Remind => r with { SessionID = null, Cwd = HasCommandRule ? r.Cwd : null, Prompt = "", CloseWhenDone = false, Auto = false, Command = "" },
            ReminderAction.New => r with { SessionID = null, Command = "" },
            ReminderAction.Resume => r with { Command = "" },
            _ => r with { SessionID = null, Prompt = "", CloseWhenDone = false },
        };
        if (r.Cwd is { Length: > 0 } cwd)
        {
            try { r = r with { Cwd = LaunchPlanner.Directory(cwd, store.Home) }; }
            catch (LaunchError) { }
        }
        if ((r.Action, r.Agent, r.SessionID) != (opened.Action, opened.Agent, opened.SessionID)) r = r with { ConfigDir = null };
        if (Original is { } saved)
        {
            Refusal = store.Save(saved with
            {
                Title = r.Title, Notes = r.Notes, DueAt = r.DueAt, Action = r.Action, Agent = r.Agent,
                SessionID = r.SessionID, Cwd = r.Cwd, Prompt = r.Prompt, CloseWhenDone = r.CloseWhenDone,
                ConfigDir = r.ConfigDir, Command = r.Command, Auto = r.Auto, LateRules = r.LateRules, Push = r.Push,
            });
        }
        else
        {
            Refusal = store.Add(r) is null ? store.ChangeRefusal ?? $"There are {Reminder.MaxScheduled} scheduled reminders already; close some first." : null;
        }
        return Refusal is null;
    }

    internal ValueList<PanelFact> FromSession()
    {
        if (Original is not { } r) return [];
        return new PanelFact?[] { Fact("Name", r.SessionName), Fact("Subject", r.Subject), Fact("Session ID", r.OriginSessionID),
            Fact("Folder", r.OriginCwd is { } cwd ? Look.Abbreviate(cwd, store.Home) : null), Fact("Agent", r.OriginAgent?.Title()) }.OfType<PanelFact>().ToValueList();
    }

    internal ValueList<PanelFact> Info()
    {
        if (Original is not { } r) return [];
        return new PanelFact?[] {
            new("ID", r.Id), new("Created", $"{Who(r.CreatedBy)}, {WhenLabel(r.CreatedAt)}"), new("State", r.State(store.Now).ToString()),
            Fact("Snoozed until", r.SnoozedUntil is { } snoozed ? WhenLabel(snoozed) : null),
            Fact("Closed", r.ClosedAt is { } closed ? $"{Who(r.ClosedBy)}, {WhenLabel(closed)}" : null),
            Fact("After launch", Look.AgentLine(r)), Fact("Launched session", r.LaunchedSessionID),
            Fact("Last run", r.LastRunAt is { } ran ? $"exit status {r.ExitStatus?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}, {WhenLabel(ran)}" : null),
        }.OfType<PanelFact>().ToValueList();
    }

    private static PanelFact? Fact(string name, string? value) => value is null ? null : new(name, value);
    private string WhenLabel(DateTimeOffset date) => Remind.Label(date, store.Now, store.Calendar);
    private static string Who(string by) => by switch
    {
        "user" => "you", "launch" => "the launch", "rule" => "a late rule",
        "cli" => "the agent-reminders command", _ => $"agent {Text.Prefix(by, 8)}…",
    };
}
