using PadinaKit;
using static AgentReminders.ReminderStore;

namespace AgentReminders;

internal sealed partial class Store
{
    private sealed class AutomaticClaim(Reminder notice, string runID)
    {
        internal Reminder Notice { get; set; } = notice;
        internal string RunID { get; } = runID;
        internal Guid? RecordID { get; set; }
    }
    private readonly Queue<AutomaticClaim> automaticQueue = new();
    private readonly Dictionary<string, Reminder> interrupted = [];
    private readonly HashSet<(string Id, DateTimeOffset DueAt)> startedInterruptions = [];
    private readonly HashSet<string> spentClaims = [];
    private readonly HashSet<Guid> abandonedTurns = [];

    internal IEnumerable<Reminder> QueuedTurns(string id) => automaticQueue.Where(run => run.Notice.Id == id).Select(run => run.Notice);

    // For the comparison in push one, handledAt alone may only mean a panel was shown.
    internal bool LegacyBlocks(Reminder r) => r.LastRunFor == r.FireAt || ran.Contains(RunFire(r)) ||
        interrupted.TryGetValue(r.Id, out var old) && old.DueAt == r.DueAt ||
        File.ClaimPath(r) is { } claim && !spentClaims.Contains(claim) &&
        (System.IO.File.Exists(claim) || HasStartedClaim(r));

    internal bool RunningAutomatically(string id) => Reminder(id) is { } r && WaitingForTurn(r);
    internal bool WaitingForTurn(Reminder r) => r.Status == ReminderStatus.Scheduled &&
        automaticQueue.Any(run => SameFire(run.Notice, r));

    private static bool SameFire(Reminder a, Reminder b) => a.Id == b.Id && a.DueAt == b.DueAt && a.FireAt == b.FireAt;

    private void ReleaseTimes(params IEnumerable<Reminder> notices)
    {
        ILookup<string, string>? claims = null;
        foreach (var notice in notices)
        {
            if (File.ClaimPath(notice) is not { } path) continue;
            try { claims ??= ClaimsByTime(Path.GetDirectoryName(path)!); }
            catch (Exception error) when (PreferenceProblem(error)) { }
            foreach (var file in claims?[PlannedTime(path)] ?? [path]) DeleteClaim(file);
        }
    }

    /// <summary>A run of this planned time started before the app ended, and it was snoozed since: nobody knows how far it came.</summary>
    private bool StartedEarlier(string path, ILookup<string, string> claims, bool assumeStarted = true) => claims[PlannedTime(path)].Any(file =>
    {
        if (spentClaims.Contains(file)) return false;
        try { return Files.Read(file, TimeSpan.Zero) is { } other && Started(path, other); }
        catch (Exception error) when (PreferenceProblem(error)) { return assumeStarted; }
    });

    private bool HasStartedClaim(Reminder r)
    {
        if (File.ClaimPath(r) is not { } path) return false;
        try { return StartedEarlier(path, ClaimsByTime(Path.GetDirectoryName(path)!), assumeStarted: false); }
        catch (Exception error) when (PreferenceProblem(error)) { return false; }
    }

    private void RemoveOrphanClaims()
    {
        if (File.Path is not { } path || File.RunsDirectory is not { } folder || File.RepairedName is not null) return;
        var prefix = $"auto-{Path.GetFileName(path)}-";
        try
        {
            // Shutdown ends Undo. Use the latest readable list under its lock, including closed reminders.
            new ReminderStore(path, repair: false, lockWait: TimeSpan.Zero).Mutate(file =>
            {
                if (!System.IO.File.Exists(path) || new FileInfo(path).Length == 0 || !Directory.Exists(folder) ||
                    (System.IO.File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return;
                var keep = file.Reminders.Select(r => r.Id).Concat(launching).ToHashSet(StringComparer.Ordinal);
                foreach (var claim in Directory.GetFiles(folder, "auto-*.claim"))
                {
                    var name = Path.GetFileName(claim);
                    if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".claim", StringComparison.Ordinal)) continue;
                    var parts = name[prefix.Length..^".claim".Length].Split('-');
                    if (parts.Length is 2 or 3 && parts[0].Length == 8 && parts[0].All(char.IsAsciiHexDigitLower) &&
                        parts.Skip(1).All(part => part.Length > 0 && part.All(char.IsAsciiDigit)) && !keep.Contains(parts[0]))
                        DeleteClaim(claim);
                }
            });
        }
        catch (Exception error) when (PreferenceProblem(error)) { }
    }

