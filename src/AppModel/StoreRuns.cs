using PadinaKit;

namespace AgentReminders;

internal sealed partial class Store
{
    internal Task<string?>? Run(string id, bool startNew = false, Reminder? shown = null, bool fromHistory = false)
    {
        if (disposed) return null;
        Task<string?>? OffTurn()
        {
            var current = Reminder(id);
            var at = clock.Now;
            foreach (var turn in automaticQueue.Where(turn => turn.Notice.Id == id &&
                (current?.Status != ReminderStatus.Scheduled || !SameFire(turn.Notice, current) || current.FireAt > at ||
                 current.HandlingAt(at.Since(current.FireAt), AllowsAutomaticRuns) != global::AgentReminders.Reminder.Handling.Run ||
                 WaitsForClick(current))))
                AbandonTurn(turn);
            return null;
        }

        if (ChangesOff || launching.Contains(id)) return OffTurn();
        var shownNotes = shown is null ? Reminder(id)?.Notes : null;
        Now = clock.Now;
        if (!Load(observe: started)) { Sync(handle: false); return OffTurn(); }
        if (File.Denied is { } denied)
        {
            // It would run, and nothing could say so: after a restart it would run again.
            Panels.ShowNote("Nothing Changed", denied + ".", "reminders.json");
            Sync(handle: false);
            return OffTurn();
        }
        var kind = startNew ? ActionKind.StartNewSession : ActionKind.Run;
        var current = Reminder(id);
        if (shown is not null && !NotificationContent.Matches(shown, current, kind) ||
            shownNotes is not null && current?.Notes != shownNotes)
        {
            Sync(handle: false);
            return OffTurn();
        }
        if (current is not { } r || r.Effective.Action == ReminderAction.Remind ||
            r.Status != ReminderStatus.Scheduled && !(fromHistory && r.CanRunFromHistory)) return OffTurn();
        if (fromHistory && startNew &&
            (failures.GetValueOrDefault(id) is not { Error.OffersNewSession: true } fallback || !fallback.Matches(r))) return OffTurn();
        if (WaitingForTurn(r))
        {
            if (fromHistory) return OffTurn();
            Panels.ShowNote("It Runs by Itself", "This reminder will run after the one before it.", "");
            return OffTurn();
        }
        if (AppMode == Mode.App)
        {
            var manual = new ManualRun();
            if (!r.NeedsHandling(Now))
            {
                // Nothing would know of a run that cannot be saved, and it would run again when it comes due.
                if (!File.CanSave(file => StageManualRun(file, r, manual), (file, saved) => MarkManualRun(file, manual, saved)))
                {
                    ShowBusyAction();
                    Sync(handle: false);
                    return OffTurn();
                }
                return RunByHand(manual, startNew, fromHistory);
            }
            // A click can reach a due card before a refused handling pass has been retried.
            if (HandleManualFire(r, shown, kind, manual) is { Status: ReminderStatus.Scheduled } ready &&
                (shown is null || NotificationContent.Matches(shown, ready, kind)))
                return RunByHand(manual, startNew, fromHistory);
            Sync(handle: false);
            return OffTurn();
        }
        failures[id] = new("The demo never starts a session.");
        Sync(handle: false);
        return OffTurn();
    }

    private sealed class ManualRun
    {
        internal Reminder? Notice { get; set; }
        internal Guid? Entry { get; set; }
        internal string RunID { get; } = Guid.NewGuid().ToString("D");
        internal bool RetryingClaim { get; set; }
    }

    private void StageManualRun(ReminderFile file, Reminder r, ManualRun manual)
    {
        foreach (var turn in automaticQueue.Where(turn => turn.Notice.Id == r.Id))
            file.Runs = EndWaiting(file.Runs, turn.RecordID);
        file.Runs = file.Runs.Begin(r, RunRecord.Actor.User, RunRecord.Result.Started, clock.Now, out var entry);
        manual.Notice = r;
        manual.Entry = entry;
    }

    private void MarkManualRun(ReminderFile file, ManualRun manual, bool saved)
    {
        if (manual.Notice is not { } r) return;
        if (saved) DropTurns(r.Id, record: false);
        else if (manual.Entry is { } entry) file.Runs = file.Runs.End(entry, null);
    }

