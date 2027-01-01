using System.Text.Json.Nodes;

namespace AgentReminders;

internal sealed record EditorRequest(string? ReminderID = null, Reminder? Template = null)
{
    internal Guid ID { get; } = Guid.NewGuid();
}

internal sealed record LaunchFailure(string Message, LaunchError? Error = null, bool Automatic = false, string? Output = null);

/// <summary>Owns the app's state on its synchronization context. File transactions always read under the Core lock.</summary>
internal sealed partial class Store : IDisposable
{
    internal enum Mode { App, Demo, Fixture }
    internal enum CopyFeedback { Menu, Popup, Editor }
    internal const string DemoVariable = "AGENT_REMINDERS_DEMO";
    internal const string CopyForAgentTitle = "Copy for Agent";
    internal const string CopyForAgentTip = "Copy a prompt for an agent session that is already running";
    internal const string CopyForAgentConfirmation = "Copied. Paste it into an agent's session.";
    internal const string BusyMessage = "reminders.json is busy; nothing was changed, try again";
    internal const string TokenKey = NtfyConfig.TokenName, FallbackKey = NtfyConfig.FallbackName;

    private readonly IClock clock;
    private readonly IAppLauncher launcher;
    private readonly ICommandRunner commands;
    private readonly IPhone phone;
    private readonly IWindows windows;
    private readonly ISecretStore secrets;
    private readonly ITimers timers;
    private readonly Queue<Reminder> automaticQueue = new();
    private readonly HashSet<string> commandRuns = [];
    private readonly HashSet<string> launching = [];
    private readonly HashSet<string> skippedAutomatic = [];
    private readonly Dictionary<string, LaunchFailure> failures = [];
    private FolderWatch? watch;
    private bool started, disposed, draining, syncing, busyMutation;
    private int busyMisses;
    private string? shownFailure, shownPreferenceFailure;
    private JsonObject preferences = [];
    private DateTimeOffset lastPrune = Dates.DistantPast;
    private DateTimeOffset? copyUntil;
    private DateTimeOffset? undoUntil;
    private long revision, undoRevision;

    internal Store(ReminderStore file, Mode mode, bool foreign, Prefs? prefs = null, IClock? clock = null,
        IAppLauncher? launcher = null, ICommandRunner? commands = null, IPhone? phone = null, ISecretStore? secrets = null,
        IWindows? windows = null, INotifications? notifications = null, ITimers? timers = null,
        TimeZoneInfo? calendar = null, string? home = null, string? binary = null)
    {
        File = file;
        AppMode = mode;
        Foreign = foreign;
        Prefs = mode == Mode.Demo ? Prefs.Memory() : prefs ?? Prefs.Memory();
        this.clock = clock ?? SystemClock.Shared;
        this.launcher = launcher ?? NoApp.Shared;
        this.commands = commands ?? NoApp.Shared;
        this.phone = phone ?? NoApp.Shared;
        this.secrets = secrets ?? NoApp.Shared;
        this.windows = windows ?? NoApp.Shared;
        this.timers = timers ?? NoApp.Shared;
        Calendar = calendar ?? TimeZoneInfo.Local;
        Home = home ?? "";
        Binary = binary ?? "agent-reminders.exe";
        Now = this.clock.Now;
        ReadPreferences();
        Panels = new(this, notifications ?? NoApp.Shared);
        if (mode == Mode.App)
        {
            PausedUntil = Json.AsDouble(Preference("pausedUntil")) is { } seconds ? Dates.From2001(seconds) : null;
        }
        Load();
    }