    private static bool Started(string path, byte[] claim)
    {
        var (token, _) = ReadClaimToken(claim);
        return AgentRun.IsValidID(token) &&
            System.IO.File.Exists(AgentRun.StartedPath(Path.GetDirectoryName(path)!, token));
    }

    /// <summary>False: this planned time was claimed or started before. Throws when that cannot be told; then nothing may run by itself.</summary>
    private bool TakeClaim(Reminder r, string runID) => File.ClaimPath(r) is not { } path ||
        !StartedEarlier(path, ClaimsByTime(Path.GetDirectoryName(path)!)) && Files.Claim(path, ClaimToken(runID));

    private void ReleaseClaim(Reminder notice)
    {
        if (File.ClaimPath(notice) is { } path) DeleteClaim(path);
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
        if (File.RunsDirectory is not { } folder) return;
        foreach (var path in spentClaims.ToArray()) DeleteClaim(path);
        ILookup<string, string>? claims = null;
        foreach (var (id, old) in interrupted.ToArray())
        {
            if (Reminder(id) is { Status: ReminderStatus.Scheduled } current && current.DueAt == old.DueAt) continue;
            interrupted.Remove(id);
            failures.Remove(id);
            if (old.LastRunFor == old.DueAt) startedInterruptions.Add((old.Id, old.DueAt));
        }
        foreach (var r in Reminders)
        {
            if (r.Status != ReminderStatus.Scheduled || launching.Contains(r.Id) || WaitingForTurn(r) ||
                (r.HandledAt is null && r.State(Now) != ReminderState.Due) || File.ClaimPath(r) is not { } path || spentClaims.Contains(path)) continue;
            // Snoozing an interruption already shown here leaves the decision to retry with the user.
            if (interrupted.TryGetValue(r.Id, out var old) && !SameFire(r, old))
            {
                if (failures.TryGetValue(r.Id, out var failure)) failures[r.Id] = failure with { Automatic = r.Auto };
                continue;
            }
            try { claims ??= ClaimsByTime(folder); }
            catch (Exception error) when (PreferenceProblem(error)) { return; } // TakeClaim lets nothing run until it can be listed.
            byte[]? claim;
            try { claim = claims[PlannedTime(path)].Contains(path) ? Files.Read(path, TimeSpan.Zero) : null; }
            catch (Exception error) when (PreferenceProblem(error))
            {
                // If we cannot tell whether this fire was claimed, leave it alone until we can read it.
                if (!interrupted.ContainsKey(r.Id)) Notice(r, NoticeWhat.RunFailed, NoticeWho.Rule, "missed", begin: true);
                interrupted[r.Id] = r;
                failures[r.Id] = new("Agent Reminders closed before this could run", Automatic: r.Auto);
                continue;
            }
            if (claim is null && !StartedEarlier(path, claims))
            {
                if (interrupted.Remove(r.Id)) failures.Remove(r.Id);
                continue;
            }
            // A confirmed start spends its slot even if the app never got the result.
            var unknown = claim is null || Started(path, claim) || StartedEarlier(path, claims);
            if (!interrupted.ContainsKey(r.Id)) Notice(r, NoticeWhat.RunFailed, NoticeWho.Rule, unknown ? "unknown" : "missed", begin: true);
            interrupted[r.Id] = unknown ? r with { LastRunFor = r.DueAt } : r;
            failures[r.Id] = new(unknown ? "Agent Reminders closed before the result was known" :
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
        RunRecord? beforeClaims = null;
        var saved = false;
        try
        {
            saved = Commit(null, (list, file) =>
            {
                if (readable && !ReadPreferences(TimeSpan.Zero)) return;
                Now = clock.Now;
                at = File.Path is null ? Now : Now.WholeSecond();
                automatic = AllowsAutomaticRuns;
                pending = list.Where(r => !Excluded(r) && (r.NeedsHandling(at) || r.NeedsRoll(at, Calendar))).ToArray();
                // An outside edit may have brought a completed fire back. Count it before rolling,
                // and keep any fire reached by a roll out of the allocation pass too.
                MarkKnownRuns(list);
                for (var i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (!interrupted.TryGetValue(r.Id, out var cut) || cut.DueAt != r.DueAt || Excluded(r)) continue;
                    var restoredAt = r.HandledAt;
                    if (cut.LastRunFor == r.DueAt)
                        list[i] = r = RememberClosedRun(r);
                    // Undo recorded the time it deferred the roll while this claim was still running.
                    if (SameFire(r, cut) && restoredAt is { } restored && restored <= at && r.NeedsRoll(restored, Calendar))
                        list[i] = RollRestored(r, restored);
                }
                plan = global::AgentReminders.Reminder.HandleDue(list, at, automatic, calendar: Calendar,
                    exclude: r => Excluded(r) || IsUnmarkedRun(r));
                for (var i = 0; i < list.Count; i++)
                {
                    var r = list[i];
                    if (r.RanTimes.Count != 0 && pending.Any(old => old.Id == r.Id && old.DueAt < r.DueAt))
                        list[i] = r with { RanTimes = r.RanTimes.RemoveAll(time => time <= at) };
                }
                beforeClaims = file.Runs;
                foreach (var id in plan.Runs)
                {
                    var r = list.First(r => r.Id == id);
                    if (WaitsForClick(r) || ran.Contains(RunFire(r))) continue; // one that had its run was moved away and back
                    var run = new AutomaticClaim(r, Guid.NewGuid().ToString("D"));
                    // Claim before saving handledAt so a crash leaves this fire for a click.
                    if (!TakeClaim(r, run.RunID)) continue; // A claim is stronger evidence than an unhandled record.
                    file.Runs = file.Runs.Begin(r, RunRecord.Actor.App, RunRecord.Result.Waiting, at, out var entry);
                    run.RecordID = entry;
                    claimed.Add(run);
                }
                FollowSeries(file, list, at, r => launching.Contains(r.Id));
            }, resync: false, origin: ReminderNotices.Origin.Clock, finish: (file, wrote) =>
            {
                if (!wrote && beforeClaims is not null) file.Runs = beforeClaims;
            });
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
        var cutOff = new List<Reminder>();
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
                if (interrupted.Remove(r.Id, out var cut)) cutOff.Add(cut);
            }
            // The phone's topic is one of the settings: unreadable, it may be one the user has removed.
            if (readable && r.HandledAt == at && !WaitingForTurn(r))
                Push(r, r.Status == ReminderStatus.Expired ? PhoneKind.Expired : PhoneKind.Due);
        }
        ReleaseTimes(cutOff);
        if (cutOff.Count != 0)
            Panels.ShowNote(cutOff.Count == 1 ? "Earlier run was interrupted" : "Earlier runs were interrupted",
                "Agent Reminders closed before these ended. Their next time has come: " + string.Join(", ", cutOff.Select(r => r.Title)));
        skippedAutomatic.UnionWith(plan.Skipped);
        if (plan.Runs.Count > claimed.Count) RecoverInterrupted(); // says why it did not run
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
                !r.NeedsRoll(at, Calendar) && r.LastRunFor != r.FireAt && r.Notes == prepared.Notes &&
                !WaitsForClick(r.Applying(r.LateRule(at.Since(r.FireAt)))) && SameAction(r with { HandledAt = at }, prepared);
        }
    }

