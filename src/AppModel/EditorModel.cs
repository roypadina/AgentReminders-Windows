namespace AgentReminders;

internal enum LateUnit { Minutes, Hours, Days }

internal sealed class EditorModel
{
    private readonly Store store;
    private readonly EditorRequest request;
    private Reminder opened;
    private Reminder? openedRecord;
    private readonly HashSet<Reminder.Field> touched = [];
    private bool triedSave;
    private ValueList<(Reminder.Field Field, string Message)>? savedProblems;
    internal const string ReloadMessage = "The saved reminder changed while this editor was open.";
    internal bool SavedChanged => openedRecord is { } before && (Original is not { } now || Shown(before) != Shown(now));
    internal bool CanReload => SavedChanged && Original is not null && !Running;
    internal bool Running { get; private set; }
    internal Reminder? ShownLateAction => openedRecord is { } r && RunContent(r) != RunContent(r.Effective) ? r.Effective : null;
    private static (ReminderAction Action, string Prompt, string Command) RunContent(Reminder r) => (r.Action, r.Prompt, r.Command);
    // What the editor shows, without the app's own notes on it: coming due or an agent's mark is no change here.
    private static (Reminder, (ReminderAction, string, string)) Shown(Reminder r) => (r.ClearAgentMarks() with
    {
        HandledAt = null, LastRunAt = null, LastRunFor = null, RanTimes = [], ExitStatus = null, LaunchedAt = null, LaunchedSessionID = null, AutomaticRunAt = null,
    }, RunContent(r.Effective));
    internal Reminder Draft { get; private set; }
    private string? refusal;
    internal string? Refusal
    {
        get => refusal ?? (request.ReminderID is not null && opened.Status == ReminderStatus.Scheduled ? Original switch
        {
            null => "The reminder is gone.",
            { Status: not ReminderStatus.Scheduled } r => Reminder.Refusal.NotScheduled(r.Status).Message,
            _ => null,
        } : null);
        private set => refusal = value;
    }
    internal ValueList<ClaudeSessions.RecentSession> Recents { get; }
    internal Reminder? Original => request.ReminderID is { } id ? store.Reminder(id) : null;
    internal bool ReadOnly => Original is { Status: not ReminderStatus.Scheduled };
    internal string Heading => request.ReminderID is null ? "New Reminder" : ReadOnly ? "Reminder" : "Edit Reminder";
    internal bool Dirty => Draft != opened;
    internal bool HasCommandRule => Draft.LateRules.Any(r => r.Then == LateRule.Kind.Command);
    internal bool ShowFolder => Draft.Action != ReminderAction.Remind || HasCommandRule;
    internal bool ShowSession => Draft.Action is ReminderAction.Resume or ReminderAction.New;
    internal bool ShowRecents => Draft.Action == ReminderAction.Resume && Draft.Agent == AgentKind.Claude;
    internal bool ShowAuto => Draft.Action != ReminderAction.Remind;
    internal bool Push => Draft.Push == true;
    internal bool CanAddRule => !ReadOnly && Draft.LateRules.Count < Reminder.MaxLateRules;
    internal bool CanSave => !Running && !ReadOnly && !store.ChangesOff && Problems.Count == 0 && (request.ReminderID is null || Original is not null);
    internal ValueList<(Reminder.Field Field, string Message)> Problems
    {
        get
        {
            var original = Original;
            var candidate = original is null ? ForAction(Draft) : Merge(opened, Draft, original, openedRecord);
            if (original is not null) candidate = candidate with { DueAt = candidate.DueAt.WholeSecond() };
            return candidate.Problems(original?.DueAt.WholeSecond() == candidate.DueAt ? null : store.CurrentTime,
                store.Home, checkUnusedFolder: false, FolderExists);
        }
    }

    internal void Touch(Reminder.Field field) => touched.Add(field);