    internal ReminderStore File { get; }
    internal Mode AppMode { get; }
    internal bool Foreign { get; }
    internal Prefs Prefs { get; }
    internal TimeZoneInfo Calendar { get; }
    internal string Home { get; }
    internal string Binary { get; }
    internal DateTimeOffset CurrentTime => clock.Now;
    internal DateTimeOffset Now { get; private set; }
    internal ValueList<Reminder> Reminders { get; private set; } = [];
    internal IReadOnlySet<string> Launching => launching;
    internal IReadOnlySet<string> SkippedAutomatic => skippedAutomatic;
    internal IReadOnlyDictionary<string, LaunchFailure> Failures => failures;
    internal UndoStack UndoManager { get; } = new();
    internal NotificationPanels Panels { get; }
    internal MainView Main { get; } = new();
    internal HashSet<string> Selection => Main.Selection;
    internal string? Revealed { get; private set; }
    internal int Reveals { get; private set; }
    internal EditorRequest? Editing { get; private set; }
    internal DateTimeOffset? PausedUntil { get; private set; }
    internal bool IsPaused => PausedUntil > Now;
    internal string? FileProblem => File.Failure ?? (busyMisses >= 3 ? BusyMessage + "." : null);
    internal bool ChangesOff => File.Failure is not null;
    internal Task AutomaticDrain { get; private set; } = Task.CompletedTask;
    internal string? BusyWith => automaticQueue.Count != 0 || activeAutomatic is not null ? "an automatic run is starting"
        : commandRuns.Count != 0 ? "a command is running" : null;
    internal string? CopiedForAgent { get; private set; }
    internal CopyFeedback? Feedback { get; private set; }
    internal string? UndoLine { get; private set; }
    internal event Action? Changed;
    internal void NotifyChanged() => Changed?.Invoke();
    internal bool IsInstalled(Launcher value) => launcher.IsInstalled(value);

    private Reminder? activeAutomatic;
    internal bool RunningAutomatically(string id) => activeAutomatic?.Id == id || automaticQueue.Any(r => r.Id == id);
    internal Reminder? Reminder(string id) => Reminders.FirstOrDefault(r => r.Id == id);
    internal IEnumerable<Reminder> Due => Reminders.Where(r => r.State(Now) == ReminderState.Due).OrderBy(r => r.FireAt);
    internal IEnumerable<Reminder> Upcoming => Reminders.Where(r => r.Status == ReminderStatus.Scheduled && r.FireAt > Now).OrderBy(r => r.FireAt);
    internal IEnumerable<Reminder> PanelDue => Due.Where(r => !RunningAutomatically(r.Id) &&
        (failures.ContainsKey(r.Id) || !r.SeenThisFire && (PopupPrefs.Shows(PopupPrefs.Kind.Due, r) || LateNote(r) is not null)));

    internal LaunchSettings Settings
    {
        get
        {
            var saved = new LaunchSettings(preferences);
            return Foreign ? saved with { AllowAutomaticRuns = false, ClaudeCommand = "", CodexCommand = "", CustomCommand = "" } : saved;
        }
    }

    internal bool AllowsAutomaticRuns => Settings.AllowAutomaticRuns;
    internal bool ShowCount => Json.AsFlag(Preference("showCount")) ?? true;
    internal bool PlaySound => Json.AsFlag(Preference("playSound")) ?? true;
    internal Remind.Option DefaultSnooze => RawValue.Parse<Remind.Option>(Json.AsText(Preference("defaultSnooze")) ?? "") is { } option && Remind.Snooze.Contains(option)
        ? option : Remind.Option.Hour1;

    internal PopupPrefs PopupPrefs
    {
        get => PopupPrefs.FromJson(Preference("popupShow"));
        set => SetPreference("popupShow", value.ToJson());
    }

    internal JsonNode? Preference(string key) => preferences[key];

    private bool ReadPreferences()
    {
        var before = (Settings.NtfyServer, Settings.NtfyTopic);
        try { preferences = Prefs.Snapshot(); }
        catch (Exception error) when (PreferenceProblem(error)) { return false; }
        if (before != (Settings.NtfyServer, Settings.NtfyTopic)) PhoneRevision++;
        if (AppMode == Mode.App && legacyPhoneServer is null) LoadPhoneSecrets();
        return true;
    }

    private static bool PreferenceProblem(Exception error) => error is IOException or UnauthorizedAccessException or TimeoutException;

