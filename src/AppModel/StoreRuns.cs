using PadinaKit;

namespace AgentReminders;

internal sealed partial class Store
{
    internal Task<string?>? Run(string id, bool startNew = false, Reminder? shown = null, bool fromHistory = false)
    {
        if (disposed || ChangesOff || launching.Contains(id)) return null;
        var shownNotes = shown is null ? Reminder(id)?.Notes : null;
        var kind = startNew ? ActionKind.StartNewSession : ActionKind.Run;
        if (AppMode != Mode.App)
        {
            Now = clock.Now;
            if (Load(observe: started) && Reminder(id) is { Status: ReminderStatus.Scheduled, Effective.Action: not ReminderAction.Remind } demo &&
                (shown is null || NotificationContent.Matches(shown, demo, kind)) && (shownNotes is null || demo.Notes == shownNotes))
                failures[id] = new("The demo never starts a session.");
            Sync(handle: false);
            return null;
        }
        var alreadyQueued = false;
        Reminder? launch = null, expired = null;
        Guid entry = default;
        var saved = Commit(null, (list, file) =>
        {
            var i = list.FindIndex(r => r.Id == id);
            var r = i < 0 ? null : list[i];
            var at = File.Path is null ? Now : Now.WholeSecond();
            foreach (var turn in automaticQueue.Where(turn => turn.Notice.Id == id))
            {
                if (r is not null && file.Runs.IsWaiting(turn.Entry, r) && r.FireAt <= at &&
                    r.HandlingAt(at.Since(r.FireAt), AllowsAutomaticRuns) == global::AgentReminders.Reminder.Handling.Run &&
                    !WaitsForClick(r.Applying(r.LateRule(at.Since(r.FireAt)))))
                    alreadyQueued = true;
                else file.Runs = file.Runs.EndWaiting(turn.Entry);
            }
            if (r is null || (shown is not null && !NotificationContent.Matches(shown, r, kind)) ||
                (shownNotes is not null && r.Notes != shownNotes) ||
                (r.Status != ReminderStatus.Scheduled && !(fromHistory && r.CanRunFromHistory))) return;
            if (fromHistory && startNew &&
                (failures.GetValueOrDefault(id) is not { Error.OffersNewSession: true } fallback || !fallback.Matches(r))) return;
            if (alreadyQueued) return;

            // A click can reach a due card before a refused handling pass has been retried.
            if (r.NeedsHandling(at))
            {
                var how = r.HandlingAt(at.Since(r.FireAt), allowed: false);
                r = r with { HandledAt = at };
                if (how == global::AgentReminders.Reminder.Handling.Expire)
                    expired = r = r.Closed(ReminderStatus.Expired, "rule", at);
                list[i] = r;
                FollowSeries(file, list, at, other => launching.Contains(other.Id));
            }
            if (expired is not null || r.Effective.Action == ReminderAction.Remind ||
                (shown is not null && !NotificationContent.Matches(shown, r, kind))) return;
            // Marked on disk before it starts: if the app ends meanwhile, its planned time must not run again by itself.
            // Also without automatic runs: they can be turned on while it runs.
            file.Runs = file.Runs.Begin(r, RunRecord.Actor.User, RunRecord.Result.Started, at, out entry);
            launch = r;
        }, resync: false, origin: ReminderNotices.Origin.Clock);
        if (saved && launch is not null) return RunCore(launch, startNew, automatic: false, entry, preservePopup: fromHistory);
        if (!saved && File.Denied is { } denied)
            Panels.ShowNote("Nothing Changed", denied + ".", "reminders.json");
        else if (!saved) ShowBusyAction();
        else if (expired is not null)
        {
            Panels.EndReminder(expired, EndedBy.Rule, Why.Resolved);
            Push(expired, PhoneKind.Expired);
        }
        else if (alreadyQueued && !fromHistory)
            Panels.ShowNote("It Runs by Itself", "This reminder will run after the one before it.", "");
        Sync(handle: false);
        return null;
    }

    private sealed record RunResult(Reminder Notice, string? Session, DateTimeOffset Start, DateTimeOffset End,
        bool Automatic, int? Status, string? Failure, LaunchError? Error, string? Output, string? Warning,
        bool PreservePopup, Guid Entry, RunRecord.Result? RecordOutcome);

    private readonly Dictionary<string, RunResult> pendingResults = [];
    private readonly Dictionary<string, Guid> pendingNotes = [];
    private string? heldNews;
    private readonly Dictionary<string, Reminder> running = [];
    private readonly Dictionary<string, Guid> activeRunRecords = [];

    internal bool ResultPending(string id) => pendingResults.ContainsKey(id);
    internal string? PendingResultMessage(string id) => pendingResults.GetValueOrDefault(id) is not { } result ? null :
        result.Status is not null || result.Failure is null
            ? "This reminder ran, but its result could not be saved. Agent Reminders will try saving it again."
            : "The result could not be saved. Agent Reminders will try saving it again.";