    private Task<string?>? RunByHand(ManualRun manual, bool startNew, bool preservePopup)
    {
        var r = manual.Notice!;
        try
        {
            // Marked on disk before it starts: if the app ends meanwhile, its planned time must not run again by itself.
            // Also without automatic runs: they can be turned on while it runs.
            var token = ReminderStore.ClaimToken(manual.RunID, fromClosed: r.CanRunFromHistory);
            if (File.ClaimPath(r) is { } path && !Files.Claim(path, token))
            {
                manual.RetryingClaim = Files.Read(path, TimeSpan.Zero) is { } before && Started(path, before);
                if (!manual.RetryingClaim) Files.Write(path, token);
            }
        }
        catch (Exception error) when (PreferenceProblem(error))
        {
            if (manual.Entry is { } entry) File.TryChangeRunRecord(record => record.End(entry, null));
            Panels.ShowNote("Nothing Changed", error.Message);
            Sync(handle: false);
            return null;
        }
        return RunCore(r, startNew, automatic: null, runID: manual.RunID, preservePopup: preservePopup,
            retryingClaim: manual.RetryingClaim, entry: manual.Entry);
    }

    private Reminder? HandleManualFire(Reminder shown, Reminder? pressed, ActionKind kind, ManualRun manual)
    {
        Reminder? handled = null;
        var saved = Commit(null, (list, file) =>
        {
            var i = list.FindIndex(r => r.Id == shown.Id && r.DueAt == shown.DueAt && r.FireAt == shown.FireAt);
            if (i < 0)
            {
                if (pressed is null) FollowSeries(file, list, Now, other => launching.Contains(other.Id));
                return;
            }
            var current = list[i];
            if (pressed is not null && !NotificationContent.Matches(pressed, current, kind)) return;
            var at = File.Path is null ? Now : Now.WholeSecond();
            if (IsUnmarkedRun(current)) list[i] = MarkRun(current);
            else if (current.NeedsHandling(at))
            {
                var how = current.HandlingAt(at.Since(current.FireAt), allowed: false);
                current = current with { HandledAt = at };
                if (how == global::AgentReminders.Reminder.Handling.Expire)
                    current = current.Closed(ReminderStatus.Expired, "rule", at);
                list[i] = current; // saved either way; Run compares it with what was pressed
            }
            handled = list[i];
            FollowSeries(file, list, Now, other => launching.Contains(other.Id));
            if (handled.Status == ReminderStatus.Scheduled && handled.Effective.Action != ReminderAction.Remind &&
                (pressed is null || NotificationContent.Matches(pressed, handled, kind)))
                StageManualRun(file, handled, manual);
        }, resync: false, origin: ReminderNotices.Origin.Clock, finish: (file, wrote) => MarkManualRun(file, manual, wrote));
        if (saved && handled?.Status == ReminderStatus.Expired)
        {
            Panels.EndReminder(shown, EndedBy.Rule, Why.Resolved);
            Push(handled, PhoneKind.Expired);
        }
        return saved && handled?.DueAt == shown.DueAt && handled.FireAt == shown.FireAt && handled.Effective.Action != ReminderAction.Remind
            ? handled : null;
    }

    private sealed record RunResult(Reminder Notice, string? Session, DateTimeOffset Start, DateTimeOffset End,
        AutomaticClaim? Automatic, int? Status, string? Failure, LaunchError? Error, string? Output, string? Warning,
        bool PreservePopup, bool RetryingClaim, Guid? Entry, RunRecord.Result? RecordOutcome)
    {
        // A command that started but failed before its fire can still run at that time.
        internal bool CountsForFire => Failure is null || Status is not null && End >= Notice.FireAt;
    }
    private readonly Dictionary<string, RunResult> pendingResults = [];
    private readonly Dictionary<string, Guid> pendingNotes = [];
    private string? heldNews;
    private readonly Dictionary<string, Reminder> running = [];
    private readonly Dictionary<string, Guid?> activeRunRecords = [];
    private readonly HashSet<(string, DateTimeOffset)> closedRuns = [];
    private readonly HashSet<(string, DateTimeOffset, DateTimeOffset)> ran = []; // the fires that had a run: Undo may bring one back
    private static (string, DateTimeOffset, DateTimeOffset) RunFire(Reminder r) => (r.Id, r.DueAt, r.FireAt);

    private bool HasRunAtPlannedTime(Reminder r) =>
        running.GetValueOrDefault(r.Id)?.DueAt == r.DueAt ||
        ran.Contains((r.Id, r.DueAt, r.DueAt)) || File.HasRunClaim(r, spentClaims);

    private bool IsUnmarkedRun(Reminder r) =>
        r.Status == ReminderStatus.Scheduled && !(r.HandledAt >= r.FireAt) && ran.Contains(RunFire(r));

