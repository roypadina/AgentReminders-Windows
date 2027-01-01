using static AgentReminders.ReminderTestSupport;
using static AgentReminders.TestSupport;
using static AgentReminders.Reminder.Phase;

namespace AgentReminders.Tests;

// PromptAsksForSeenAndDone requires the launch planner.
// CLIMarkTests.SeenAndDoneWithNotes requires the CLI.
public sealed class AgentMarksTests
{
    private static readonly DateTimeOffset Due = T0.Plus(-60);
    private static Reminder Launched(bool automatic, ReminderAction action = ReminderAction.Resume) =>
        Sample(due: Due, action: action).Launched(SessionA, T0, automatic);

    [Fact]
    public void Phases()
    {
        Assert.Null(Sample(due: Due, action: ReminderAction.Resume).AgentPhase);
        Assert.Equal(Started, Launched(false).AgentPhase);
        var ran = Launched(true);
        Assert.Equal(Ran, ran.AgentPhase);
        Assert.Equal(T0, ran.AutomaticRunAt);
        Assert.Equal(ReminderStatus.Done, ran.Status);
        var seen = ran.MarkedSeen(SessionA, "on it", T0.Plus(5));
        Assert.Equal(Seen, seen.AgentPhase);
        Assert.Equal("on it", seen.AgentNote);
        var done = seen.MarkedDone(SessionA, "all clean", T0.Plus(60));
        Assert.Equal(Done, done.AgentPhase);
        Assert.Equal("launch", done.ClosedBy);
        Assert.Equal("all clean", done.AgentNote);
        Assert.Equal("on it", seen.MarkedDone(SessionA, null, T0.Plus(60)).AgentNote);
    }

    [Fact]
    public void AwaitsAgent()
    {
        foreach (var automatic in new[] { true, false })
        {
            var r = Launched(automatic);
            Assert.True(r.AwaitsAgent(T0.Plus(119)));
            Assert.False(r.AwaitsAgent(T0.Plus(120)));
            Assert.False(r.MarkedSeen(SessionA, null, T0.Plus(5)).AwaitsAgent(T0.Plus(6)));
        }
        Assert.False(Sample(due: Due).Closed(ReminderStatus.Done, "user", T0).AwaitsAgent(T0.Plus(1)));
    }

    [Fact]
    public void SeenAfterALaunchOrOnADueOne()
    {
        var seenDue = Sample(due: Due).MarkedSeen("x", "looking", T0);
        Assert.Equal(ReminderStatus.Scheduled, seenDue.Status);
        Assert.True(seenDue.SeenThisFire);
        Assert.False(seenDue.Snoozed(T0.Plus(3600), T0).SeenThisFire);
        Assert.Null(seenDue.Launched(null, T0).SeenAt);
        Assert.Equal(Reminder.Refusal.Kinds.NotDue, Assert.Throws<Reminder.Refusal>(() => Sample().MarkedSeen("x", null, T0)).Kind);
        var userDone = Sample(due: Due).Closed(ReminderStatus.Done, "user", T0);
        Assert.Equal(Reminder.Refusal.Kinds.NotLaunched, Assert.Throws<Reminder.Refusal>(() => userDone.MarkedSeen("x", null, T0)).Kind);
        var command = Launched(true, ReminderAction.Command);
        Assert.Equal(Reminder.Refusal.Kinds.NotLaunched, Assert.Throws<Reminder.Refusal>(() => command.MarkedSeen("x", null, T0)).Kind);
        var done = Launched(true).MarkedDone("x", null, T0);
        Assert.Equal(done, done.MarkedSeen("x", "late", T0.Plus(9)));
    }

    [Fact]
    public void DoneOnAScheduledOneClosesIt()
    {
        var r = Sample(due: Due).MarkedDone("deploy-check", "checked", T0);
        Assert.Equal(ReminderStatus.Done, r.Status);
        Assert.Equal("deploy-check", r.ClosedBy);
        Assert.Equal(T0, r.AgentDoneAt);
        Assert.Null(r.AgentPhase);
        var dismissed = Sample(due: Due).Closed(ReminderStatus.Dismissed, "user", T0);
        var refusal = Assert.Throws<Reminder.Refusal>(() => dismissed.MarkedDone("x", null, T0));
        Assert.Equal(Reminder.Refusal.Kinds.NotScheduled, refusal.Kind);
        Assert.Equal(ReminderStatus.Dismissed, refusal.Status);
    }

    [Fact]
    public void ReopenAndKeepingRunState()
    {
        var seen = Launched(true).MarkedSeen(SessionA, "on it", T0.Plus(5));
        var reopened = seen.Reopened();
        Assert.Null(reopened.AutomaticRunAt);
        Assert.Null(reopened.SeenAt);
        Assert.Null(reopened.AgentNote);
        var kept = Launched(true).KeepingRunState(seen);
        Assert.Equal(T0.Plus(5), kept.SeenAt);
        Assert.Equal("on it", kept.AgentNote);
    }