    internal IEnumerable<(Reminder.Field Field, string Message)> VisibleProblems()
    {
        savedProblems ??= openedRecord?.Problems(home: store.Home, checkUnusedFolder: false, folderExists: FolderExists) ?? [];
        return Problems.Where(problem => triedSave || touched.Contains(problem.Field) || savedProblems.Contains(problem));
    }

    /// <summary>A folder on the network can take many seconds to answer: it is asked in the background, and counts as there until it has.</summary>
    internal Func<string, bool> IsRemote { get; init; } = OnNetwork;
    internal Func<string, bool> Exists { get; init; } = Directory.Exists;
    internal TimeSpan TypingPause { get; init; } = TimeSpan.FromMilliseconds(400);
    internal event Action? FolderChecked;
    private readonly Dictionary<string, (bool Exists, long At)> remoteFolders = new(StringComparer.OrdinalIgnoreCase);
    private string? asked;
    private bool saving;

    private bool FolderExists(string path)
    {
        if (!IsRemote(path)) return Exists(path);
        var known = remoteFolders.TryGetValue(path, out var folder);
        if (saving && !known) return Answered(path, Exists(path));
        // A missing one may be there by now.
        if (asked != path && (!known || !folder.Exists && Environment.TickCount64 - folder.At > 5000)) _ = Ask(asked = path);
        return !known || folder.Exists;
    }

    private async Task Ask(string path)
    {
        await Task.Delay(TypingPause);
        if (asked != path) return;
        var exists = await Task.Run(() => Exists(path));
        if (asked != path) return;
        Answered(path, exists);
        FolderChecked?.Invoke();
    }

    private bool Answered(string path, bool exists)
    {
        remoteFolders[path] = (exists, Environment.TickCount64);
        asked = null;
        savedProblems = null;
        return exists;
    }