    private void LeaveQueue(AutomaticClaim run)
    {
        if (automaticQueue.TryPeek(out var head) && head == run)
        {
            automaticQueue.Dequeue();
            if (!pendingResults.ContainsKey(run.Notice.Id)) AbandonTurn(run); // else its result settles the entry
        }
    }

    /// <summary>The user runs or reopens it: its old turn must not come back, also not by Undo. A turn that runs now stays.</summary>
    private void DropTurns(string id, bool record = true)
    {
        if (launching.Contains(id)) return;
        var all = automaticQueue.ToArray();
        automaticQueue.Clear();
        foreach (var run in all)
            if (run.Notice.Id == id)
            {
                ReleaseClaim(run.Notice);
                if (run.RecordID is { } entry) abandonedTurns.Add(entry);
            }
            else automaticQueue.Enqueue(run);
        if (record) FlushAbandonedTurns();
    }

    private static RunRecord EndWaiting(RunRecord record, Guid? id) =>
        id is { } entry && record.Runs.Any(run => run.Id == entry && run.Result == RunRecord.Result.Waiting)
            ? record.End(entry, null) : record;

    private void AbandonTurn(AutomaticClaim run)
    {
        if (run.RecordID is { } id) abandonedTurns.Add(id);
        FlushAbandonedTurns();
    }

