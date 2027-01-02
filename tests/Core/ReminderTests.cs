using static AgentReminders.ReminderTestSupport;
using static AgentReminders.TestSupport;
using static AgentReminders.ReminderStatus;

namespace AgentReminders.Tests;

public sealed class ReminderTests
{
    private static readonly DateTimeOffset Due = T0.Plus(3600);

    [Theory]
    [InlineData(3600)]
    [InlineData(7200)]
    public void RollingARepeatUsesALaterSlotOnlyOnce(int runOffset)
    {
        var r = Sample(due: Due) with { Repeating = new(Repeat.Every("1h"), Left: 1) };
        var later = r with { DueAt = Due.Plus(runOffset) };
        var record = new RunRecord().Begin(later, RunRecord.Actor.User, RunRecord.Result.Ran, Due, out _);
        var next = r.Roll(Due.Plus(3600), TimeZoneInfo.Utc, record);
        Assert.Equal(1L, next.Repeating?.Left);
        var following = next.Roll(Due.Plus(7200), TimeZoneInfo.Utc, record);
        Assert.Equal(Due.Plus(7200), following.DueAt);
        Assert.Equal(runOffset == 3600 ? 0L : 1L, following.Repeating?.Left);
        Assert.Equal(0L, following.Roll(Due.Plus(10800), TimeZoneInfo.Utc, record).Repeating?.Left);
    }

    [Fact]
    public void ARunSlotCanUseUpTheSeriesWhileTheAppSleeps()
    {
        var ran = Due.Plus(3600);
        var afterSleep = ran.Plus(3600);
        var r = Sample(due: Due) with { Repeating = new(Repeat.Every("1h"), Left: 0) };
        var record = new RunRecord().Begin(r with { DueAt = ran }, RunRecord.Actor.User, RunRecord.Result.Ran, ran, out _);
        var awake = r.Roll(ran, TimeZoneInfo.Utc, record).Roll(afterSleep, TimeZoneInfo.Utc, record);
        var asleep = r.Roll(afterSleep, TimeZoneInfo.Utc, record);
        Assert.Null(awake.Repeating);
        Assert.Equal(awake, asleep);
        Assert.Equal(ran, asleep.DueAt);
        Assert.True(record.Blocks(asleep));
    }

    [Fact]
    public void RollingOnlyCountsRunTimesOnTheSchedule()
    {
        var ran = Due.Plus(3600);
        var offSchedule = ran.Plus(1800);
        var afterSleep = ran.Plus(3600);
        var r = Sample(due: Due) with { Repeating = new(Repeat.Every("1h"), Left: 1) };
        var record = new RunRecord().Begin(r with { DueAt = ran }, RunRecord.Actor.User, RunRecord.Result.Ran, ran, out _)
            .Begin(r with { DueAt = offSchedule }, RunRecord.Actor.User, RunRecord.Result.Ran, offSchedule, out _);
        var rolled = r.Roll(afterSleep, TimeZoneInfo.Utc, record);
        Assert.Equal(afterSleep, rolled.DueAt);
        Assert.Equal(0L, rolled.Repeating?.Left);
        Assert.Null(rolled.HandledAt);
    }

    [Fact]
    public void EditingWithinTheSameSecondKeepsTheOriginalTimeAndHandling()
    {
        var row = Sample(due: Due.Plus(0.2)) with { HandledAt = Due, SnoozedUntil = Due.Plus(60) };
        var edited = row.Edited(r => r with { DueAt = Due.Plus(0.9), Title = "Edited" }, Due.Plus(0.5));
        Assert.Equal(row with { Title = "Edited" }, edited);
        Assert.Throws<Reminder.Refusal>(() => row.Edited(r => r with { DueAt = Due.Plus(1.9) }, Due.Plus(1.2)));
    }

    [Fact]
    public void ARepeatMovedEarlierDoesNotSpendTheOriginalFiresRun()
    {
        var r = Sample(due: Due) with { HandledAt = Due, SnoozedUntil = Due.Plus(60), Repeating = new(Repeat.Every("1h"), Left: 0) };
        var record = new RunRecord().Begin(r, RunRecord.Actor.User, RunRecord.Result.Ran, Due, out _);
        var earlier = Due.Plus(-1800);
        var moved = r.Edited(value => value with { DueAt = earlier }, T0);
        var next = earlier.Plus(3600);
        Assert.Equal(next, moved.Roll(next, TimeZoneInfo.Utc, record).DueAt);
        Assert.False(record.Blocks(moved));
    }