    private bool TrySetPreference(string key, JsonNode? value)
    {
        try
        {
            Prefs.Set(key, value);
            shownPreferenceFailure = null;
            ReadPreferences();
            return true;
        }
        catch (Exception error) when (PreferenceProblem(error))
        {
            if (shownPreferenceFailure != error.Message)
            {
                shownPreferenceFailure = error.Message;
                Panels.ShowNote("Settings Could Not Be Saved", error.Message, "settings.json");
            }
            return false;
        }
    }

    internal bool SetPreference(string key, JsonNode? value)
    {
        var saved = (key != LaunchSettings.Key.NtfyServer || PinLegacyPhoneSecrets()) && TrySetPreference(key, value);
        if (!saved) ReadPreferences();
        Sync(handle: false);
        return saved;
    }

    internal static Store Create(IReadOnlyDictionary<string, string> env, Func<ReminderStore, Mode, bool, Store> make)
    {
        var scratch = !string.IsNullOrEmpty(env.GetValueOrDefault("AGENT_REMINDERS_STORE"));
        var foreign = scratch || !string.IsNullOrEmpty(env.GetValueOrDefault(AppHome.Variable));
        var demo = env.GetValueOrDefault(DemoVariable) == "1";
        var path = demo && !scratch ? null : Paths.Data(env, "AGENT_REMINDERS_STORE", "reminders.json");
        var store = make(new(path, lockWait: TimeSpan.FromSeconds(2)), demo ? Mode.Demo : Mode.App, foreign);
        if (demo)
        {
            store.Change(null, list => { list.Clear(); list.AddRange(Fixtures.Reminders(store.Now, store.Calendar)); });
            foreach (var (id, failure) in Fixtures.Failures) store.failures[id] = failure;
        }
        return store;
    }

    internal void Start()
    {
        if (started || disposed || AppMode == Mode.Fixture) return;
        started = true;
        if (File.Path is { } path && SynchronizationContext.Current is not null)
            watch = new FolderWatch(Path.GetDirectoryName(path)!, Tick, "runs");
        timers.Tick(TimeSpan.FromSeconds(30), Tick);
        Tick();
    }

    internal void Wake() => Tick();
    internal void RefreshPresentation() => Sync(handle: false);

    internal void Tick()
    {
        if (disposed) return;
        Now = clock.Now;
        ReadPreferences();
        var loaded = Load(observe: started);
        if (loaded && AppMode == Mode.App && Now.Since(lastPrune) > 86_400 &&
            (Reminders.All(r => r.Status == ReminderStatus.Scheduled || Now.Since(r.ClosedAt ?? Now) <= global::AgentReminders.Reminder.KeepClosed)
             || Change(null, list => global::AgentReminders.Reminder.Prune(list, Now), resync: false)))
            lastPrune = Now;
        if (loaded && busyMutation && !Reminders.Any(r => r.NeedsHandling(Now) || r.NeedsRoll(Now, Calendar)))
            ClearBusy();
        Sync(handle: loaded);
        if (started && AppMode == Mode.App) UsageTick?.Invoke();
    }

    private bool Load(bool observe = false)
    {
        if (ChangesOff) return false;
        var loaded = File.Load();
        if (!CheckFile()) return false;
        var old = Reminders;
        Reminders = loaded.Reminders;
        if (observe)
        {
            foreach (var (id, mark) in global::AgentReminders.Reminder.AgentMarks(old, Reminders, Now))
                if (Reminder(id) is { } r) Panels.ShowMark(r, mark);
            foreach (var r in old)
            {
                var current = Reminder(r.Id);
                if (current == r) continue;
                var actor = current?.ClosedBy == "rule" ? EndedBy.Rule : EndedBy.Elsewhere;
                if (current is null || current.DueAt != r.DueAt) Panels.EndReminder(r, actor, Why.Resolved);
                else if (current.SnoozedUntil != r.SnoozedUntil && current.SnoozedUntil is not null) Panels.EndReminder(r, actor, Why.Snoozed);
                else if (current.Status != r.Status && current.Status != ReminderStatus.Scheduled)
                    Panels.EndReminder(r, actor, current.Status == ReminderStatus.Dismissed ? Why.Dismissed : Why.Resolved);
            }
        }
        return true;
    }

