using PadinaKit;

namespace AgentReminders;

internal sealed partial class Store
{
    private readonly string? historyPath;
    internal NoticeHistory History { get; }
    internal int HistoryDays => Json.AsDouble(Preference("historyDays")) is { } days &&
        double.IsFinite(days) && days == Math.Truncate(days) ? (int)Math.Clamp(days, 1, 365) : 7;
    internal HashSet<string> DeletedHistoryReminders { get; } = new(StringComparer.Ordinal);
    private readonly Lock historyGate = new();
    private Task historyEdit = Task.CompletedTask;
    private readonly Dictionary<Guid, NoticeStep> heldAtStartup = [];
    private DateTimeOffset lastHistoryTrim = Dates.DistantPast;

    // File replacements must finish in order, including an Undo immediately followed by Redo.
    // Ordinary events go straight to the kit queue unless one of those edits is still pending.
    private void RecordHistory(Action<NoticeHistory> record)
    {
        lock (historyGate)
        {
            if (historyEdit.IsCompleted) record(History);
            else QueueHistoryEdit(() => { record(History); return true; });
        }
    }

    private Task<T> QueueHistoryEdit<T>(Func<T> edit)
    {
        lock (historyGate)
        {
            var previous = historyEdit;
            var pending = Task.Run(async () =>
            {
                try { await previous; }
                catch (Exception) { } // A failed edit cannot stop later history operations.
                return edit();
            });
            historyEdit = pending;
            return pending;
        }
    }

    internal void Notice(Reminder r, string what, string who, string? code = null, bool begin = false) =>
        Notice(ReminderNotices.Id(r), new(CurrentTime, what, who, code), begin ? ReminderNotices.Entry(r) : null);

    internal void Notice(Guid id, NoticeStep step, NoticeEntry? entry = null)
    {
        lock (historyGate)
        {
            if (entry?.Refs.GetValueOrDefault("reminder") is { } r && DeletedHistoryReminders.Contains(r)) return;
            RecordHistory(history =>
            {
                if (entry is null) history.Step(id, step);
                else history.Begin(entry with { Steps = [step] });
            });
        }
    }

    private void RecordRunNotice(Reminder r, NoticeStep step, bool begin)
    {
        if (!begin || File.Path is not { } path)
        {
            Notice(ReminderNotices.Id(r), step, begin ? ReminderNotices.Entry(r) : null);
            return;
        }

        var entry = ReminderNotices.Entry(r) with { Steps = [step] };
        _ = QueueHistoryEdit(() =>
        {
            // The CLI can remove the reminder before its file change reaches the app.
            if (StillSaved() != true) return false;
            History.BeginNow(entry);
            // If removal crossed the write, its history deletion may have run before Begin.
            if (StillSaved() == false)
                try { History.Remove(old => old.Id == entry.Id); }
                catch (NoticeHistoryException) { }
            return true;
        });

        bool? StillSaved()
        {
            try
            {
                return Files.Read(path, TimeSpan.Zero) is { } bytes &&
                    ReminderStore.Decode(bytes).Reminders.Any(current => current.Id == r.Id);
            }
            catch (Exception error) when (PreferenceProblem(error) || error is DecodeException) { return null; }
        }
    }

    internal void HoldNotice(Reminder r, string code)
    {
        var entry = ReminderNotices.Entry(r);
        var at = CurrentTime;
        RecordHistory(history =>
        {
            if (heldAtStartup.Remove(entry.Id, out var old) && old.Code == code && old.At >= r.FireAt) return;
            history.Begin(entry with { Steps = [new(at, NoticeWhat.NotShown, NoticeWho.App, code)] });
        });
    }

    internal void PresentNotice(Reminder r, string code)
    {
        var entry = ReminderNotices.Entry(r);
        var at = CurrentTime;
        RecordHistory(history =>
        {
            heldAtStartup.Remove(entry.Id);
            history.Present(entry, code, at: at);
        });
    }

    private Task<IReadOnlyList<NoticeEntry>> RemoveHistory(IEnumerable<string> removed)
    {
        var ids = removed.ToHashSet(StringComparer.Ordinal);
        lock (historyGate) DeletedHistoryReminders.UnionWith(ids);
        return QueueHistoryEdit<IReadOnlyList<NoticeEntry>>(() =>
        {
            try { return ReminderNotices.Remove(History, ids); }
            catch (NoticeHistoryException) { return []; }
        });
    }

    private void RestoreHistory(Task<IReadOnlyList<NoticeEntry>> deleted, DateTimeOffset at)
    {
        lock (historyGate) DeletedHistoryReminders.ExceptWith(Reminders.Select(r => r.Id));
        _ = QueueHistoryEdit(() =>
        {
            var restored = deleted.GetAwaiter().GetResult();
            try { History.Restore(restored); }
            catch (NoticeHistoryException) { return false; }
            foreach (var entry in restored) History.Step(entry.Id, new(at, NoticeWhat.Acted, NoticeWho.You, "undone"));
            return true;
        });
    }

    private void StartHistory()
    {
        var at = Now;
        var ids = Due.Select(ReminderNotices.Id).ToHashSet();
        TrimHistory(); // Interrupting first would give old entries a new last step and keep them.
        _ = QueueHistoryEdit(() =>
        {
            History.InterruptOpen(WasShowing, now: at);
            if (ids.Count == 0) return true;
            foreach (var entry in History.LoadNow().Entries)
                if (ids.Contains(entry.Id) && entry.OutcomeStep is { What: NoticeWhat.NotShown } held)
                    heldAtStartup[entry.Id] = held;
            return true;
        });
    }

    private static bool WasShowing(NoticeEntry entry) => entry.Steps.LastOrDefault(step =>
        step.What is not (NoticeWhat.PhoneSent or NoticeWhat.PhoneFailed or NoticeWhat.Joined))?.What
        is NoticeWhat.Shown or NoticeWhat.ShownAgain;

    private void TrimHistory()
    {
        if (Now.Since(lastHistoryTrim) < 86_400) return;
        var at = lastHistoryTrim = Now;
        var days = HistoryDays;
        _ = QueueHistoryEdit(() => Trim(days, at));
    }

    private string? Trim(int days, DateTimeOffset at)
    {
        try { History.Trim(days, at); return null; }
        catch (NoticeHistoryException problem) { return problem.Message; }
    }

    internal Task<int?> CountHistory(int days, DateTimeOffset at) => QueueHistoryEdit(() => History.Count(days, at));

    internal async Task<string?> SetHistoryDays(int days, DateTimeOffset at)
    {
        if (days == HistoryDays) return null;
        if (days < HistoryDays && await QueueHistoryEdit(() => Trim(days, at)) is { } problem) return problem;
        return SetPreference("historyDays", days) ? null : "The notification history setting could not be saved.";
    }

    private void StopHistory()
    {
        if (!started) return;
        var at = CurrentTime;
        RecordHistory(history => history.InterruptOpen(WasShowing, now: at));
        var wait = TimeSpan.FromMilliseconds(500);
        var stop = System.Diagnostics.Stopwatch.StartNew();
        Task pending;
        lock (historyGate) pending = historyEdit;
        if (((IAsyncResult)pending).AsyncWaitHandle.WaitOne(wait))
            History.Flush(wait > stop.Elapsed ? wait - stop.Elapsed : TimeSpan.Zero);
    }
}