    [Fact]
    public void AnEarlyFailedCommandKeepsThePreviousRunOfThisFire()
    {
        var command = new Reminder("abcd0001", "Sample", Due, T0, "user")
            { Action = ReminderAction.Command, Command = "sample", Repeating = new(Repeat.Every("1h"), Left: 0) };
        var record = new RunRecord().Begin(command, RunRecord.Actor.User, RunRecord.Result.Ran, T0, out var previous)
            .Begin(command, RunRecord.Actor.User, RunRecord.Result.Started, T0, out var retry);
        record = record.End(retry, null);
        var failed = command.RanCommand(23, T0, T0.Plus(10));
        Assert.Equal(previous, Assert.Single(record.Runs).Id);
        Assert.Null(failed.Roll(Due.Plus(3600), TimeZoneInfo.Utc, record).Repeating);
    }

    [Fact]
    public void ASessionAfterAFailedCommandCanBeMarked()
    {
        var command = new Reminder("abcd0001", "Test", Due, T0, "user")
            { Action = ReminderAction.Command, Command = "test" };
        var failed = command.RanCommand(9, Due, Due);
        var session = (failed with { Action = ReminderAction.New, Prompt = "test" }).Launched(null, Due.Plus(1));
        Assert.Null(session.ExitStatus);
        Assert.True(session.WasLaunched);
        Assert.Equal(Reminder.Phase.Seen, session.MarkedSeen("test-agent", null, Due.Plus(2)).AgentPhase);
    }

    [Fact]
    public void StateAtTheBoundaries()
    {
        var r = Sample(due: Due);
        Assert.Equal(ReminderState.Upcoming, r.State(Due.Plus(-1)));
        Assert.Equal(ReminderState.Due, r.State(Due));
        Assert.False(r.IsOverdue(Due.Plus(60)));
        Assert.True(r.IsOverdue(Due.Plus(61)));
        r = r with { SnoozedUntil = Due.Plus(600) };
        Assert.Equal(Due.Plus(600), r.FireAt);
        Assert.Equal(ReminderState.Snoozed, r.State(Due.Plus(599)));
        Assert.Equal(ReminderState.Due, r.State(Due.Plus(600)));
        Assert.Equal(ReminderState.Done, (r with { Status = Done }).State(Due.Plus(600)));
        Assert.Equal(ReminderState.Dismissed, (r with { Status = Dismissed }).State(T0));
    }

    [Fact]
    public void CatchUpAfterAThreeDayGap()
    {
        var r = Sample(due: Due);
        var later = Due.Plus(3 * 86_400);
        Assert.Equal(ReminderState.Due, r.State(later));
        Assert.True(r.IsOverdue(later));
    }

    [Fact]
    public void SnoozeOnlyWhenDue()
    {
        var r = Sample(due: Due);
        Assert.Equal(Reminder.Refusal.Kinds.NotDue, Assert.Throws<Reminder.Refusal>(() => r.Snoozed(Due.Plus(7200), T0)).Kind);
        var snoozed = r.Snoozed(Due.Plus(600), Due);
        Assert.Equal(Due.Plus(600), snoozed.SnoozedUntil);
        Assert.Equal(ReminderState.Snoozed, snoozed.State(Due.Plus(599)));
        Assert.Equal(ReminderState.Due, snoozed.State(Due.Plus(600)));
        Assert.Equal(ReminderState.Done, snoozed.Closed(Done, "user", Due.Plus(30)).State(Due.Plus(600)));
        var refusal = Assert.Throws<Reminder.Refusal>(() => r.Closed(Done, "user", T0).Snoozed(Due, Due));
        Assert.Equal(Reminder.Refusal.Kinds.NotScheduled, refusal.Kind);
        Assert.Equal(Done, refusal.Status);
    }

    [Fact]
    public void DoneAndDismissOnlyWhenScheduled()
    {
        var r = Sample();
        var done = r.Closed(Done, "user", T0);
        Assert.Equal(["done", "user"], new[] { done.Status.Raw(), done.ClosedBy });
        Assert.Equal(T0, done.ClosedAt);
        var refused = Assert.Throws<Reminder.Refusal>(() => done.Closed(Dismissed, "user", T0));
        Assert.Equal(Reminder.Refusal.Kinds.NotScheduled, refused.Kind);
        Assert.Equal(Done, refused.Status);
        var dismissed = r.Closed(Dismissed, SessionB, T0);
        Assert.Equal(ReminderState.Dismissed, dismissed.State(T0));
        refused = Assert.Throws<Reminder.Refusal>(() => dismissed.Closed(Done, "user", T0));
        Assert.Equal(Reminder.Refusal.Kinds.NotScheduled, refused.Kind);
        Assert.Equal(Dismissed, refused.Status);
    }