    private bool CheckFile(bool mutation = false)
    {
        if (File.Failure is { } failure)
        {
            UndoManager.Clear();
            if (started && shownFailure != failure)
            {
                shownFailure = failure;
                Panels.ShowNote("Reminders File Problem", failure + ".");
            }
            return false;
        }
        if (File.Busy is not null)
        {
            busyMutation |= mutation;
            busyMisses = Math.Min(3, busyMisses + 1);
            return false;
        }
        if (mutation || !busyMutation) ClearBusy();
        return true;
    }

    private void ClearBusy() => (busyMisses, busyMutation) = (0, false);

    internal bool Change(string? undo, Action<List<Reminder>> body, bool resync = true) =>
        Commit(undo, list =>
        {
            body(list);
            global::AgentReminders.Reminder.FollowSeries(list, Now, Calendar);
        }, resync);

    private bool Commit(string? undo, Action<List<Reminder>> body, bool resync)
    {
        if (ChangesOff) return false;
        Now = clock.Now;
        Dictionary<string, Reminder?>? records = null;
        var saved = File.Mutate(file =>
        {
            var before = file.Reminders;
            var list = before.ToList();
            body(list);
            file.Reminders = list.ToValueList();
            records = global::AgentReminders.Reminder.Changes(before, file.Reminders);
            return file.Reminders;
        });
        if (!CheckFile(mutation: true) || saved is null)
        {
            if (resync) Sync(handle: false);
            return false;
        }
        Reminders = saved;
        if (records is { Count: > 0 } && undo is not null) RegisterUndo(records, undo);
        if (resync) Sync();
        return true;
    }

    private void RegisterUndo(Dictionary<string, Reminder?> records, string name)
    {
        revision++;
        UndoManager.Register(name, () =>
        {
            Dictionary<string, Reminder?>? opposite = null;
            if (!Commit(null, list => opposite = global::AgentReminders.Reminder.Swap(list, records), resync: false))
            {
                if (!ChangesOff) UndoManager.Retry();
                Sync(handle: false);
                return;
            }
            if (opposite is { Count: > 0 }) RegisterUndo(opposite, name);
            Sync();
        });
    }

    internal void Undo() => UndoManager.Undo();
    internal void Redo() => UndoManager.Redo();