    private async Task<string?> RunCore(Reminder notice, bool startNew, bool automatic, Guid entry,
        bool preservePopup = false, Action? confirm = null, Action? handoff = null)
    {
        var id = notice.Id;
        var r = notice.Effective;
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
        var request = new LaunchRequest(settings, automatic, unavailable, newSession, entry.Lower(), confirm, handoff);
        string? failure = null, log = null, warning = null;
        LaunchError? planError = null;
        int? status = null;
        var doubt = false;
        DateTimeOffset? commandBegan = null;
        var oldFailure = failures.GetValueOrDefault(id);
        failures.Remove(id);
        launching.Add(id);
        running[id] = notice;
        if (!automatic) activeRunRecords[id] = entry;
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
                    RecordRunNotice(notice, ReminderNotices.RunStarted(notice, r.Action, automatic, start), automatic);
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
            var actor = !automatic ? NoticeWho.You : NoticeWho.Rule;
            if (failure is not null)
                RecordRunNotice(notice, new(clock.Now, NoticeWhat.RunFailed, actor,
                    status is not null ? "exit" : ReminderNotices.FailureCode(planError)), automatic && status is null);
            else if (!command)
                RecordRunNotice(notice, ReminderNotices.RunStarted(notice, r.Action, automatic, clock.Now), automatic);
        }

        var end = clock.Now;
        // The start callback is evidence even if reading the command's result threw, or the clock went back.
        var spent = commandBegan is { } began && (automatic || began >= notice.FireAt || end >= notice.FireAt);
        RunRecord.Result? outcome = failure is null ? RunRecord.Result.Ran : doubt ? RunRecord.Result.Doubt :
            spent ? RunRecord.Result.Failed : null;
        var result = new RunResult(notice, session, start, end, automatic, status, failure, planError,
            log is not null && System.IO.File.Exists(log) ? log : null, warning, preservePopup, entry, outcome);
        pendingResults[id] = result;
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

    private Reminder RollRestored(Reminder r, DateTimeOffset at, RunRecord runs)
    {
        var rolled = r.Roll(at, Calendar, runs);
        return rolled.NeedsHandling(at) &&
            rolled.HandlingAt(at.Since(rolled.FireAt), allowed: true) != global::AgentReminders.Reminder.Handling.Expire
            ? rolled with { HandledAt = at } : rolled;
    }

    private bool SaveRunResult(RunResult result)
    {
        var (notice, session, start, end, automatic, status, failure, error, log, warning, preservePopup, entry, _) = result;
        var id = notice.Id;
        var fromClosed = notice.CanRunFromHistory;
        Reminder? outcome = null;
        var stillScheduled = false;
        var changedAction = false;
        var push = false;
        ValueList<(string Id, Reminder.AgentMark Mark)> marks = [];
        if (!Commit(null, (list, file) =>
        {
            file.Runs = file.Runs.End(entry, result.RecordOutcome);
            var i = list.FindIndex(r => r.Id == id);
            if (i < 0) return;
            var current = list[i];
            push = current.Push == true;
            var sameFire = SameFire(current, notice);
            changedAction = !sameFire || !SameAction(current, notice) || fromClosed && current.Status != notice.Status;
            if (fromClosed && !changedAction && failure is null)
            {
                // The occurrence stayed closed throughout the run, so success does not start a successor.
                var reopened = current with { Status = ReminderStatus.Scheduled, Repeating = null };
                list[i] = outcome = status is { } closedExit
                    ? reopened.RanCommand(closedExit, start, end.WholeSecond(), beforeLaunch: notice)
                    : reopened.Launched(session, end.WholeSecond(), beforeLaunch: notice);
                return;
            }
            if (changedAction || fromClosed)
            {
                // A restoration deferred its roll while this fire ran. Count it only after its result is known.
                if (current.Status == ReminderStatus.Scheduled && current.DueAt == notice.DueAt &&
                    current.HandledAt is { } at && at > (notice.HandledAt ?? notice.FireAt) && current.NeedsRoll(at, Calendar))
                    list[i] = RollRestored(current, at, file.Runs);
                else if (fromClosed && changedAction && result.RecordOutcome is null && current.NeedsRoll(end, Calendar) &&
                    current.Repeating!.Latest(current.DueAt, end, Calendar) == notice.DueAt)
                    list[i] = RollRestored(current, end, file.Runs);
                if (!changedAction) outcome = current;
                return;
            }
            stillScheduled = current.Status == ReminderStatus.Scheduled;
            var after = current;
            if (status is { } exit)
                after = current.RanCommand(exit, start, end.WholeSecond(), beforeLaunch: notice);
            else if (failure is null && stillScheduled)
                after = current.Launched(session, end.WholeSecond(), automatic, beforeLaunch: notice);
            // Started early and still running when it came due: that was its run, also when it failed.
            if (after.NeedsHandling(end)) after = after with { HandledAt = after.FireAt };
            list[i] = outcome = after;
            marks = global::AgentReminders.Reminder.AgentMarks(Reminders, [after], clock.Now);
            if (status is not null || failure is null)
                FollowSeries(file, list, end, r => r.Id != id);
        }, resync: false, origin: fromClosed ? ReminderNotices.Origin.Clock : ReminderNotices.Origin.App)) return false;

        pendingResults.Remove(id);
        EndRun(id);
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

    internal void SetFixtureFailure(string id, LaunchFailure? failure)
    {
        if (AppMode == Mode.App) return;
        if (failure is null) failures.Remove(id);
        else failures[id] = failure;
        Sync(handle: false);
    }
}