    [Fact]
    public void LaunchMarksDone()
    {
        using var folder = new TestFolder();
        var r = Sample(action: ReminderAction.New, cwd: folder.Path);
        var launched = r.Launched(SessionB, Due);
        Assert.Equal(Done, launched.Status);
        Assert.Equal("launch", launched.ClosedBy);
        Assert.Equal(Due, launched.LaunchedAt);
        Assert.Equal(SessionB, launched.LaunchedSessionID);
        var refused = Assert.Throws<Reminder.Refusal>(() => launched.Launched(null, Due));
        Assert.Equal(Reminder.Refusal.Kinds.NotScheduled, refused.Kind);
        Assert.Equal(Done, refused.Status);
        Assert.Null(Record.Exception(() => r.Launched(null, T0)));
    }

    [Fact]
    public void ReopenClearsTheCloseAndTheSnooze()
    {
        var r = Sample(due: Due) with { SnoozedUntil = Due.Plus(600) };
        Assert.Equal(Reminder.Refusal.Kinds.NotClosed, Assert.Throws<Reminder.Refusal>(() => r.Reopened()).Kind);
        var reopened = r.Closed(Dismissed, "user", T0).Reopened();
        Assert.Equal(Scheduled, reopened.Status);
        Assert.Null(reopened.ClosedAt);
        Assert.Equal("", reopened.ClosedBy);
        Assert.Null(reopened.SnoozedUntil);
        Assert.Equal(ReminderState.Due, reopened.State(Due.Plus(86_400)));
    }

    [Fact]
    public void EditRules()
    {
        using var home = new TestFolder();
        var app = home.Folder("Code", "app");
        var r = Sample(due: Due) with { SnoozedUntil = Due.Plus(600) };
        var retitled = r.Edited(x => x with { Title = "New title" }, home: home.Path);
        Assert.Equal(r.SnoozedUntil, retitled.SnoozedUntil);
        Assert.Null(r.Edited(x => x with { DueAt = Due.Plus(86_400) }, T0, home.Path).SnoozedUntil);
        CheckInvalid("The time is in the past", () => r.Edited(x => x with { DueAt = T0.Plus(-1) }, T0, home.Path));
        CheckInvalid("A folder is needed to start the session in", () => r.Edited(x => x with { Action = ReminderAction.New }, home: home.Path));
        CheckInvalid("The prompt is empty", () => r.Edited(x => x with { Action = ReminderAction.New, Cwd = app }, home: home.Path));
        Assert.Null(Record.Exception(() => r.Edited(x => x with { Action = ReminderAction.New, Cwd = app, Prompt = "Go" }, home: home.Path)));
        var closed = r.Closed(Done, "user", T0);
        var refused = Assert.Throws<Reminder.Refusal>(() => closed.Edited(x => x with { Title = "x" }, home: home.Path));
        Assert.Equal(Reminder.Refusal.Kinds.NotScheduled, refused.Kind);
        Assert.Equal(Done, refused.Status);

        static void CheckInvalid(string message, Func<Reminder> change)
        {
            var refusal = Assert.Throws<Reminder.Refusal>(() => change());
            Assert.Equal(Reminder.Refusal.Kinds.Invalid, refusal.Kind);
            Assert.Equal(message, refusal.Message);
        }
    }

    [Fact]
    public void Problems()
    {
        using var home = new TestFolder();
        var app = home.Folder("Code", "app");
        home.Folder("Code", "other");
        var r = Sample(action: ReminderAction.Resume, cwd: app);
        Assert.Empty(r.Problems(home: home.Path));
        Assert.Equal([Reminder.Field.Session], (r with { SessionID = "../etc" }).Problems(home: home.Path).Select(x => x.Field));
        Assert.Equal([Reminder.Field.Folder], (r with { Cwd = app + "/../other" }).Problems(home: home.Path).Select(x => x.Field));
        r = r with { Cwd = "~/Code/app" };
        Assert.Empty(r.Problems(home: home.Path));
        Assert.Equal([Reminder.Field.Prompt], (r with { Prompt = new string('x', Reminder.PromptMaxBytes + 1) }).Problems(home: home.Path).Select(x => x.Field));
        Assert.Equal([Reminder.Field.Title, Reminder.Field.When], (r with { Title = " ", Prompt = "ok" }).Problems(T0.Plus(7200), home.Path).Select(x => x.Field));
    }