    private void Sync(bool handle = true)
    {
        if (syncing || disposed) return;
        syncing = true;
        try
        {
            Now = clock.Now;
            if (started && File.Repaired)
            {
                File.Repaired = false;
                Panels.ShowNote("Reminders File Was Unreadable",
                    "Agent Reminders moved it to reminders.broken.json beside it and started with an empty list.");
            }
            if (started && ChangesOff) CheckFile();
            if (started && handle && AppMode == Mode.App) HandleDue();
            var ids = Due.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in failures.Keys.Where(id => !ids.Contains(id) && !launching.Contains(id) &&
                         Reminder(id)?.Status != ReminderStatus.Scheduled).ToArray()) failures.Remove(id);
            skippedAutomatic.IntersectWith(ids);
            Main.Prune(this);
            if (copyUntil <= Now) (CopiedForAgent, Feedback, copyUntil) = (null, null, null);
            if (undoUntil <= Now || undoRevision != revision) (UndoLine, undoUntil) = (null, null);
            if (started) Panels.Sync();
            var next = Reminders.Where(r => r.Status == ReminderStatus.Scheduled)
                .SelectMany(r => new DateTimeOffset?[] { r.FireAt, r.Repeating?.Next(r.DueAt, r.FireAt, Calendar) })
                .Append(PausedUntil).Where(at => at > Now).Min()?.Plus(0.5);
            next = new[] { next, copyUntil, undoUntil, Panels.NextChange }.Where(at => at > Now).Min();
            timers.Next(next, next is null ? null : () => Sync());
        }
        finally { syncing = false; }
        Changed?.Invoke();
        if (started && handle && !draining && automaticQueue.Count > 0 && File.Busy is null)
            AutomaticDrain = DrainAutomatic();
    }

    private bool WaitsForClick(Reminder r) => r.Effective.Action is ReminderAction.Resume or ReminderAction.New &&
        Settings.Launcher == Launcher.Vscode;

    internal string? LateNote(Reminder r)
    {
        var parts = new List<string>();
        if (r.Lateness is { } late && r.LateRule(late) is { } rule)
            parts.Add($"Late by {When.FiresIn(Dates.FromUnix(late), DateTimeOffset.UnixEpoch)} · rule: {rule.Summary}");
        if (r.Status == ReminderStatus.Scheduled && r.RunsAutomatically(r.AppliedRule))
        {
            if (!AllowsAutomaticRuns)
                parts.Add(parts.Count == 0 ? "Set to run automatically — automatic runs are off (Settings)" : "automatic runs are off (Settings)");
            else if (WaitsForClick(r)) parts.Add("Not run automatically: VS Code only fills in the prompt, so it waits for your click");
        }
        if (r.Status == ReminderStatus.Scheduled && skippedAutomatic.Contains(r.Id))
            parts.Add("Not run automatically: too many were missed at once");
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private void HandleDue()
    {
        if (ChangesOff || !Reminders.Any(r => r.NeedsHandling(Now) || r.NeedsRoll(Now, Calendar))) return;
        var at = File.Path is null ? Now : Now.WholeSecond();
        (ValueList<string> Runs, ValueList<string> Skipped) plan = ([], []);
        Reminder[] pending = [];
        var allowed = AllowsAutomaticRuns;
        if (!Change(null, list =>
        {
            pending = list.Where(r => r.NeedsHandling(at) || r.NeedsRoll(at, Calendar)).ToArray();
            plan = global::AgentReminders.Reminder.HandleDue(list, at, allowed, calendar: Calendar);
        }, resync: false)) return;

        var runs = plan.Runs.Select(Reminder).OfType<Reminder>().Where(r => !WaitsForClick(r)).ToArray();
        foreach (var old in pending)
        {
            failures.Remove(old.Id);
            skippedAutomatic.Remove(old.Id);
            if (Reminder(old.Id) is not { } r) continue;
            if (old.DueAt != r.DueAt) Panels.EndReminder(old, EndedBy.Rule, Why.Replaced);
            if (r.HandledAt == at && !runs.Contains(r)) Push(r, r.Status == ReminderStatus.Expired ? PhoneKind.Expired : PhoneKind.Due);
        }
        skippedAutomatic.UnionWith(plan.Skipped);
        foreach (var r in runs) automaticQueue.Enqueue(r);
    }

    private async Task DrainAutomatic()
    {
        draining = true;
        try
        {
            while (!disposed && automaticQueue.TryPeek(out var queued))
            {
                Now = clock.Now;
                // A command may have edited or closed the record while it waited. Use the file, not the tray's copy.
                if (!Load(observe: true))
                {
                    if (ChangesOff) automaticQueue.Clear();
                    Sync(handle: false);
                    break;
                }
                automaticQueue.Dequeue();
                var current = Reminder(queued.Id);
                if (!AllowsAutomaticRuns || current is not { Status: ReminderStatus.Scheduled } ||
                    current.DueAt != queued.DueAt || current.FireAt != queued.FireAt ||
                    !current.RunsAutomatically(current.AppliedRule) || WaitsForClick(current) || launching.Contains(queued.Id))
                {
                    Sync();
                    continue;
                }
                activeAutomatic = current;
                try { await RunCore(current, startNew: false, automatic: true); }
                finally { activeAutomatic = null; Sync(); }
            }
        }
        finally { draining = false; }
    }

    public void Dispose()
    {
        disposed = true;
        watch?.Dispose();
        timers.Tick(TimeSpan.FromSeconds(30), null);
        timers.Next(null, null);
    }
}
