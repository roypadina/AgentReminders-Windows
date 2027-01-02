using ReminderKind = AgentReminders.Reminder;

namespace AgentReminders;

internal sealed partial class Store
{
    private sealed class AutomaticTurn(Reminder notice, Guid entry)
    {
        internal Reminder Notice { get; set; } = notice;
        internal Guid Entry { get; set; } = entry;
    }
    private readonly Queue<AutomaticTurn> automaticQueue = new();

    internal IEnumerable<(Reminder Notice, Guid Entry)> QueuedTurns(string id) =>
        automaticQueue.Where(turn => turn.Notice.Id == id).Select(turn => (turn.Notice, turn.Entry));

    internal bool RunningAutomatically(string id) => Reminder(id) is { } r && WaitingForTurn(r);
    // A running automatic action still occupies its queue entry until its result.
    internal bool WaitingForTurn(Reminder r) => r.Status == ReminderStatus.Scheduled &&
        automaticQueue.Any(turn => SameFire(turn.Notice, r) &&
            (runRecord.IsWaiting(turn.Entry, r) || activeRunRecords.GetValueOrDefault(r.Id) == turn.Entry));

    private static bool SameFire(Reminder a, Reminder b) => a.Id == b.Id &&
        RunRecord.Second(a.DueAt) == RunRecord.Second(b.DueAt) && RunRecord.Second(a.FireAt) == RunRecord.Second(b.FireAt);

    private void ShowInterrupted()
    {
        foreach (var r in Due)
        {
            if (launching.Contains(r.Id) || failures.ContainsKey(r.Id) || runRecord.Interruption(r) is not { } result) continue;
            failures[r.Id] = new(result == RunRecord.Result.Missed ? "Agent Reminders closed before this could run" :
                "Agent Reminders closed before the result was known", Automatic: r.Auto);
        }
    }

