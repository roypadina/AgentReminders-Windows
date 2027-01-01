namespace AgentReminders;

internal sealed partial class Store
{
    internal Task<string?>? Run(string id, bool startNew = false, Reminder? shown = null)
    {
        if (ChangesOff || launching.Contains(id) || RunningAutomatically(id)) return null;
        Now = clock.Now;
        if (!Load(observe: started)) { Sync(handle: false); return null; }
        var kind = startNew ? ActionKind.StartNewSession : ActionKind.Run;
        var current = Reminder(id);
        if (shown is not null && !NotificationContent.Matches(shown, current, kind)) { Sync(handle: false); return null; }
        if (current is not { Status: ReminderStatus.Scheduled } r || r.Effective.Action == ReminderAction.Remind) return null;
        if (AppMode == Mode.App)
        {
            if (!r.NeedsHandling(Now)) return RunCore(r, startNew, automatic: false);
            // A click can reach a due card before a refused handling pass has been retried.
            if (HandleManualFire(r, shown, kind) is { Status: ReminderStatus.Scheduled } ready &&
                (shown is null || NotificationContent.Matches(shown, ready, kind)))
                return RunCore(ready, startNew, automatic: false);
            Sync(handle: false);
            return null;
        }
        failures[id] = new("The demo never starts a session.");
        Sync(handle: false);
        return null;
    }

    private Reminder? HandleManualFire(Reminder shown, Reminder? pressed, ActionKind kind)
    {
        Reminder? handled = null;
        var saved = Commit(null, list =>
        {
            var i = list.FindIndex(r => r.Id == shown.Id && r.DueAt == shown.DueAt && r.FireAt == shown.FireAt);
            if (i < 0)
            {
                if (pressed is null) global::AgentReminders.Reminder.FollowSeries(list, Now, Calendar);
                return;
            }
            var current = list[i];
            if (pressed is not null && !NotificationContent.Matches(pressed, current, kind)) return;
            var at = File.Path is null ? Now : Now.WholeSecond();
            if (current.NeedsHandling(at))
            {
                var one = new List<Reminder> { current };
                global::AgentReminders.Reminder.HandleDue(one, at, allowed: false, calendar: Calendar);
                if (pressed is not null && !NotificationContent.Matches(pressed, one[0], kind)) return;
                list[i] = one[0];
            }
            handled = list[i];
            global::AgentReminders.Reminder.FollowSeries(list, Now, Calendar);
        }, resync: false);
        if (saved && handled?.Status == ReminderStatus.Expired)
        {
            Panels.EndReminder(shown, EndedBy.Rule, Why.Resolved);
            Push(handled, PhoneKind.Expired);
        }
        return saved && handled?.DueAt == shown.DueAt && handled.FireAt == shown.FireAt && handled.Effective.Action != ReminderAction.Remind
            ? handled : null;
    }

    private async Task<string?> RunCore(Reminder notice, bool startNew, bool automatic)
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
        var request = new LaunchRequest(settings, automatic, unavailable, newSession);
        string? failure = null, log = null;
        LaunchError? planError = null;
        int? status = null;
        failures.Remove(id);
        launching.Add(id);
        if (command) commandRuns.Add(id);
        Sync(handle: false);
        try
        {
            if (command)
            {
                if (global::AgentReminders.Reminder.CommandProblem(r.Command) is { } problem) throw LaunchError.BadCommand(problem);
                var cwd = LaunchPlanner.Directory(r.Cwd ?? "", Home);
                var name = global::AgentReminders.Reminder.LogName(id, start)
                    ?? throw LaunchError.BadCommand("The reminder's id is not valid");
                var folder = File.RunsDirectory ?? Path.Combine(Home, "runs");
                log = Path.Combine(folder, name);
                var ran = await commands.Run(r.Command, cwd, log);
                status = ran.Status;
                failure = ran.TimedOut ? "The command did not finish within 10 minutes and was stopped" :
                    ran.Status == 0 ? null : FormattableString.Invariant($"The command exited with status {ran.Status}");
            }
            else
            {
                (failure, _) = await launcher.Launch(r, request);
            }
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
        finally
        {
            launching.Remove(id);
            commandRuns.Remove(id);
        }

        Now = clock.Now;
        var sameFire = false;
        var saved = true;
        if (status is not null || failure is null)
        {
            saved = Change(null, list =>
            {
                var i = list.FindIndex(x => x.Id == id && x.DueAt == notice.DueAt && x.FireAt == notice.FireAt);
                if (i < 0) return;
                var current = list[i];
                sameFire = current.Status == ReminderStatus.Scheduled;
                // A command's output still belongs to this fire if the user dismissed it in flight.
                if (status is { } exit) list[i] = current.RanCommand(exit, start, Now.WholeSecond());
                else if (sameFire) list[i] = current.Launched(session, Now.WholeSecond(), automatic);
            }, resync: false);
        }
        if (failure is not null)
        {
            if (Reminder(id) is { Status: ReminderStatus.Scheduled } current && current.FireAt == notice.FireAt && current.DueAt == notice.DueAt)
                failures[id] = new(failure, planError, automatic, log is not null && System.IO.File.Exists(log) ? log : null);
            LaunchFailed?.Invoke();
        }
        else
        {
            Count(automatic ? "autoRuns" : "launched");
            CountActed(automatic);
            if (sameFire && saved) Panels.EndReminder(notice, automatic ? EndedBy.Rule : EndedBy.You, Why.Acted);
        }
        if (automatic)
        {
            var outcome = Reminder(id) is { } current && current.DueAt == notice.DueAt ? current : notice;
            if (failure is null && sameFire && saved && !IsPaused && PopupPrefs.Shows(PopupPrefs.Kind.Ran, outcome))
                Panels.ShowRan(outcome, notice);
            Push(outcome, failure is null ? PhoneKind.Ran : PhoneKind.Failed, notice);
        }
        Sync(handle: saved);
        return failure ?? (saved ? null : ChangeRefusal);
    }

    internal void SetFixtureFailure(string id, LaunchFailure? failure)
    {
        if (AppMode == Mode.App) return;
        if (failure is null) failures.Remove(id);
        else failures[id] = failure;
        Sync(handle: false);
    }
}