    private void FlushAbandonedTurns()
    {
        if (abandonedTurns.Count != 0 && File.TryChangeRunRecord(record =>
        {
            foreach (var id in abandonedTurns) record = EndWaiting(record, id);
            return record;
        })) abandonedTurns.Clear();
    }

    private void StartAutomaticRecord(AutomaticClaim queued, Reminder ready)
    {
        File.TryChangeRunRecord(record =>
        {
            if (queued.RecordID is { } id && record.Runs.Any(run => run.Id == id))
                return record.End(id, RunRecord.Result.Started);
            // The shadow could not save the queue entry, or a click took it out while the old turn was off.
            record = record.Begin(ready, RunRecord.Actor.App, RunRecord.Result.Started, clock.Now, out var started);
            queued.RecordID = started;
            return record;
        });
    }

    // True means the head was decided and can leave the queue. A busy file leaves it in place.
    private bool TryDecide(AutomaticClaim queued, out Reminder? ready, out Reminder? yielded)
    {
        ready = yielded = null;
        Reminder? launch = null, panel = null, replacement = null;
        var defer = false;
        Guid? replacementID = null;
        RunRecord? beforeDecision = null;
        var saved = Commit(null, (list, file) =>
        {
            beforeDecision = file.Runs;
            Decide(list, file);
            if (defer) return;
            if (launch is null) file.Runs = EndWaiting(file.Runs, queued.RecordID);
            if (replacement is not null)
            {
                if (queued.RecordID is { } old) file.Runs = file.Runs.End(old, null);
                file.Runs = file.Runs.Begin(replacement, RunRecord.Actor.App, RunRecord.Result.Waiting, Now, out var entry);
                replacementID = entry;
            }
        }, resync: false, finish: (file, wrote) =>
        {
            if (!wrote && beforeDecision is not null) file.Runs = beforeDecision;
        });

        void Decide(List<Reminder> list, ReminderFile file)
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
                if (r.LastRunFor != r.FireAt) list[i] = r with { HandledAt = null };
                return;
            }
            // A turn that missed its next slot runs for the newest one.
            if (r.NeedsRoll(at, Calendar)) r = r.Roll(at, Calendar);
            if (r.LastRunFor == r.FireAt || ran.Contains(RunFire(r)))
            {
                list[i] = panel = MarkRun(r);
                return;
            }
            var how = r.HandlingAt(at.Since(r.FireAt), AllowsAutomaticRuns);
            r = r with { HandledAt = at };
            if (how == global::AgentReminders.Reminder.Handling.Expire) r = r.Closed(ReminderStatus.Expired, "rule", at);
            if (how == global::AgentReminders.Reminder.Handling.Run && !WaitsForClick(r))
            {
                if (SameFire(r, queued.Notice)) launch = r;
                else
                {
                    try
                    {
                        // An existing claim may already have started this fire.
                        if (TakeClaim(r, queued.RunID)) replacement = launch = r;
                    }
                    catch (Exception error) when (PreferenceProblem(error)) { panel = r; } // Without a claim only a click runs it.
                }
            }
            else panel = r;
            list[i] = r;
            if (r.Status == ReminderStatus.Expired)
                FollowSeries(file, list, Now, other => other.Id != r.Id);
        }
        if (!saved || defer)
        {
            if (replacement is not null) ReleaseClaim(replacement);
            return false;
        }
        if (launch is not null && !SameFire(launch, queued.Notice))
        {
            ReleaseClaim(queued.Notice);
            queued.Notice = launch;
            queued.RecordID = replacementID;
        }
        ready = launch;
        yielded = panel;
        return true;
    }

    private sealed class AutomaticRunDeferred : Exception;
}