    private void MarkKnownRuns(List<Reminder> list)
    {
        if (ran.Count == 0) return;
        for (var i = 0; i < list.Count; i++)
            if (IsUnmarkedRun(list[i])) list[i] = MarkRun(list[i]);
    }

    private static Reminder MarkRun(Reminder r) => r with
    {
        HandledAt = r.HandledAt >= r.FireAt ? r.HandledAt : r.FireAt,
        LastRunFor = r.FireAt,
    };

    internal bool ResultPending(string id) => pendingResults.ContainsKey(id);
    internal string? PendingResultMessage(string id) => pendingResults.GetValueOrDefault(id) is not { } result ? null :
        result.Status is not null || result.Failure is null
            ? "This reminder ran, but its result could not be saved. Agent Reminders will try saving it again."
            : "The result could not be saved. Agent Reminders will try saving it again.";

    private async Task<string?> RunCore(Reminder notice, bool startNew, AutomaticClaim? automatic, Action? confirm = null, string? runID = null,
        bool preservePopup = false, bool retryingClaim = false, Guid? entry = null)
    {
        var id = notice.Id;
        var r = notice.Effective;
        runID ??= automatic?.RunID;
        string? unavailable = null;
        if (startNew && failures.GetValueOrDefault(id)?.Error is { OffersNewSession: true } fallback)
        {
            unavailable = fallback.Kind == LaunchError.Kinds.FolderGone
                ? $"The folder this reminder was for ({fallback.Detail}) no longer exists, so this session started in the home folder."
                : $"The session that set this reminder ({fallback.Detail}) was no longer available, so this is a new session.";
            r = r with { Action = ReminderAction.New, SessionID = null, ConfigDir = null,
                Cwd = fallback.Kind == LaunchError.Kinds.FolderGone ? Home : r.Cwd };
        }

        var start = clock.Now.WholeSecond();
        var command = r.Action == ReminderAction.Command;
        var settings = Settings;
        // VS Code owns the new session ID. Codex also assigns its own.
        var newSession = r.Action == ReminderAction.New && r.Agent == AgentKind.Claude && settings.Launcher != Launcher.Vscode
            ? Guid.NewGuid().ToString("D") : null;
        var session = r.Action == ReminderAction.Resume ? r.SessionID : newSession;
        var request = new LaunchRequest(settings, automatic is not null, unavailable, newSession, runID, confirm,
            automatic is null ? null : HandOff);
        void HandOff()
        {
            StartAutomaticRecord(automatic!, notice);
            activeRunRecords[id] = automatic!.RecordID;
        }
        string? failure = null, log = null, warning = null;
        LaunchError? planError = null;
        int? status = null;
        var doubt = false;
        DateTimeOffset? commandBegan = null;
        var oldFailure = failures.GetValueOrDefault(id);
        failures.Remove(id);
        launching.Add(id);
        running[id] = notice;
        activeRunRecords[id] = entry;
        if (command) commandRuns.Add(id);
        Sync(handle: false);
        try
        {
            if (command)
            {
                (string Cwd, string Command) plan;
                try { plan = await Task.Run(() => LaunchPlanner.CommandPlan(r, Home)); }
                finally { confirm?.Invoke(); }
                start = clock.Now.WholeSecond();
                var name = global::AgentReminders.Reminder.LogName(id, start)
                    ?? throw LaunchError.BadCommand("The reminder's id is not valid");
                var folder = File.RunsDirectory ?? Path.Combine(Home, "runs");
                log = Path.Combine(folder, name);
                if (disposed)
                {
                    EndRun(id);
                    return "Agent Reminders is closing.";
                }
                request.HandOff?.Invoke();
                var ran = await commands.Run(plan.Command, plan.Cwd, log, () =>
                {
                    commandBegan = clock.Now;
                    if (runID is not null && File.RunsDirectory is { } runs)
                    {
                        try { Files.Claim(AgentRun.StartedPath(runs, runID)); }
                        catch (Exception error) when (PreferenceProblem(error)) { }
                    }
                    RecordRunNotice(notice, ReminderNotices.RunStarted(notice, r.Action, automatic is not null, start), automatic is not null);
                });
                (status, warning) = (ran.Status, ran.OutputWarning);
                failure = ran.TimedOut ? "The command did not finish within 10 minutes and was stopped" :
                    ran.Status == 0 ? null : FormattableString.Invariant($"The command exited with status {ran.Status}");
            }
            else
            {
                var answer = await launcher.Launch(r, request);
                (failure, doubt) = (answer.Error, answer.Doubt);
            }
        }
        catch (AutomaticRunDeferred)
        {
            EndRun(id);
            if (oldFailure is not null) failures[id] = oldFailure;
            throw;
        }
        catch (LaunchError error)
        {
            planError = error;
            failure = error.Message;
        }
        catch (Exception error)
        {
            failure = command ? $"Couldn't start the command: {error.Message}" : error.Message;
        }

        if (!disposed && Reminder(id) is not null)
        {
            var actor = automatic is null ? NoticeWho.You : NoticeWho.Rule;
            if (failure is not null)
                RecordRunNotice(notice, new(clock.Now, NoticeWhat.RunFailed, actor,
                    status is not null ? "exit" : ReminderNotices.FailureCode(planError)), automatic is not null && status is null);
            else if (!command)
                RecordRunNotice(notice, ReminderNotices.RunStarted(notice, r.Action, automatic is not null, clock.Now), automatic is not null);
        }

        var end = clock.Now;
        // The start callback is evidence even if reading the command's result threw, or the clock went back.
        var spent = commandBegan is { } began && (automatic is not null || began >= notice.FireAt || end >= notice.FireAt);
        RunRecord.Result? outcome = failure is null ? RunRecord.Result.Ran : doubt ? RunRecord.Result.Doubt :
            spent ? RunRecord.Result.Failed : null;
        var result = new RunResult(notice, session, start, end, automatic, status, failure, planError,
            log is not null && System.IO.File.Exists(log) ? log : null, warning, preservePopup, retryingClaim,
            automatic is null ? entry : automatic.RecordID, outcome);
        pendingResults[id] = result;
        if (result.CountsForFire)
        {
            ran.Add(RunFire(notice));
            if (notice.CanRunFromHistory)
            {
                closedRuns.Add((id, notice.DueAt));
                ran.Add((id, notice.DueAt, notice.DueAt));
            }
        }
        var saved = SaveRunResult(result);
        if (!disposed)
        {
            if (!saved && (IsPaused || Reminder(id)?.State(clock.Now) != ReminderState.Due))
                pendingNotes[id] = Panels.ShowNote("Run Result Waiting to Save", PendingResultMessage(id)!);
            Sync(handle: saved);
        }
        return failure ?? (saved ? null : ChangeRefusal ?? PendingResultMessage(id));
    }

