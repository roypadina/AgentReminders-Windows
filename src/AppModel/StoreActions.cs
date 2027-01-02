using PadinaKit;

namespace AgentReminders;

internal sealed partial class Store
{
    internal string? ChangeRefusal => File.Failure ?? File.Denied ?? (File.Busy is null ? null : BusyMessage);

    private void ShowBusyAction()
    {
        if (File.Busy is null) return;
        Panels.ShowNote("Nothing Changed", File.Denied ?? BusyMessage);
        NotifyChanged();
    }

    private bool Apply(IEnumerable<string> ids, string undo, Func<Reminder, Reminder> operation, Why? why = null,
        EndedBy who = EndedBy.You, IReadOnlyList<Reminder>? shown = null, ActionKind kind = ActionKind.None, Action<Reminder>? done = null)
    {
        var stale = false;
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        var changed = new List<Reminder>();
        var successors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Commit(undo, list =>
        {
            // The file may have changed again after the UI checked the click.
            if (shown is not null && shown.Any(r => !NotificationContent.Matches(r, list.Find(next => next.Id == r.Id), kind)))
            {
                stale = true;
                return;
            }
            for (var i = 0; i < list.Count; i++)
            {
                var r = list[i];
                if (!wanted.Contains(r.Id)) continue;
                try
                {
                    list[i] = operation(r);
                    if (list[i] != r) changed.Add(r);
                }
                catch (global::AgentReminders.Reminder.Refusal) { }
            }
            global::AgentReminders.Reminder.FollowSeries(list, Now, Calendar, r => launching.Contains(r.Id), successors);
        }, resync: false, successors))
        {
            ShowBusyAction();
            Sync(handle: false);
            return false;
        }
        if (stale) { Sync(handle: false); return false; }
        if (why is { } reason)
            foreach (var r in changed) Panels.EndReminder(r, who, reason);
        if (done is not null) changed.ForEach(done);
        Sync();
        return changed.Count > 0;
    }

    internal bool Snooze(IEnumerable<string> ids, Remind.Option option, EndedBy who = EndedBy.You, Reminder? shown = null) =>
        Snooze(ids, option.Date(clock.Now, Calendar), who, shown);

    internal bool Snooze(IEnumerable<string> ids, DateTimeOffset until, EndedBy who = EndedBy.You, Reminder? shown = null)
    {
        if (!Apply(ids, "Snooze", r => r.Snoozed(until, Now), Why.Snoozed, who, shown is null ? null : [shown], ActionKind.Snooze)) return false;
        Count("snoozed");
        return true;
    }

    internal bool Close(IEnumerable<string> ids, ReminderStatus status, EndedBy who = EndedBy.You, bool offerUndo = false,
        IReadOnlyList<Reminder>? shown = null)
    {
        if (status is not (ReminderStatus.Done or ReminderStatus.Dismissed)) return false;
        var wanted = ids.ToArray();
        var title = wanted.Length == 1 ? Reminder(wanted[0])?.Title : null;
        var failed = wanted.Any(failures.ContainsKey);
        var done = status == ReminderStatus.Done;
        if (!Apply(wanted, done ? "Mark as Done" : "Dismiss", r => r.Closed(status, "user", Now),
                done ? Why.Acted : Why.Dismissed, who, shown, done ? ActionKind.Done : ActionKind.Dismiss)) return false;
        Count(done ? "done" : "dismissed");
        if (done) CountActed(failed);
        if (offerUndo && title is not null)
        {
            UndoRefusal = null;
            UndoLine = (done ? "Done: " : "Dismissed: ") + title;
            undoRevision = revision;
            undoUntil = Now.Plus(10);
            Sync(handle: false);
        }
        return true;
    }

    internal bool Reopen(IEnumerable<string> ids) => Apply(ids, "Reopen", r => r.Reopened());

    internal bool Delete(IEnumerable<string> ids)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        var deleted = new List<Reminder>();
        var saved = Change("Delete", list =>
        {
            deleted.AddRange(list.Where(r => wanted.Contains(r.Id)));
            list.RemoveAll(r => wanted.Contains(r.Id));
        }, resync: false);
        if (saved)
            foreach (var r in deleted) Panels.EndReminder(r, EndedBy.You, Why.Resolved);
        Sync(handle: saved);
        return saved && deleted.Count > 0;
    }

    internal bool Pause(DateTimeOffset? until)
    {
        PausedUntil = until;
        var saved = AppMode != Mode.App || TrySetPreference("pausedUntil", until?.Since2001());
        Sync();
        return saved;
    }

    // Read without a handling pass before checking actions from a drawn notice or tray row.
    internal bool RefreshForNoticeAction()
    {
        if (File.Path is null) return true;
        Now = clock.Now;
        var loaded = Load(observe: started);
        if (!loaded) ShowBusyAction();
        Sync(handle: false);
        return loaded;
    }

    internal void Reveal(string id)
    {
        if (Reminder(id) is not { } r) return;
        Main.Reveal(this, r);
        Revealed = id;
        Reveals++;
        windows.OpenMain();
        Changed?.Invoke();
    }

    internal void Edit(string? id = null, Reminder? template = null)
    {
        Editing = new(id, template);
        windows.OpenMain();
        Changed?.Invoke();
    }

    internal void EndEdit()
    {
        Editing = null;
        Changed?.Invoke();
    }

    internal void OpenMain() => windows.OpenMain();
    internal const string ClipboardBusy = "Couldn’t copy. Another program is holding the clipboard.";
    internal string? ClipboardProblem { get; private set; }

    internal async Task CopyIDs(IEnumerable<string> ids)
    {
        ClipboardProblem = await windows.Copy(string.Join('\n', ids)) ? null : ClipboardBusy;
        NotifyChanged();
    }

    internal string? Add(Reminder draft)
    {
        string? id = null;
        var saved = Change("New Reminder", list =>
        {
            if (list.Count(r => r.Status == ReminderStatus.Scheduled) >= global::AgentReminders.Reminder.MaxScheduled) return;
            id = global::AgentReminders.Reminder.NewID(list.Select(r => r.Id).ToHashSet(StringComparer.Ordinal));
            list.Add(draft.ClearAgentMarks() with
            {
                Id = id, CreatedAt = Now.WholeSecond(), CreatedBy = "user", Status = ReminderStatus.Scheduled,
                SnoozedUntil = null, ClosedAt = null, ClosedBy = "", LaunchedAt = null, LaunchedSessionID = null,
                HandledAt = null, LastRunAt = null, LastRunFor = null, RanTimes = [], ExitStatus = null,
            });
        });
        if (!saved || id is null) return null;
        Count("remindersCreated");
        return id;
    }

    internal string? Save(Reminder draft) => Save(draft.Id,
        current => EditorModel.Merge(Reminder(draft.Id) ?? current, draft, current));

    internal string? Save(string id, Func<Reminder, Reminder> edit, Func<string, bool>? folderExists = null)
    {
        string? problem = null;
        Reminder? moved = null;
        var saved = Change("Edit Reminder", list =>
        {
            var i = list.FindIndex(r => r.Id == id);
            if (i < 0) { problem = "The reminder is gone."; return; }
            try
            {
                var old = list[i];
                list[i] = old.Edited(edit, Now, Home, checkUnusedFolder: false, folderExists, HasRunAtPlannedTime);
                if (old.DueAt != list[i].DueAt) moved = old;
            }
            catch (global::AgentReminders.Reminder.Refusal refusal) { problem = refusal.Message; }
        }, resync: false);
        if (saved && moved is not null) Panels.EndReminder(moved, EndedBy.You, Why.Resolved);
        Sync(handle: saved && problem is null);
        return saved ? problem : ChangeRefusal;
    }

    internal bool CanCopyForAgent(string id) => Reminder(id) is not null && global::AgentReminders.CopyForAgent.Accepts(id);

    internal bool SnoozeShown(IReadOnlyList<Reminder> shown, Remind.Option option)
    {
        var until = option.Date(clock.Now, Calendar);
        if (!Apply(shown.Select(r => r.Id), "Snooze", r => r.Snoozed(until, Now),
                Why.Snoozed, shown: shown, kind: ActionKind.Snooze)) return false;
        Count("snoozed");
        return true;
    }

    internal bool ReopenShown(IReadOnlyList<Reminder> shown) => Apply(shown.Select(r => r.Id), "Reopen", r =>
    {
        var reopened = r.Reopened();
        if (!reopened.Auto || reopened.State(Now) != ReminderState.Due) return reopened;
        if (running.GetValueOrDefault(r.Id)?.CanRunFromHistory == true)
            return DeferClosedRoll(reopened, File.Path is null ? Now : Now.WholeSecond());
        if (reopened.NeedsRoll(Now, Calendar) && r.CanRunFromHistory && File.HasRunClaim(r)) return reopened;
        // Bring it back for a click, even if the repeat has a newer due time.
        var pending = new List<Reminder> { reopened };
        global::AgentReminders.Reminder.HandleDue(pending, Now, allowed: false, calendar: Calendar);
        return pending[0];
    }, shown: shown, done: r => DropTurns(r.Id));

    internal async Task<bool> CopyForAgent(string id, CopyFeedback feedback = CopyFeedback.Menu)
    {
        if (Reminder(id) is not { } r || global::AgentReminders.CopyForAgent.Prompt(r, Now, Binary, Calendar) is not { } prompt)
            return false;
        if (!await windows.Copy(prompt))
        {
            (CopiedForAgent, Feedback, copyUntil) = (null, null, null);
            if (feedback == CopyFeedback.Menu) ClipboardProblem = ClipboardBusy;
            if (feedback == CopyFeedback.Popup) Panels.ShowNote("Couldn’t Copy", ClipboardBusy);
            NotifyChanged();
            return false;
        }
        ClipboardProblem = null;
        (CopiedForAgent, Feedback, copyUntil) = (id, feedback, clock.Now.Plus(2));
        Notice(r, NoticeWhat.Acted, NoticeWho.You, "copied");
        Panels.Announce("Copied");
        Sync(handle: false);
        return true;
    }

    internal string? OutputLog(Reminder r) => r.LastLogName is { } name && File.RunsDirectory is { } dir
        && (AppMode == Mode.Fixture || System.IO.File.Exists(Path.Combine(dir, name))) ? Path.Combine(dir, name) : null;

    internal void ShowOutput(string id)
    {
        var path = failures.GetValueOrDefault(id)?.Output ?? (Reminder(id) is { } r ? OutputLog(r) : null);
        if (path is not null) windows.ShowOutput(path);
    }

    private string? ReadSecret(string key)
    {
        try { return secrets.Get(key); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException) { return null; }
    }

    private void Push(Reminder r, PhoneKind kind, Reminder? notice = null)
    {
        var settings = Settings;
        if (AppMode != Mode.App || IsPaused || !settings.Pushes(r)) return;
        Count("pushes");
        _ = PushAndRecord(new(kind, ReminderNotices.Id(notice ?? r), r, settings, NtfyToken, NtfyFallbackURL));
    }

    private async Task PushAndRecord(PhoneEvent message)
    {
        var sent = await SendPhone(message);
        if (!disposed) Notice(message.ID, new(CurrentTime, sent ? NoticeWhat.PhoneSent : NoticeWhat.PhoneFailed, NoticeWho.App));
    }

    private async Task<bool> SendPhone(PhoneEvent message)
    {
        try { return await phone.Send(message); }
        catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException) { return false; }
    }

    internal Task<bool> SendTestPush() => AppMode == Mode.App
        ? SendPhone(new(PhoneKind.Test, Guid.NewGuid(), null, Settings, NtfyToken, NtfyFallbackURL))
        : Task.FromResult(false);
}
