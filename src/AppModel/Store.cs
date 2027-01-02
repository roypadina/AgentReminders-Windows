using System.Text.Json.Nodes;
using PadinaKit;

namespace AgentReminders;

internal sealed record EditorRequest(string? ReminderID = null, Reminder? Template = null)
{
    internal Guid ID { get; } = Guid.NewGuid();
}

internal sealed record LaunchFailure(string Message, LaunchError? Error = null, bool Automatic = false, string? Output = null,
    Store.ClosedRunTarget? ClosedRun = null)
{
    internal bool Matches(Reminder r) => ClosedRun is null || r.CanRunFromHistory && ClosedRun == Store.ClosedTarget(r);
}

/// <summary>Owns the app's state on its synchronization context. File transactions always read under the Core lock.</summary>
internal sealed partial class Store : IDisposable
{
    internal enum Mode { App, Demo, Fixture }
    internal enum CopyFeedback { Menu, Popup, Editor }
    internal const string DemoVariable = "AGENT_REMINDERS_DEMO";
    internal const string CopyForAgentTitle = "Copy for Agent";
    internal const string CopyForAgentTip = "Copy a prompt for an agent session that is already running";
    internal const string CopyForAgentConfirmation = "Copied. Paste it into an agent's session.";
    internal const string BusyMessage = "reminders.json is busy. Try again.";
    internal const string TokenKey = NtfyConfig.TokenName, FallbackKey = NtfyConfig.FallbackName;

    private readonly IClock clock;
    private readonly IAppLauncher launcher;
    private readonly ICommandRunner commands;
    private readonly IPhone phone;
    private readonly IWindows windows;
    private readonly ISecretStore secrets;
    private readonly ITimers timers;
    private readonly HashSet<string> commandRuns = [];
    private readonly HashSet<string> launching = [];
    private readonly HashSet<string> skippedAutomatic = [];
    private readonly Dictionary<string, LaunchFailure> failures = [];
    private FolderWatch? watch;
    private bool started, disposed, draining, syncing, busyMutation, recoveredRunRecord;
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
        historyPath = mode == Mode.App ? ReminderNotices.HistoryPath(file.Path) : null;
        History = new(historyPath);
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
        injectedCalendar = calendar;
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
    private readonly TimeZoneInfo? injectedCalendar;
    internal TimeZoneInfo Calendar { get; private set; }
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
    internal string? FileProblem => File.Failure ?? (busyMisses >= 3 ? (File.Denied is { } denied ? denied + "." : BusyMessage) : null);
    internal bool ChangesOff => File.Failure is not null;
    internal Task AutomaticDrain { get; private set; } = Task.CompletedTask;
    internal string? BusyWith => pendingResults.Count != 0 ? "a run result is waiting to be saved"
        : automaticQueue.Count != 0 ? "an automatic run is starting"
        : commandRuns.Count != 0 ? "a command is running" : launching.Count != 0 ? "a session is starting" : null;
    /// <summary>What Exit asks first. Null: nothing would be lost.</summary>
    internal (string Title, string Text)? QuitWarning(bool unsavedEditor)
    {
        const string unsaved = "The reminder in the editor has changes that are not saved.";
        if (AppMode != Mode.App) return null;
        if (BusyWith is null) return unsavedEditor ? ("Quit Without Saving?", unsaved) : null;
        var titles = Reminders.Where(r => launching.Contains(r.Id) || RunningAutomatically(r.Id)).Select(r => $"“{r.Title}”").ToArray();
        return ("Quit While a Reminder Runs?", (titles.Length == 0 ? "" : $"Not finished: {string.Join(", ", titles)}. ") +
            "Quitting stops a running command and loses its result, and what still waits for its turn will not run by itself." +
            (unsavedEditor ? " " + unsaved : ""));
    }
    internal string? CopiedForAgent { get; private set; }
    internal CopyFeedback? Feedback { get; private set; }
    internal string? UndoLine { get; private set; }
    internal string? UndoRefusal { get; private set; }
    internal event Action? Changed;
    internal void NotifyChanged() => Changed?.Invoke();
    internal bool IsInstalled(Launcher value) => launcher.IsInstalled(value);