    /// <summary>Without readable settings only what needs no permission happens: a rule can still expire a reminder.</summary>
    private void HandleDue(bool readable, bool retireTurns)
    {
        bool Excluded(Reminder r) => launching.Contains(r.Id) || WaitingForTurn(r) ||
            (!readable && r.HandlingAt(Now.Since(r.FireAt), allowed: false) != ReminderKind.Handling.Expire);
        // Closed while it was launching, so the change that closed it could not add the next one.
        bool Stranded(Reminder r) => r.Repeating is not null && r.Status is ReminderStatus.Done or ReminderStatus.Expired &&
            !launching.Contains(r.Id);
        bool Pending(Reminder r) => !Excluded(r) && (r.NeedsHandling(Now) || r.NeedsRoll(Now, Calendar));
        var giveUp = retireTurns && !readable && unreadableSettingsTicks == 3;
        var off = retireTurns ? automaticQueue.Where(turn =>
            runRecord.Runs.Any(run => run.Id == turn.Entry && run.Result == RunRecord.Result.Waiting) &&
            (giveUp || !launching.Contains(turn.Notice.Id) &&
                (Reminder(turn.Notice.Id) is not { } r || !runRecord.IsWaiting(turn.Entry, r)))).ToArray() : [];
        var retired = new HashSet<Guid>();
        if (ChangesOff || (off.Length == 0 && !Reminders.Any(r => Stranded(r) || Pending(r)))) return;

        var at = Now;
        Reminder[] pending = [];
        HashSet<string> interrupted = [];
        ValueList<string> skipped = [];
        AutomaticTurn[] queued = [];
        if (!Commit(null, (list, file) =>
        {
            if (readable && !ReadPreferences(TimeSpan.Zero)) return;
            // Settings can change while waiting for the reminders lock.
            Now = clock.Now;
            at = File.Path is null ? Now : Now.WholeSecond();
            pending = list.Where(Pending).ToArray();
            foreach (var turn in off)
                if (giveUp || list.Find(r => r.Id == turn.Notice.Id) is not { } r || !file.Runs.IsWaiting(turn.Entry, r))
                {
                    file.Runs = file.Runs.EndWaiting(turn.Entry);
                    if (giveUp) retired.Add(turn.Entry);
                }
            var before = file.Runs;
            interrupted = pending.Where(r => before.Interruption(r) is not null).Select(r => r.Id).ToHashSet();
            for (var i = 0; i < list.Count; i++)
            {
                var r = list[i];
                // Undo may have reached a later slot while its launcher still occupied the old one.
                if (interrupted.Contains(r.Id) && r.HandledAt is { } restored && restored <= at && r.NeedsRoll(restored, Calendar))
                    list[i] = RollRestored(r, restored, before);
            }
            var plan = ReminderKind.HandleDue(list, at, AllowsAutomaticRuns, calendar: Calendar, exclude: Excluded,
                record: before, waitsForClick: WaitsForClick);
            file.Runs = plan.Record;
            skipped = plan.Skipped;
            var byID = list.ToLookup(r => r.Id, StringComparer.Ordinal);
            queued = file.Runs.Runs.Skip(before.Runs.Count)
                .Select(run => new AutomaticTurn(byID[run.Reminder].First(run.WaitsFor), run.Id)).ToArray();
            FollowSeries(file, list, at, r => launching.Contains(r.Id));
        }, resync: false, origin: ReminderNotices.Origin.Clock)) return;

        if (retired.Count != 0)
        {
            var remaining = automaticQueue.Where(turn => !retired.Contains(turn.Entry)).ToArray();
            automaticQueue.Clear();
            foreach (var turn in remaining) automaticQueue.Enqueue(turn);
        }
        foreach (var turn in queued) automaticQueue.Enqueue(turn);
        var cutOff = new List<string>();
        foreach (var old in pending)
        {
            if (Reminder(old.Id) is not { } r || SameFire(r, old) && r.HandledAt == old.HandledAt) continue;
            failures.Remove(old.Id);
            skippedAutomatic.Remove(old.Id);
            if (old.DueAt != r.DueAt)
            {
                Panels.EndReminder(old, EndedBy.Rule, Why.Replaced);
                if (interrupted.Contains(old.Id)) cutOff.Add(old.Title);
            }
            // The phone's topic is one of the settings: unreadable, it may be one the user has removed.
            if (readable && r.HandledAt == at && !WaitingForTurn(r)) Push(r, r.Status == ReminderStatus.Expired ? PhoneKind.Expired : PhoneKind.Due);
        }
        skippedAutomatic.UnionWith(skipped);
        if (cutOff.Count > 0)
            Panels.ShowNote(cutOff.Count == 1 ? "Earlier run was interrupted" : "Earlier runs were interrupted",
                "Agent Reminders closed before these ended. Their next time has come: " + string.Join(", ", cutOff));
    }

    private async Task DrainAutomatic()
    {
        draining = true;
        try
        {
            while (!disposed && pendingResults.Count == 0 && automaticQueue.TryPeek(out var queued))
            {
                if (!TryDecide(queued, out var ready, out var yielded)) break;
                if (ready is null)
                {
                    automaticQueue.Dequeue();
                    if (yielded is { } r) Push(r, r.Status == ReminderStatus.Expired ? PhoneKind.Expired : PhoneKind.Due);
                    Sync();
                    continue;
                }
                queued.Notice = ready.Notice;
                queued.Entry = ready.Entry;
                var deferred = false;
                try
                {
                    var settings = Settings;
                    await RunCore(ready.Notice, startNew: false, automatic: true, entry: ready.Entry, confirm: () =>
                    {
                        // Directory/program checks can take time. Decide again after them, before handing off to the launcher.
                        if (!Load(observe: true) || !ReadPreferences(TimeSpan.Zero) || Settings != settings ||
                            Reminder(ready.Notice.Id) is not { } current || !ReadyAtHandoff(ready, current, runRecord))
                            throw new AutomaticRunDeferred();
                    }, handoff: () =>
                    {
                        if (!TryDecide(ready, out var started, out _, settings) || started is null)
                            throw new AutomaticRunDeferred();
                        activeRunRecords[ready.Notice.Id] = ready.Entry;
                    });
                }
                catch (AutomaticRunDeferred) { deferred = true; }
                finally
                {
                    if (!deferred && automaticQueue.TryPeek(out var head) && head == queued) automaticQueue.Dequeue();
                    Sync(handle: !deferred && pendingResults.Count == 0);
                }
                if (deferred) break;
            }
        }
        finally { draining = false; }
    }