    private static bool OnNetwork(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return true;
        try { return Path.GetPathRoot(path) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network; }
        catch (ArgumentException) { return false; }
    }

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
        openedRecord = Original;
        var draft = openedRecord ?? request.Template ?? new("", "", tomorrow, now, "user");
        if (request.Template is not null && draft.DueAt <= now) draft = draft with { DueAt = tomorrow };
        if (draft.Cwd is { } cwd) draft = draft with { Cwd = Look.Abbreviate(cwd, store.Home) };
        Draft = opened = draft;
        Recents = ReadOnly ? [] : (recent ?? []).OrderByDescending(s => s.ModifiedAt).Take(15).ToValueList();
    }

    internal void Update(Func<Reminder, Reminder> edit)
    {
        if (!ReadOnly && !Running) Draft = WithPlainLines(edit(Draft));
    }

    // A text box on Windows ends lines with CR LF. A command keeps LF, as in the command line.
    private static Reminder WithPlainLines(Reminder r) => r with
    {
        Command = CLI.NormalizeCommand(r.Command),
        LateRules = r.LateRules.Select(rule => rule.Then == LateRule.Kind.Command
            ? new LateRule(rule.After, rule.Then, CLI.NormalizeCommand(rule.Text)) : rule).ToValueList(),
    };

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
            if (openedRecord is not { Status: ReminderStatus.Scheduled } r || r.Effective.Action == ReminderAction.Remind) return null;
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
            var canSave = CanSave;
            if (ReadOnly)
                buttons.AddRange([new("Duplicate…", ActionKind.Duplicate, !store.ChangesOff), new("Reopen", ActionKind.Reopen, !store.ChangesOff),
                    new("Close", ActionKind.Close, Prominent: true)]);
            else
                buttons.AddRange([new("Cancel", ActionKind.Close), new("Save", ActionKind.Save, canSave, Prominent: true, Tip: !canSave && Problems is [var (_, missing), ..] ? missing : null)]);
            return buttons.ToValueList();
        }
    }

    internal async Task<bool> RunNow()
    {
        if (RunButton?.Enabled != true || openedRecord is not { } r) return false;
        Running = true;
        try
        {
            var task = store.Run(r.Id, shown: r);
            Refusal = task is null ? store.Failures.GetValueOrDefault(r.Id)?.Message ?? store.ChangeRefusal : await task;
            return task is not null && refusal is null && !Dirty; // the run itself closed it: that is no refusal
        }
        finally { Running = false; }
    }

    internal EditorRequest? Duplicate() => ReadOnly && !store.ChangesOff && Original is { } r ? new(Template: r) : null;
    internal bool Reopen(bool keepDraft = false)
    {
        if (!ReadOnly || Original is not { } r || !store.ReopenShown([r])) return false;
        Refusal = null;
        if (!keepDraft && !Dirty && Original is { Status: ReminderStatus.Scheduled } saved)
        {
            (openedRecord, savedProblems) = (saved, null);
            Draft = opened = saved.Cwd is { } cwd ? saved with { Cwd = Look.Abbreviate(cwd, store.Home) } : saved;
        }
        return true;
    }
    internal async Task<bool> CopyForAgent()
    {
        if (Original is not { } r) return false;
        var copied = await store.CopyForAgent(r.Id, Store.CopyFeedback.Editor);
        Refusal = copied ? null : Store.ClipboardBusy;
        return copied;
    }

    internal bool Save()
    {
        triedSave = true;
        remoteFolders.Clear(); // an answer from before may no longer hold
        asked = null;
        saving = true;
        try { _ = Problems; }
        finally { saving = false; }
        return SaveChecked();
    }

    private bool SaveChecked()
    {
        if (request.ReminderID is { } id)
        {
            if (store.ChangesOff) { Refusal = store.ChangeRefusal; return false; }
            if (Original is { Status: ReminderStatus.Scheduled } && Problems is { Count: > 0 } problems)
            {
                Refusal = problems[0].Message;
                return false;
            }
            Refusal = store.Save(id, current =>
            {
                var merged = Merge(opened, Draft, current, openedRecord);
                if (openedRecord is { } before)
                {
                    var newRules = before.LateRules != current.LateRules;
                    // Two changes of the late rules: neither may replace the other unseen.
                    if (newRules && Draft.LateRules != opened.LateRules ||
                        // Turning automatic runs on is a yes to what the editor showed, never to what was written meanwhile.
                        Draft.Auto && !opened.Auto && (newRules || before.Notes != current.Notes || !Store.SameAction(before, current)) ||
                        // Turned on meanwhile by someone who has not seen this action.
                        merged.Auto && !Draft.Auto && (merged.LateRules != current.LateRules || !Store.SameAction(merged, current)))
                        throw Reminder.Refusal.Invalid(ReloadMessage);
                }
                return Clean(merged, opened);
            }, FolderExists); // answered a moment ago: nothing waits for the network while the file is locked
            return Refusal is null;
        }
        if (!CanSave) return false;
        var r = Clean(ForAction(Draft));
        if ((r.Action, r.Agent, r.SessionID) != (opened.Action, opened.Agent, opened.SessionID)) r = r with { ConfigDir = null };
        Refusal = store.Add(r) is null ? store.ChangeRefusal ?? $"There are {Reminder.MaxScheduled} scheduled reminders already; close some first." : null;
        return Refusal is null;
    }

    internal static Reminder Merge(Reminder opened, Reminder draft, Reminder current, Reminder? original = null)
    {
        var merged = current with
        {
            Title = Pick(opened.Title, draft.Title, current.Title),
            Notes = Pick(opened.Notes, draft.Notes, current.Notes),
            DueAt = Pick(opened.DueAt, draft.DueAt, current.DueAt),
            Action = Pick(opened.Action, draft.Action, current.Action),
            Agent = Pick(opened.Agent, draft.Agent, current.Agent),
            SessionID = Pick(opened.SessionID, draft.SessionID, current.SessionID),
            Cwd = Pick(opened.Cwd, draft.Cwd, current.Cwd),
            Prompt = Pick(opened.Prompt, draft.Prompt, current.Prompt),
            CloseWhenDone = Pick(opened.CloseWhenDone, draft.CloseWhenDone, current.CloseWhenDone),
            Command = Pick(opened.Command, draft.Command, current.Command),
            Auto = Pick(opened.Auto, draft.Auto, current.Auto),
            LateRules = Pick(opened.LateRules, draft.LateRules, current.LateRules),
            Push = Pick(opened.Push, draft.Push, current.Push),
        };
        if (draft.Action != opened.Action)
        {
            var cleaned = ForAction(merged);
            var baseline = original ?? opened;
            merged = cleaned with
            {
                SessionID = KeepOutsideEdit(opened.SessionID, draft.SessionID, baseline.SessionID, current.SessionID, cleaned.SessionID),
                Cwd = KeepOutsideEdit(opened.Cwd, draft.Cwd, baseline.Cwd, current.Cwd, cleaned.Cwd),
                Prompt = KeepOutsideEdit(opened.Prompt, draft.Prompt, baseline.Prompt, current.Prompt, cleaned.Prompt),
                CloseWhenDone = KeepOutsideEdit(opened.CloseWhenDone, draft.CloseWhenDone, baseline.CloseWhenDone,
                    current.CloseWhenDone, cleaned.CloseWhenDone),
                Command = KeepOutsideEdit(opened.Command, draft.Command, baseline.Command, current.Command, cleaned.Command),
                Auto = KeepOutsideEdit(opened.Auto, draft.Auto, baseline.Auto, current.Auto, cleaned.Auto),
            };
        }
        if ((merged.Action, merged.Agent, merged.SessionID) != (current.Action, current.Agent, current.SessionID))
            merged = merged with { ConfigDir = null };
        return merged;

        static T Pick<T>(T opened, T draft, T current) => EqualityComparer<T>.Default.Equals(opened, draft) ? current : draft;

        // A change of action clears its old fields, but a concurrent edit to one of them still wins
        // when the user did not change that field. Validate the resulting combination under the lock.
        static T KeepOutsideEdit<T>(T opened, T draft, T baseline, T current, T cleaned) =>
            EqualityComparer<T>.Default.Equals(opened, draft) && !EqualityComparer<T>.Default.Equals(baseline, current)
                ? current : cleaned;
    }

    private static Reminder ForAction(Reminder r) => r.Action switch
    {
        ReminderAction.Remind => r with { SessionID = null, Prompt = "", CloseWhenDone = false, Auto = false, Command = "",
            Cwd = r.LateRules.Any(rule => rule.Then == LateRule.Kind.Command) ? r.Cwd : null },
        ReminderAction.New => r with { SessionID = null, Command = "" },
        ReminderAction.Resume => r with { Command = "" },
        _ => r with { SessionID = null, Prompt = "", CloseWhenDone = false },
    };

    private static ValueList<LateRule> CleanRules(ValueList<LateRule> rules) =>
        rules.Select(rule => new LateRule(rule.After, rule.Then, rule.Text)).OrderBy(rule => rule.After).ToValueList();

    private Reminder Clean(Reminder r, Reminder? before = null)
    {
        if ((before is null || before.Cwd != Draft.Cwd) && r.Cwd is { Length: > 0 } cwd)
        {
            try { r = r with { Cwd = LaunchPlanner.Directory(cwd, store.Home, FolderExists) }; }
            catch (LaunchError) { }
        }
        return r with
        {
            Title = before?.Title == Draft.Title ? r.Title : Reminder.CleanTitle(r.Title),
            Notes = before?.Notes == Draft.Notes ? r.Notes : Reminder.CleanNotes(r.Notes),
            LateRules = before?.LateRules == Draft.LateRules ? r.LateRules : CleanRules(r.LateRules),
        };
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