    [Fact]
    public void Cleaning()
    {
        Assert.Equal("Check the deploy", Reminder.CleanTitle("Check\nthe\u200B deploy\u0007"));
        Assert.Equal(Reminder.TitleMax, Text.Count(Reminder.CleanTitle(new string('a', 300))));
        Assert.Equal("line one\nline two", Reminder.CleanNotes("line one\u202E\nline\ttwo\n"));
        Assert.Equal("cli", Reminder.CleanBy(""));
        Assert.Equal(Reminder.ByMax, Text.Count(Reminder.CleanBy(new string('b', 100))));
        foreach (var reserved in new[] { "user", "User", "launch", " cli\u0007" })
            Assert.Equal("cli", Reminder.CleanBy(reserved));
    }

    [Fact]
    public void DecodingCleansAndKeepsTheAppsOwnRecords()
    {
        var r = ReadReminder("""{"id":"aaaa0001","title":"Check\u0007 the\u200b deploy","notes":"a\u202e\nb","dueAt":"2027-01-15T09:00:00Z","createdBy":"user","closedBy":"launch\u001b","status":"done","configDir":"/sample/config"}""");
        Assert.Equal("Check  the deploy", r.Title);
        Assert.Equal("a\nb", r.Notes);
        Assert.Equal("user", r.CreatedBy);
        Assert.Equal("launch", r.ClosedBy);
        Assert.Equal("/sample/config", r.ConfigDir);
        var old = ReadReminder("""{"id":"a","title":"t","dueAt":"2027-01-15T09:00:00Z"}""");
        Assert.Null(old.ConfigDir);
        Assert.Equal("", old.ClosedBy);
    }

    [Fact]
    public void NewIDIsEightHexAndUnique()
    {
        Assert.Matches("^[0-9a-f]{8}$", Reminder.NewID(new HashSet<string>()));
        var seen = new HashSet<string>();
        for (var i = 0; i < 200; i++) seen.Add(Reminder.NewID(seen));
        Assert.Equal(200, seen.Count);
    }

    [Fact]
    public void PruneDropsOnlyOldClosedOnes()
    {
        var old = Sample("aaaa0001").Closed(Done, "user", T0);
        var recent = Sample("aaaa0002").Closed(Dismissed, "user", T0.Plus(20 * 86_400));
        var scheduled = Sample("aaaa0003", due: T0.Plus(-90 * 86_400));
        List<Reminder> all = [old, recent, scheduled];
        Reminder.Prune(all, T0.Plus(30 * 86_400 + 1));
        Assert.Equal(["aaaa0002", "aaaa0003"], all.Select(x => x.Id));
    }

    [Fact]
    public void SortDueFirstThenFireAtThenClosedNewestFirst()
    {
        var upcomingLate = Sample("aaaa0001", due: T0.Plus(7200));
        var upcomingSoon = Sample("aaaa0002", due: T0.Plus(600));
        var due = Sample("aaaa0003", due: T0.Plus(-60));
        var closedOld = Sample("aaaa0004").Closed(Done, "user", T0.Plus(-100));
        var closedNew = Sample("aaaa0005").Closed(Dismissed, "user", T0);
        Assert.Equal(["aaaa0003", "aaaa0002", "aaaa0001", "aaaa0005", "aaaa0004"],
            Reminder.Sorted([closedOld, upcomingLate, closedNew, upcomingSoon, due], T0).Select(x => x.Id));
    }

    [Fact]
    public void ChangesAndSwapUndoAndRedo()
    {
        var (a, b, c) = (Sample("aaaa0001"), Sample("aaaa0002"), Sample("aaaa0003"));
        List<Reminder> list = [a, b, c];
        var before = list.ToArray();
        list[0] = a.Closed(Done, "user", T0);
        list.RemoveAt(1);
        list.Add(Sample("aaaa0004"));
        var undo = Reminder.Changes(before, list);
        Assert.Equal(["aaaa0001", "aaaa0002", "aaaa0004"], undo.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("aaaa0004", undo.Keys);
        Assert.Null(undo["aaaa0004"]);
        list[1] = list[1] with { Title = "Changed by the CLI" };
        var redo = Reminder.Swap(list, undo);
        Assert.Equal(["aaaa0001", "aaaa0002", "aaaa0003"], list.Select(x => x.Id).Order(StringComparer.Ordinal));
        Assert.Equal(Scheduled, list.First(x => x.Id == "aaaa0001").Status);
        Assert.Equal("Changed by the CLI", list.First(x => x.Id == "aaaa0003").Title);
        Reminder.Swap(list, redo);
        Assert.Equal(["aaaa0001", "aaaa0003", "aaaa0004"], list.Select(x => x.Id).Order(StringComparer.Ordinal));
        Assert.Equal(Done, list.First(x => x.Id == "aaaa0001").Status);
        Assert.Empty(Reminder.Changes(list, list));
    }
}