    private void EndRun(string id)
    {
        launching.Remove(id);
        running.Remove(id);
        activeRunRecords.Remove(id);
        commandRuns.Remove(id);
    }

    private void RetryRunResults()
    {
        foreach (var result in pendingResults.Values.ToArray())
            if (!SaveRunResult(result)) break;
    }

    internal static bool SameAction(Reminder a, Reminder b) =>
        ActionFields(a) == ActionFields(b) && ActionFields(a.Effective) == ActionFields(b.Effective);

    internal readonly record struct RunAction(ReminderAction Action, AgentKind Agent, string? Session, string? Folder,
        string Prompt, string Command, string? Config, bool CloseWhenDone);

    internal sealed record ClosedRunTarget((Guid Id, string At) Fire, ReminderStatus Status, string Title, string Notes,
        RunAction Saved, RunAction Effective);

    internal static ClosedRunTarget ClosedTarget(Reminder r) =>
        new(ReminderNotices.Fire(r), r.Status, r.Title, r.Notes, ActionFields(r), ActionFields(r.Effective));

    private static RunAction ActionFields(Reminder r) =>
        new(r.Action, r.Agent, r.SessionID, r.Cwd, r.Prompt, r.Command, r.ConfigDir, r.CloseWhenDone);

    private Reminder RollRestored(Reminder r, DateTimeOffset at)
    {
        var rolled = r.Roll(at, Calendar);
        return rolled.NeedsHandling(at) &&
            rolled.HandlingAt(at.Since(rolled.FireAt), allowed: true) != global::AgentReminders.Reminder.Handling.Expire
            ? rolled with { HandledAt = at } : rolled;
    }

