using System.Text;

namespace AgentReminders;

internal sealed partial class Store
{
    private sealed class AutomaticClaim(Reminder notice, string runID)
    {
        internal Reminder Notice { get; set; } = notice;
        internal string RunID { get; } = runID;
    }
    private readonly Queue<AutomaticClaim> automaticQueue = new();
    private readonly Dictionary<string, Reminder> interrupted = [];
    private readonly HashSet<string> spentClaims = [];

    internal bool RunningAutomatically(string id) => Reminder(id) is { } r && WaitingForTurn(r);
    internal bool WaitingForTurn(Reminder r) => r.Status == ReminderStatus.Scheduled &&
        automaticQueue.Any(run => SameFire(run.Notice, r));

    private static bool SameFire(Reminder a, Reminder b) => a.Id == b.Id && a.DueAt == b.DueAt && a.FireAt == b.FireAt;

    private string? ClaimPath(Reminder r) => File.RunsDirectory is { } folder &&
        global::AgentReminders.Reminder.LogName(r.Id, r.FireAt) is not null
        ? Path.Combine(folder, FormattableString.Invariant($"auto-{Path.GetFileName(File.Path)}-{r.Id}-{r.DueAt.UtcTicks}-{r.FireAt.UtcTicks}.claim"))
        : null;

    /// <summary>The claims of this planned time, whichever snooze of it they were for.</summary>
    private static IEnumerable<string> Claims(string[] files, string path)
    {
        var time = path[..path.LastIndexOf('-')];
        return files.Where(file => file.StartsWith(time + "-", StringComparison.Ordinal) || file == time + ".claim");
    }

    private static string[] ClaimFiles(string folder)
    {
        try { return Directory.GetFiles(folder, "auto-*.claim"); }
        catch (Exception error) when (PreferenceProblem(error)) { return []; }
    }

    private void ReleaseTime(Reminder notice)
    {
        if (ClaimPath(notice) is not { } path) return;
        foreach (var file in Claims(ClaimFiles(Path.GetDirectoryName(path)!), path).ToArray()) DeleteClaim(file);
    }

    private void ReleaseClaim(Reminder notice)
    {
        if (ClaimPath(notice) is { } path) DeleteClaim(path);
    }

    // A claim that cannot be deleted now is no sign of an interrupted run; the next tick tries again.
    private void DeleteClaim(string path)
    {
        var deleted = false;
        try { deleted = Files.Delete(path, TimeSpan.Zero); }
        catch (Exception error) when (PreferenceProblem(error)) { }
        if (deleted) spentClaims.Remove(path);
        else spentClaims.Add(path);
    }

    private void RecoverInterrupted()
    {
        if (AppMode != Mode.App || File.RunsDirectory is not { } folder) return;
        foreach (var path in spentClaims.ToArray()) DeleteClaim(path);
        foreach (var (id, old) in interrupted.ToArray())
        {
            if (Reminder(id) is { Status: ReminderStatus.Scheduled } current && current.DueAt == old.DueAt) continue;
            interrupted.Remove(id);
            failures.Remove(id);
            ReleaseTime(old);
        }
        string[]? files = null;
        // Started before the app ended, and snoozed since: nobody knows how far it came, so it still waits for a click.
        bool StartedEarlier(string path) => Claims(files ??= ClaimFiles(folder), path).Any(file =>
        {
            if (spentClaims.Contains(file)) return false;
            try { return Files.Read(file, TimeSpan.Zero) is { } other && Started(Encoding.UTF8.GetString(other)); }
            catch (Exception error) when (PreferenceProblem(error)) { return true; }
        });
        bool Started(string token) => AgentRun.IsValidID(token) && System.IO.File.Exists(AgentRun.StartedPath(folder, token));
        foreach (var r in Reminders)
        {
            if (r.Status != ReminderStatus.Scheduled || launching.Contains(r.Id) || WaitingForTurn(r) ||
                (r.HandledAt is null && r.State(Now) != ReminderState.Due) || ClaimPath(r) is not { } path || spentClaims.Contains(path)) continue;
            // Snoozing an interruption already shown here leaves the decision to retry with the user.
            if (interrupted.TryGetValue(r.Id, out var old) && !SameFire(r, old))
            {
                if (failures.TryGetValue(r.Id, out var failure)) failures[r.Id] = failure with { Automatic = r.Auto };
                continue;
            }
            byte[]? claim;
            try { claim = Files.Read(path, TimeSpan.Zero); }
            catch (Exception error) when (PreferenceProblem(error))
            {
                // If we cannot tell whether this fire was claimed, leave it alone until we can read it.
                interrupted[r.Id] = r;
                failures[r.Id] = new("Agent Reminders closed before this could run", Automatic: r.Auto);
                continue;
            }
            if (claim is null && !StartedEarlier(path))
            {
                if (interrupted.Remove(r.Id)) failures.Remove(r.Id);
                continue;
            }
            var ran = claim is null || Started(Encoding.UTF8.GetString(claim));
            interrupted[r.Id] = r;
            failures[r.Id] = new(ran ? "Agent Reminders closed before the result was known" :
                "Agent Reminders closed before this could run", Automatic: r.Auto);
        }
    }