    private bool ReadyAtHandoff(AutomaticTurn turn, Reminder r, RunRecord record)
    {
        var at = File.Path is null ? clock.Now : clock.Now.WholeSecond();
        return !disposed && record.IsWaiting(turn.Entry, r) && r.FireAt <= at && !r.NeedsRoll(at, Calendar) &&
            r.HandlingAt(at.Since(r.FireAt), AllowsAutomaticRuns) == ReminderKind.Handling.Run && r.Notes == turn.Notice.Notes &&
            !WaitsForClick(r.Applying(r.LateRule(at.Since(r.FireAt)))) && SameAction(r with { HandledAt = at }, turn.Notice);
    }

    // The first decision can replace or take out a turn. The final decision either saves Started or defers.
    private bool TryDecide(AutomaticTurn queued, out AutomaticTurn? ready, out Reminder? yielded, LaunchSettings? prepared = null)
    {
        AutomaticTurn? launch = null;
        Reminder? panel = null;
        var defer = false;
        var saved = Commit(null, (list, file) =>
        {
            if (!ReadPreferences(TimeSpan.Zero)) { defer = true; return; }
            Now = clock.Now;
            var at = File.Path is null ? Now : Now.WholeSecond();
            var i = list.FindIndex(r => r.Id == queued.Notice.Id);
            var r = i < 0 ? null : list[i];
            if (prepared is not null)
            {
                if (Settings == prepared && r is not null && ReadyAtHandoff(queued, r, file.Runs) &&
                    !file.Runs.Blocks(r, queued.Entry))
                {
                    file.Runs = file.Runs.End(queued.Entry, RunRecord.Result.Started);
                    launch = queued;
                }
                else defer = true;
                return;
            }

            if (r is null || !file.Runs.IsWaiting(queued.Entry, r))
            {
                file.Runs = file.Runs.EndWaiting(queued.Entry);
                return;
            }
            if (launching.Contains(r.Id)) { defer = true; return; }
            if (r.FireAt > at)
            {
                // The clock went back, so this fire can be handled again at its time.
                list[i] = r with { HandledAt = null };
                file.Runs = file.Runs.EndWaiting(queued.Entry);
                return;
            }
            // A turn that missed its next slot runs for the newest one.
            if (r.NeedsRoll(at, Calendar)) r = r.Roll(at, Calendar, file.Runs);
            var how = r.HandlingAt(at.Since(r.FireAt), AllowsAutomaticRuns);
            r = r with { HandledAt = at };
            if (how == ReminderKind.Handling.Expire) r = r.Closed(ReminderStatus.Expired, "rule", at);
            var canRun = how == ReminderKind.Handling.Run && !WaitsForClick(r) && !file.Runs.Blocks(r, queued.Entry);
            var entry = queued.Entry;
            if (!canRun || !SameFire(r, queued.Notice))
            {
                file.Runs = file.Runs.EndWaiting(entry);
                if (canRun) file.Runs = file.Runs.Begin(r, RunRecord.Actor.App, RunRecord.Result.Waiting, at, out entry);
            }
            if (canRun) launch = new(r, entry);
            else panel = r;
            list[i] = r;
            if (r.Status == ReminderStatus.Expired) FollowSeries(file, list, Now, other => other.Id != r.Id);
        }, resync: false);
        ready = saved ? launch : null;
        yielded = saved ? panel : null;
        return saved && !defer;
    }

    private sealed class AutomaticRunDeferred : Exception;
}