    private bool SaveRunResult(RunResult result)
    {
        var (notice, session, start, end, auto, status, failure, error, log, warning, preservePopup, retryingClaim, entry, _) = result;
        var id = notice.Id;
        var automatic = auto is not null;
        var fromClosed = notice.CanRunFromHistory;
        Reminder? outcome = null;
        var stillScheduled = false;
        var changedAction = false;
        var push = false;
        ValueList<(string Id, Reminder.AgentMark Mark)> marks = [];
        if (!Commit(null, (list, file) =>
        {
            if (entry is { } run) file.Runs = file.Runs.End(run, result.RecordOutcome);
            var i = list.FindIndex(r => r.Id == id);
            if (i < 0) return;
            var current = list[i];
            if (!fromClosed && current.Repeating is not null && !result.CountsForFire && !RanBefore(result))
                list[i] = current = ForgetProvisionalRun(current, notice);
            push = current.Push == true;
            var sameFire = SameFire(current, notice);
            changedAction = !sameFire || !SameAction(current, notice);
            if (fromClosed)
            {
                changedAction |= current.Status != notice.Status;
                list[i] = outcome = SettleClosedRun(current, result, unchanged: !changedAction);
                return;
            }
            if (sameFire && current.Status != ReminderStatus.Scheduled && result.CountsForFire)
                list[i] = current = MarkRun(current);
            if (changedAction)
            {
                // Keep earlier history until the scheduler has checked the slot it rolls onto.
                if (result.CountsForFire && current.DueAt != notice.DueAt && notice.DueAt > end)
                    list[i] = current.RememberRun(notice, now: null, claimed: true);
                if (result.CountsForFire && !sameFire && current.DueAt == notice.DueAt)
                {
                    // Reopen can clear the snooze of a command that was already running for this time.
                    if (current.FireAt == current.DueAt)
                        list[i] = MarkRun(current) with { LastRunFor = notice.FireAt };
                    else if (notice.FireAt == notice.DueAt) list[i] = current with { LastRunFor = notice.FireAt };
                }
                if (current.Status == ReminderStatus.Scheduled && sameFire)
                {
                    var marked = result.CountsForFire ? MarkRun(current) : current;
                    // Undo let the earlier action finish before rolling to the slot already due at Undo.
                    if (current.HandledAt is { } at && at > (notice.HandledAt ?? notice.FireAt) && marked.NeedsRoll(at, Calendar))
                        marked = RollRestored(marked, at);
                    list[i] = marked;
                }
                return;
            }
            stillScheduled = current.Status == ReminderStatus.Scheduled;
            var after = current;
            if (status is { } exit)
                after = current.RanCommand(exit, start, end.WholeSecond(), beforeLaunch: notice);
            else if (failure is null && stillScheduled)
                after = current.Launched(session, end.WholeSecond(), automatic, beforeLaunch: notice);
            if (stillScheduled && failure is null && after.Status == ReminderStatus.Done) after = MarkRun(after);
            // Started early and still running when it came due: that was its run, also when it failed.
            if (after.NeedsHandling(end)) after = after with { HandledAt = after.FireAt };
            list[i] = outcome = after;
            marks = global::AgentReminders.Reminder.AgentMarks(Reminders, [after], clock.Now);
            if (status is not null || failure is null)
                FollowSeries(file, list, end, r => r.Id != id);
        }, resync: false, origin: fromClosed ? ReminderNotices.Origin.Clock : ReminderNotices.Origin.App)) return false;

        pendingResults.Remove(id);
        EndRun(id);
        // A retry that failed to start leaves the earlier run's claim as evidence.
        if (interrupted.Remove(id, out var old) && !result.CountsForFire && old.LastRunFor != old.DueAt) ReleaseTimes(old);
        if (result.CountsForFire) ReleaseTimes(notice);
        else if (!retryingClaim) ReleaseClaim(notice);
        if (disposed) return true;
        if (pendingNotes.Remove(id, out var note)) Panels.ClearNote(note);

        foreach (var (_, mark) in marks) Panels.ShowMark(outcome!, mark);
        if (changedAction && !preservePopup) // Sync shows it, after a pause when alerts are paused.
            heldNews = Look.Join("\n", heldNews, failure is null ? $"{notice.Title} ran before the reminder was edited."
                : $"{notice.Title} failed before the reminder was edited. {failure}", warning);
        else if (!changedAction && warning is not null && (failure is null || !stillScheduled))
            Panels.ShowNote(notice.Title, warning, "Command output");
        if (failure is not null)
        {
            if (stillScheduled || fromClosed && !changedAction && outcome is not null)
                failures[id] = new(Look.Join("\n", failure, warning)!, error, automatic, log,
                    fromClosed ? ClosedTarget(notice) : null);
            LaunchFailed?.Invoke();
        }
        else
        {
            Count(automatic ? "autoRuns" : "launched");
            CountActed(automatic);
            if (stillScheduled) Panels.EndReminder(notice, automatic ? EndedBy.Rule : EndedBy.You, Why.Acted, exactFire: preservePopup);
        }
        if (automatic)
        {
            if (failure is null && stillScheduled && !IsPaused && PopupPrefs.Shows(PopupPrefs.Kind.Ran, outcome!))
                Panels.ShowRan(outcome!, notice);
            Push(outcome ?? (notice with { Push = push }), failure is null ? PhoneKind.Ran : PhoneKind.Failed, notice);
        }
        return true;
    }