    [Fact]
    public void FieldsRoundTripAndAreCleanedOnRead()
    {
        var r = Launched(true).MarkedSeen(SessionA, "on it", T0.Plus(5)).MarkedDone(SessionA, "done", T0.Plus(9));
        var data = ReminderStore.Encode(new([r]));
        Assert.Equal(r, Assert.Single(ReminderStore.Decode(data).Reminders));
        var raw = Json.Object(Json.Parse(data));
        var one = Json.Object(Json.Array(raw["reminders"])[0]);
        one["agentNote"] = "evil\u001B[31m\u202Enote" + new string('x', 300);
        one["agentBy"] = 42;
        var read = Assert.Single(ReminderFile.FromJson(raw).Reminders);
        Assert.Null(read.AgentBy);
        Assert.Equal(Reminder.AgentNoteMax, Text.Count(Assert.IsType<string>(read.AgentNote)));
        Assert.DoesNotContain(read.AgentNote!, c => c is '\u001B' or '\u202E');
    }

    [Fact]
    public void AgentMarksDiff()
    {
        var ran = Launched(true);
        var seen = ran.MarkedSeen(SessionA, null, T0);
        var done = seen.MarkedDone(SessionA, null, T0);
        var scheduled = Sample("bbbb0001", due: Due);
        var byAgent = scheduled.Closed(ReminderStatus.Dismissed, "deploy-check", T0);
        var byUser = scheduled.Closed(ReminderStatus.Dismissed, "user", T0);
        static IEnumerable<string> Marks(Reminder[] old, Reminder[] @new, DateTimeOffset? now = null) =>
            Reminder.AgentMarks(old, @new, now ?? T0).Select(x => $"{x.Id} {x.Mark.Raw()}");
        Assert.Equal(["aaaa0001 seen"], Marks([ran], [seen]));
        Assert.Equal(["aaaa0001 done"], Marks([seen], [done]));
        Assert.Equal(["aaaa0001 done"], Marks([ran], [done]));
        Assert.Equal(["bbbb0001 dismissed"], Marks([scheduled], [byAgent]));
        Assert.Empty(Marks([scheduled], [byUser]));
        Assert.Empty(Marks([], [seen]));
        Assert.Empty(Marks([seen], [seen]));
        Assert.Empty(Marks([ran], [seen], T0.Plus(600)));
    }

    [Fact]
    public void PopupPrefsResolution()
    {
        var claude = Sample(due: Due, action: ReminderAction.Resume) with { OriginAgent = AgentKind.Claude };
        var codexRun = Sample(due: Due, action: ReminderAction.New) with { Agent = AgentKind.Codex };
        var mine = Sample(due: Due);
        var prefs = new PopupPrefs();
        foreach (var kind in RawValue.All<PopupPrefs.Kind>()) Assert.True(prefs.Shows(kind, claude));
        prefs = prefs.Set(PopupPrefs.Kind.Ran, null, false);
        Assert.False(prefs.Shows(PopupPrefs.Kind.Ran, claude));
        Assert.False(prefs.Shows(PopupPrefs.Kind.Ran, mine));
        prefs = prefs.Set(PopupPrefs.Kind.Ran, AgentKind.Codex, true);
        Assert.True(prefs.Shows(PopupPrefs.Kind.Ran, codexRun));
        Assert.False(prefs.Shows(PopupPrefs.Kind.Ran, claude));
        prefs = prefs.Set(PopupPrefs.Kind.Due, AgentKind.Claude, false);
        Assert.False(prefs.Shows(PopupPrefs.Kind.Due, claude));
        Assert.True(prefs.Shows(PopupPrefs.Kind.Due, mine));
        prefs = prefs.Set(PopupPrefs.Kind.Due, AgentKind.Claude, null);
        Assert.True(prefs.Shows(PopupPrefs.Kind.Due, claude));
        prefs = prefs.Set(PopupPrefs.Kind.Ran, null, true);
        Assert.Equal(ValueMap.Of(("codex.ran", true)), prefs.Values);
        Assert.Null(PopupPrefs.Agent(mine));
        Assert.Equal(AgentKind.Codex, PopupPrefs.Agent(codexRun));
    }

    [Fact]
    public void PopupPrefsLenientRead()
    {
        Assert.Equal(new PopupPrefs(), PopupPrefs.FromJson(null));
        Assert.Equal(new PopupPrefs(), PopupPrefs.FromJson(Json.Parse("\"junk\"")));
        Assert.Equal(ValueMap.Of(("ran", false)), PopupPrefs.FromJson(Json.Parse("""{"ran":false,"due":"no"}""")).Values);
        Assert.False(PopupPrefs.FromJson(Json.Parse("""{"ran":false}""")).All(PopupPrefs.Kind.Ran));
    }

    [Fact]
    public void MarkTiming()
    {
        Assert.False(PopupPrefs.MarkExpired(T0, T0.Plus(4.9), false));
        Assert.True(PopupPrefs.MarkExpired(T0, T0.Plus(5), false));
        Assert.False(PopupPrefs.MarkExpired(T0, T0.Plus(60), true));
    }
}