    internal Reminder? Reminder(string id) => Reminders.FirstOrDefault(r => r.Id == id);
    internal IEnumerable<Reminder> Due => Reminders.Where(r => r.State(Now) == ReminderState.Due).OrderBy(r => r.FireAt);
    internal IEnumerable<Reminder> Upcoming => Reminders.Where(r => r.Status == ReminderStatus.Scheduled && r.FireAt > Now).OrderBy(r => r.FireAt);
    internal IEnumerable<Reminder> PanelDue => Due.Where(r => ResultPending(r.Id) || !RunningAutomatically(r.Id) &&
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

    private static readonly TimeSpan TickWait = TimeSpan.FromMilliseconds(250);

    private bool ReadPreferences(TimeSpan? wait = null)
    {
        var before = (Settings.NtfyServer, Settings.NtfyTopic);
        try { preferences = Prefs.Snapshot(wait ?? TickWait, strict: true); }
        catch (Exception error) when (PreferenceProblem(error)) { return false; }
        if (before != (Settings.NtfyServer, Settings.NtfyTopic)) PhoneRevision++;
        if (AppMode == Mode.App && legacyPhoneServer is null) LoadPhoneSecrets();
        return !preferences.TryGetPropertyValue(LaunchSettings.Key.AllowAutomaticRuns, out var flag) || Json.AsFlag(flag) is not null;
    }

    private static bool PreferenceProblem(Exception error) => error is IOException or UnauthorizedAccessException or TimeoutException;

    private bool TrySetPreference(string key, JsonNode? value)
    {
        try
        {
            Prefs.Set(key, value, TickWait);
            shownPreferenceFailure = null;
            ReadPreferences(TimeSpan.Zero);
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
        if (!saved) ReadPreferences(TimeSpan.Zero);
        Sync(handle: false);
        return saved;
    }

    internal static Store Create(IReadOnlyDictionary<string, string> env, Func<ReminderStore, Mode, bool, Store> make)
    {
        var scratch = !string.IsNullOrEmpty(env.GetValueOrDefault("AGENT_REMINDERS_STORE"));
        var foreign = scratch || !string.IsNullOrEmpty(env.GetValueOrDefault(AppHome.Variable));
        var demo = env.GetValueOrDefault(DemoVariable) == "1";
        var path = demo ? null : Paths.Data(env, "AGENT_REMINDERS_STORE", "reminders.json");
        var store = make(new(path, lockWait: TickWait), demo ? Mode.Demo : Mode.App, foreign);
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
        StartHistory();
        if (File.Path is { } path && SynchronizationContext.Current is not null)
        {
            var runRecordName = Path.GetFileName(File.RunRecordPath)!;
            watch = new FolderWatch(Path.GetDirectoryName(path)!, Tick,
                historyPath is null ? ["runs", runRecordName] : ["runs", runRecordName, "notices.jsonl", "notices.broken.jsonl"]);
        }
        timers.Tick(TimeSpan.FromSeconds(30), Tick);
        Tick();
    }

    internal void Wake()
    {
        if (injectedCalendar is null)
        {
            TimeZoneInfo.ClearCachedData();
            Calendar = TimeZoneInfo.Local;
        }
        Tick();
    }
    internal void RefreshPresentation() => Sync(handle: false);

    internal void Tick()
    {
        if (disposed) return;
        Now = clock.Now;
        if (started) TrimHistory();
        var loaded = Load(observe: started);
        if (loaded)
        {
            FlushAbandonedTurns();
            RetryRunResults();
        }
        if (loaded && AppMode == Mode.App && Now.Since(lastPrune) > 86_400 &&
            (Reminders.All(r => r.Status == ReminderStatus.Scheduled || Now.Since(r.ClosedAt ?? Now) <= global::AgentReminders.Reminder.KeepClosed)
             || Change(null, list => global::AgentReminders.Reminder.Prune(list, Now), resync: false)))
        {
            lastPrune = Now;
            if (File.RunsDirectory is { } runs)
                _ = Task.Run(() =>
                {
                    try
                    {
                        var at = DateTimeOffset.UtcNow;
                        CommandRunner.RemoveOldLogs(runs, at);
                        TerminalLauncher.RemoveOldRuns(runs, at);
                    }
                    catch (Exception error) when (PreferenceProblem(error)) { }
                });
        }
        if (loaded && busyMutation && !Reminders.Any(r => r.NeedsHandling(Now) || r.NeedsRoll(Now, Calendar)))
            ClearBusy();
        Sync(handle: loaded && File.Busy is null);
        if (started && AppMode == Mode.App) UsageTick?.Invoke();
    }

    private bool Load(bool observe = false)
    {
        if (ChangesOff) return false;
        var loaded = File.Load(started && AppMode == Mode.App && !recoveredRunRecord ? RecoverRunRecord : null);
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

    private void RecoverRunRecord(ReminderFile file)
    {
        var own = automaticQueue.Select(run => run.RecordID).Concat(activeRunRecords.Values).OfType<Guid>().ToHashSet();
        file.Runs = file.Runs.CutOff(own).Prune(file.Reminders, Now);
        recoveredRunRecord = true;
    }

    private bool CheckFile(bool mutation = false)
    {
        if (File.Failure is { } failure)
        {
            UndoManager.Clear();
            if (started && shownFailure != failure)
            {
                shownFailure = failure;
                Panels.ShowNote("Reminders File Problem", failure + ".", "reminders.json");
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

    internal bool Change(string? undo, Action<List<Reminder>> body, bool resync = true)
    {
        Dictionary<string, string>? successors = undo is null ? null : [];
        return Commit(undo, (list, file) =>
        {
            body(list);
            FollowSeries(file, list, Now, r => launching.Contains(r.Id), successors);
        }, resync, successors);
    }

    private bool Commit(string? undo, Action<List<Reminder>> body, bool resync, Dictionary<string, string>? successors = null,
        ReminderNotices.Origin origin = ReminderNotices.Origin.App) =>
        Commit(undo, (list, _) => body(list), resync, successors, origin);

    private void FollowSeries(ReminderFile file, List<Reminder> list, DateTimeOffset at, Func<Reminder, bool> exclude,
        Dictionary<string, string>? successors = null)
    {
        successors ??= [];
        global::AgentReminders.Reminder.FollowSeries(list, at, Calendar, exclude, successors);
        foreach (var (child, parent) in successors) file.Runs = file.Runs.Follow(child, parent);
    }

    private bool Commit(string? undo, Action<List<Reminder>, ReminderFile> body, bool resync, Dictionary<string, string>? successors = null,
        ReminderNotices.Origin origin = ReminderNotices.Origin.App, Action<ReminderFile, bool>? finish = null)
    {
        if (ChangesOff) return false;
        Now = clock.Now;
        Dictionary<string, Reminder?>? records = null;
        ValueList<Reminder> before = [];
        var saved = File.Mutate(file =>
        {
            before = file.Reminders;
            var list = before.ToList();
            // A move can clear a completed fire's marker, including the first move after a restart.
            foreach (var r in before)
                if (r.Status == ReminderStatus.Scheduled && r.LastRunFor == r.FireAt) ran.Add(RunFire(r));
            body(list, file);
            // The user's edit is undoable. Remembering a completed run is part of saving it.
            if (undo is not null) records = global::AgentReminders.Reminder.Changes(before, list);
            MarkKnownRuns(list);
            file.Reminders = list.ToValueList();
            return file.Reminders;
        }, finish: finish);
        if (!CheckFile(mutation: true) || saved is null)
        {
            if (resync) Sync(handle: false);
            return false;
        }
        Reminders = saved;
        var at = Now;
        if (before != saved)
        {
            RecordHistory(history =>
            {
                var both = origin == ReminderNotices.Origin.Undo
                    ? before.Select(r => r.Id).Intersect(saved.Select(r => r.Id), StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal)
                    : null;
                foreach (var change in ReminderNotices.Steps(before, saved, origin, at))
                    if (both is null || both.Contains(change.Entry.Refs["reminder"])) ReminderNotices.Record(history, change);
            });
        }
        if (records is { Count: > 0 } && undo is not null)
            RegisterUndo(records, undo, successors, undo == "Delete" ? RemoveHistory(records.Keys) : null);
        if (resync) Sync();
        return true;
    }

    private void RegisterUndo(Dictionary<string, Reminder?> records, string name, Dictionary<string, string>? successors,
        Task<IReadOnlyList<NoticeEntry>>? deletedHistory = null)
    {
        var expected = records.Keys.ToDictionary(id => id, id => OnDisk(Reminder(id)), StringComparer.Ordinal);
        revision++;
        UndoManager.Register(name, () =>
        {
            Dictionary<string, Reminder?>? opposite = null;
            var ranAlready = new List<string>();
            var refusal = "a reminder changed elsewhere";
            if (!Commit(null, list =>
            {
                if (expected.Any(entry => !Unchanged(list.FirstOrDefault(r => r.Id == entry.Key), entry.Value, records[entry.Key]))) return;
                if (records.Values.Any(r => r?.Repeating is not null) &&
                    records.Any(entry => entry.Value is null && launching.Contains(entry.Key)))
                {
                    refusal = "a reminder is still running";
                    UndoManager.Retry();
                    return;
                }
                var restoring = successors is { Count: > 0 } ? new(records, StringComparer.Ordinal) : records;
                if (successors is not null)
                    foreach (var (childID, parentID) in successors)
                    {
                        if (!records.TryGetValue(childID, out var back)) continue;
                        if (back is null && restoring.GetValueOrDefault(parentID) is { } parent &&
                            list.Find(r => r.Id == childID) is { } child)
                            restoring[parentID] = parent.KeepingRunTimes(child).RememberRun(child, now: null);
                        else if (back is not null && list.Find(r => r.Id == parentID) is { } before)
                            restoring[childID] = back.KeepingRunTimes(before).RecallRun();
                    }
                opposite = global::AgentReminders.Reminder.Swap(list, restoring, keepRunState: false);
                for (var i = 0; i < list.Count; i++)
                {
                    if (!opposite.TryGetValue(list[i].Id, out var current)) continue;
                    if (current is not null)
                    {
                        list[i] = list[i].KeepingRunTimes(current);
                        if (current.DueAt != list[i].DueAt)
                            list[i] = list[i].RememberRun(current, Now,
                                current.DueAt > Now && HasRunAtPlannedTime(current)).RecallRun();
                    }
                    if (current is not null && current != expected[current.Id] && SameFire(list[i], current))
                    {
                        list[i] = list[i] with { HandledAt = current.HandledAt, LastRunFor = current.LastRunFor };
                        if (list[i].Status == current.Status)
                            list[i] = list[i] with
                            {
                                SeenAt = current.SeenAt, AgentDoneAt = current.AgentDoneAt,
                                AgentBy = current.AgentBy, AgentNote = current.AgentNote,
                            };
                    }
                    list[i] = BroughtBack(list[i], current, ranAlready);
                }
            }, resync: false, origin: ReminderNotices.Origin.Undo))
            {
                if (!ChangesOff) UndoManager.Retry();
                Sync(handle: false);
                return;
            }
            ranAlready.ForEach(id => DropTurns(id));
            if (opposite is { Count: > 0 })
            {
                Task<IReadOnlyList<NoticeEntry>>? removed = null;
                if (name == "Delete")
                {
                    if (deletedHistory is not null) RestoreHistory(deletedHistory, Now);
                    else removed = RemoveHistory(opposite.Keys.Where(id => Reminder(id) is null));
                }
                RegisterUndo(opposite, name, successors, removed);
            }
            else
            {
                UndoLine = null;
                UndoRefusal = $"Could not {UndoManager.CurrentAction}: {refusal}.";
                undoRevision = ++revision;
                undoUntil = Now.Plus(10);
            }
            Sync();
        });
    }

    /// <summary>As the change left it. What the app or an agent noted since stays, when going back keeps its time and state.</summary>
    private bool Unchanged(Reminder? current, Reminder? expected, Reminder? back)
    {
        if (current == expected) return true;
        if (current is null || expected is null) return false;
        expected = expected with { RanTimes = current.RanTimes };
        if (SameFire(current, expected) && current.LastRunFor is { } fire && ran.Contains((current.Id, current.DueAt, fire)))
            expected = fire == current.FireAt ? MarkRun(expected) : expected with { LastRunFor = fire };
        return current == expected ||
            back is not null && back.Status == current.Status && SameFire(back, current) && current == expected with
        {
            HandledAt = current.HandledAt, SeenAt = current.SeenAt, AgentDoneAt = current.AgentDoneAt,
            AgentBy = current.AgentBy, AgentNote = current.AgentNote,
        };
    }

    /// <summary>Undo and Redo start nothing: a planned time that came due meanwhile, or had a run before, comes back for a click.</summary>
    private Reminder BroughtBack(Reminder r, Reminder? current, List<string> ranAlready)
    {
        var active = running.GetValueOrDefault(r.Id);
        var sameFireRunning = active is not null && SameFire(active, r);
        if (closedRuns.Contains((r.Id, r.DueAt))) r = RememberClosedRun(r);
        var at = File.Path is null ? Now : Now.WholeSecond();
        if (active?.CanRunFromHistory == true) return DeferClosedRoll(r, at);
        bool Ran() => r.LastRunFor == r.FireAt || ran.Contains(RunFire(r));
        // An in-flight run may still fail to start. Its result will decide what counts.
        if (r.Status != ReminderStatus.Scheduled) return ran.Contains(RunFire(r)) ? MarkRun(r) : r;
        if (sameFireRunning && SameAction(active!, r)) return r;
        if (Ran()) r = MarkRun(r); // the count matters if it rolls below
        // A running automatic action still occupies its queue entry until its result.
        var waiting = !sameFireRunning && WaitingForTurn(r);
        if (current?.Status == ReminderStatus.Scheduled && current.Auto == r.Auto && SameFire(current, r) && SameAction(current, r) ||
            waiting && !Ran()) return r;
        if (r.NeedsRoll(at, Calendar))
        {
            // The run result counts against this slot before the restored action rolls.
            if (sameFireRunning) return r with { HandledAt = at };
            if (!(r.LastRunFor >= r.DueAt) && active?.DueAt != r.DueAt && HasStartedClaim(r))
                r = r with { LastRunFor = r.DueAt };
            r = r.Roll(at, Calendar);
        }
        if (Ran())
        {
            ranAlready.Add(r.Id);
            return MarkRun(r);
        }
        if (!r.NeedsHandling(at)) return r;
        var handling = r.HandlingAt(at.Since(r.FireAt), allowed: true);
        return handling == global::AgentReminders.Reminder.Handling.Run ||
            handling == global::AgentReminders.Reminder.Handling.Panel && active is not null
            ? r with { HandledAt = at } : r;
    }

    private Reminder? OnDisk(Reminder? r) => r is null || File.Path is null ? r : global::AgentReminders.Reminder.FromJson(r.ToJson());

    internal void Undo()
    {
        if (UndoManager.Undo()) ShowBusyAction();
    }

    internal void Redo()
    {
        if (UndoManager.Redo()) ShowBusyAction();
    }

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
                Panels.ShowNote("Reminders File Was Unreadable", File.RepairMessage ?? "Agent Reminders started with an empty list.", "reminders.json");
            }
            if (started && ChangesOff) CheckFile();
            // A problem with the file keeps its place; the news waits behind it.
            if (started && !IsPaused && heldNews is { } news && Panels.ShowNote("Earlier run finished", news) != Guid.Empty) heldNews = null;
            if (started && handle && AppMode == Mode.App)
            {
                RecoverInterrupted();
                handle = ReadPreferences();
                HandleDue(readable: handle);
            }
            var ids = Due.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var (id, failure) in failures.ToArray())
            {
                var reminder = Reminder(id);
                var keep = failure.ClosedRun is not null
                    ? reminder is not null && failure.Matches(reminder)
                    : ids.Contains(id) || launching.Contains(id) || reminder?.Status == ReminderStatus.Scheduled;
                if (!keep) failures.Remove(id);
            }
            skippedAutomatic.IntersectWith(ids);
            Main.Prune(this);
            if (copyUntil <= Now) (CopiedForAgent, Feedback, copyUntil) = (null, null, null);
            if (undoUntil <= Now || undoRevision != revision) (UndoLine, UndoRefusal, undoUntil) = (null, null, null);
            if (started) Panels.Sync();
            var next = Reminders.Where(r => r.Status == ReminderStatus.Scheduled)
                .SelectMany(r => new DateTimeOffset?[] { r.FireAt, r.Repeating?.Next(r.DueAt, r.FireAt, Calendar) })
                .Append(PausedUntil).Where(at => at > Now).Min()?.Plus(0.5);
            next = new[] { next, copyUntil, undoUntil, Panels.NextChange }.Where(at => at > Now).Min();
            timers.Next(next, next is null ? null : Tick);
        }
        finally { syncing = false; }
        Changed?.Invoke();
        if (started && handle && !draining && automaticQueue.Count > 0 && pendingResults.Count == 0 &&
            File.Busy is null)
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

    public void Dispose()
    {
        disposed = true;
        FlushAbandonedTurns();
        if (commandRuns.Count != 0)
            File.TryChangeRunRecord(record =>
            {
                foreach (var id in commandRuns)
                    if (activeRunRecords.GetValueOrDefault(id) is { } entry &&
                        record.Runs.Any(run => run.Id == entry && run.Result == RunRecord.Result.Started))
                        record = record.End(entry, RunRecord.Result.Unknown);
                return record;
            });
        if (started && AppMode == Mode.App) RemoveOrphanClaims();
        watch?.Dispose();
        timers.Tick(TimeSpan.FromSeconds(30), null);
        timers.Next(null, null);
        StopHistory();
    }
}