    private Reminder SettleClosedRun(Reminder current, RunResult result, bool unchanged)
    {
        var notice = result.Notice;
        var deferredAt = current.HandledAt;
        if (unchanged && result.Failure is null)
        {
            // The occurrence stayed closed throughout the run, so success does not start a successor.
            var launched = current with { Status = ReminderStatus.Scheduled, Repeating = null };
            var done = result.Status is { } exit
                ? launched.RanCommand(exit, result.Start, result.End.WholeSecond(), beforeLaunch: notice)
                : launched.Launched(result.Session, result.End.WholeSecond(), beforeLaunch: notice);
            return RememberClosedRun(done);
        }

        var sameTime = current.DueAt == notice.DueAt;
        var counts = result.CountsForFire || RanBefore(result);
        if (counts)
        {
            current = current.RememberRun(notice, now: null, claimed: true);
            if (sameTime)
                current = current with { LastRunFor = notice.DueAt };
            else if (current.Repeating is { Left: { } left } repeat &&
                     !(notice.DueAt > current.FireAt && repeat.Latest(current.DueAt, notice.DueAt, Calendar) == notice.DueAt))
            {
                // The edited schedule will never pass this slot. Use up its run now.
                current = left > 0 ? current with { Repeating = repeat with { Left = left - 1 } }
                    : current with { Repeating = null, HandledAt = current.FireAt };
            }
        }
        else current = ForgetProvisionalRun(current, notice);

        if (!sameTime)
        {
            // A moved series can roll straight back onto the failed slot on the next handling pass.
            if (!counts && current.NeedsRoll(result.End, Calendar) &&
                current.Repeating!.Latest(current.DueAt, result.End, Calendar) == notice.DueAt)
                return RollRestored(current, result.End);
            return current;
        }
        // Reopen can clear a snooze, and Undo can restore one that is now due. Both still stand for the same time.
        var handled = current.Status == ReminderStatus.Scheduled ? current.FireAt : current.DueAt;
        if (current.HandledAt is null || current.HandledAt < handled) current = current with { HandledAt = handled };
        // Only settle a roll that Reopen or Undo already reached while the run was in progress.
        return deferredAt is { } at && at > (notice.HandledAt ?? notice.FireAt) && current.NeedsRoll(at, Calendar)
            ? RollRestored(current, at) : current;
    }

    private bool RanBefore(RunResult result)
    {
        var r = result.Notice;
        return r.LastRunFor >= r.DueAt || r.LastRunAt >= r.DueAt || r.LaunchedAt >= r.DueAt ||
            r.RanTimes.Contains(r.DueAt) || result.RetryingClaim ||
            startedInterruptions.Contains((r.Id, r.DueAt));
    }

    // Moving a reminder can remember the claim before the launcher's result is known.
    private static Reminder ForgetProvisionalRun(Reminder current, Reminder notice) =>
        current.RanTimes.Contains(notice.DueAt) ? current with
        {
            RanTimes = current.RanTimes.RemoveAll(time => time == notice.DueAt),
            LastRunFor = current.DueAt == notice.DueAt && current.LastRunFor == notice.DueAt ? null : current.LastRunFor,
        } : current;

    private static Reminder RememberClosedRun(Reminder r) =>
        (r with
        {
            LastRunFor = r.DueAt,
            HandledAt = r.Status == ReminderStatus.Scheduled && !(r.HandledAt >= r.FireAt) ? r.FireAt : r.HandledAt,
        }).RememberRun(r, now: null, claimed: true);

    private Reminder DeferClosedRoll(Reminder r, DateTimeOffset at) =>
        r.NeedsRoll(at, Calendar) ? r with { HandledAt = at } : r;

    internal void SetFixtureFailure(string id, LaunchFailure? failure)
    {
        if (AppMode == Mode.App) return;
        if (failure is null) failures.Remove(id);
        else failures[id] = failure;
        Sync(handle: false);
    }
}