    /// <summary>Without readable settings only what needs no permission happens: a rule can still expire a reminder.</summary>
    private void HandleDue(bool readable)
    {
        var automatic = AllowsAutomaticRuns;
        // An interrupted time is never run again by itself, but its series goes on with the next one.
        bool Excluded(Reminder r) => launching.Contains(r.Id) || WaitingForTurn(r) ||
            (interrupted.TryGetValue(r.Id, out var old) && old.DueAt == r.DueAt && !r.NeedsRoll(Now, Calendar)) ||
            (!readable && r.HandlingAt(Now.Since(r.FireAt), allowed: false) != global::AgentReminders.Reminder.Handling.Expire);
        // Closed while it was launching, so the change that closed it could not add the next one.
        bool Stranded(Reminder r) => r.Repeating is not null && r.Status is ReminderStatus.Done or ReminderStatus.Expired &&
            !launching.Contains(r.Id);
        if (ChangesOff || !Reminders.Any(r => Stranded(r) || !Excluded(r) && (r.NeedsHandling(Now) || r.NeedsRoll(Now, Calendar)))) return;
        var at = Now;
        (ValueList<string> Runs, ValueList<string> Skipped) plan = ([], []);
        Reminder[] pending = [];
        List<AutomaticClaim> claimed = [];
        var saved = false;
        try
        {
            saved = Commit(null, list =>
            {
                if (readable && !ReadPreferences(TimeSpan.Zero)) return;
                Now = clock.Now;
                at = File.Path is null ? Now : Now.WholeSecond();
                automatic = AllowsAutomaticRuns;
                pending = list.Where(r => !Excluded(r) && (r.NeedsHandling(at) || r.NeedsRoll(at, Calendar))).ToArray();
                plan = global::AgentReminders.Reminder.HandleDue(list, at, automatic, calendar: Calendar, exclude: Excluded);
                foreach (var id in plan.Runs)
                {
                    var r = list.First(r => r.Id == id);
                    if (WaitsForClick(r)) continue;
                    var run = new AutomaticClaim(r, Guid.NewGuid().ToString("D"));
                    // Claim before saving handledAt so a crash leaves this fire for a click.
                    if (ClaimPath(r) is { } path && !Files.Claim(path, Encoding.UTF8.GetBytes(run.RunID)))
                        continue; // A claim is stronger evidence than an unhandled record.
                    claimed.Add(run);
                }
                global::AgentReminders.Reminder.FollowSeries(list, at, Calendar, r => launching.Contains(r.Id));
            }, resync: false);
        }
        catch (Exception error) when (PreferenceProblem(error))
        {
            busyMutation = true;
            busyMisses = Math.Min(3, busyMisses + 1);
        }
        if (!saved)
        {
            foreach (var run in claimed) ReleaseClaim(run.Notice);
            return;
        }
        foreach (var run in claimed) automaticQueue.Enqueue(run);
        var cutOff = new List<string>();
        foreach (var old in pending)
        {
            var next = Reminder(old.Id);
            if (next is not null && SameFire(next, old) && next.HandledAt == old.HandledAt) continue; // the last of its times: only the series ended
            failures.Remove(old.Id);
            skippedAutomatic.Remove(old.Id);
            if (next is not { } r) continue;
            if (old.DueAt != r.DueAt)
            {
                Panels.EndReminder(old, EndedBy.Rule, Why.Replaced);
                if (interrupted.Remove(r.Id, out var cut))
                {
                    ReleaseTime(cut);
                    cutOff.Add(r.Title);
                }
            }
            // The phone's topic is one of the settings: unreadable, it may be one the user has removed.
            if (readable && r.HandledAt == at && !WaitingForTurn(r))
                Push(r, r.Status == ReminderStatus.Expired ? PhoneKind.Expired : PhoneKind.Due);
        }
        if (cutOff.Count != 0)
            Panels.ShowNote(cutOff.Count == 1 ? "Earlier run was interrupted" : "Earlier runs were interrupted",
                "Agent Reminders closed before these ended. Their next time has come: " + string.Join(", ", cutOff));
        skippedAutomatic.UnionWith(plan.Skipped);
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
                    LeaveQueue(queued);
                    ReleaseClaim(queued.Notice);
                    if (yielded is { } r) Push(r, r.Status == ReminderStatus.Expired ? PhoneKind.Expired : PhoneKind.Due);
                    Sync();
                    continue;
                }
                bool deferred = false;
                try
                {
                    var settings = Settings;
                    await RunCore(ready, startNew: false, automatic: queued, confirm: () =>
                    {
                        // Directory/program checks can take time. Decide again after them, before handing off to the launcher.
                        if (!Load(observe: true) || !ReadPreferences(TimeSpan.Zero) || Settings != settings ||
                            !StillReady(queued, ready))
                            throw new AutomaticRunDeferred();
                    });
                }
                catch (AutomaticRunDeferred) { deferred = true; }
                finally
                {
                    if (!deferred) LeaveQueue(queued);
                    Sync(handle: !deferred && pendingResults.Count == 0);
                }
                if (deferred) break;
            }
        }
        finally { draining = false; }

        bool StillReady(AutomaticClaim claim, Reminder prepared)
        {
            Now = clock.Now;
            var at = File.Path is null ? Now : Now.WholeSecond();
            var r = Reminder(claim.Notice.Id);
            return !disposed && r is not null && SameFire(r, claim.Notice) && r.State(at) == ReminderState.Due &&
                r.HandlingAt(at.Since(r.FireAt), AllowsAutomaticRuns) == global::AgentReminders.Reminder.Handling.Run &&
                !r.NeedsRoll(at, Calendar) && r.Notes == prepared.Notes &&
                !WaitsForClick(r.Applying(r.LateRule(at.Since(r.FireAt)))) && SameAction(r with { HandledAt = at }, prepared);
        }
    }

    private void LeaveQueue(AutomaticClaim run)
    {
        if (automaticQueue.TryPeek(out var head) && head == run) automaticQueue.Dequeue();
    }

    /// <summary>The user runs or reopens it: its old turn must not come back, also not by Undo. A turn that runs now stays.</summary>
    private void DropTurns(string id)
    {
        if (launching.Contains(id)) return;
        var all = automaticQueue.ToArray();
        automaticQueue.Clear();
        foreach (var run in all)
            if (run.Notice.Id == id) ReleaseClaim(run.Notice);
            else automaticQueue.Enqueue(run);
    }

    // True means the head was decided and can leave the queue. A busy file leaves it in place.
    private bool TryDecide(AutomaticClaim queued, out Reminder? ready, out Reminder? yielded)
    {
        ready = yielded = null;
        Reminder? launch = null, panel = null, replacement = null;
        var defer = false;
        var saved = Commit(null, list =>
        {
            if (!ReadPreferences(TimeSpan.Zero)) { defer = true; return; }
            Now = clock.Now;
            var i = list.FindIndex(r => r.Id == queued.Notice.Id);
            if (i < 0 || list[i].Status != ReminderStatus.Scheduled || !SameFire(list[i], queued.Notice)) return;
            var r = list[i];
            if (launching.Contains(r.Id)) { defer = true; return; }
            var at = File.Path is null ? Now : Now.WholeSecond();
            if (r.FireAt > at)
            {
                // The clock went back. Only this claim can have handled this time, so it waits for it again.
                list[i] = r with { HandledAt = null };
                return;
            }
            // A turn that missed its next slot runs for the newest one.
            if (r.NeedsRoll(at, Calendar)) r = r.Roll(at, Calendar);
            var how = r.HandlingAt(at.Since(r.FireAt), AllowsAutomaticRuns);
            r = r with { HandledAt = at };
            if (how == global::AgentReminders.Reminder.Handling.Expire) r = r.Closed(ReminderStatus.Expired, "rule", at);
            if (how == global::AgentReminders.Reminder.Handling.Run && !WaitsForClick(r))
            {
                if (SameFire(r, queued.Notice) || ClaimPath(r) is not { } path) launch = r;
                else
                {
                    try
                    {
                        // An existing claim may already have started this fire.
                        if (Files.Claim(path, Encoding.UTF8.GetBytes(queued.RunID))) replacement = launch = r;
                    }
                    catch (Exception error) when (PreferenceProblem(error)) { panel = r; } // Without a claim only a click runs it.
                }
            }
            else panel = r;
            list[i] = r;
            if (r.Status == ReminderStatus.Expired)
                global::AgentReminders.Reminder.FollowSeries(list, Now, Calendar, other => other.Id != r.Id);
        }, resync: false);
        if (!saved || defer)
        {
            if (replacement is not null) ReleaseClaim(replacement);
            return false;
        }
        if (launch is not null && !SameFire(launch, queued.Notice))
        {
            ReleaseClaim(queued.Notice);
            queued.Notice = launch;
        }
        ready = launch;
        yielded = panel;
        return true;
    }

    private sealed class AutomaticRunDeferred : Exception;
}
