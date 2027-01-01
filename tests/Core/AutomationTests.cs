using static AgentReminders.ReminderTestSupport;
using static AgentReminders.TestSupport;
using static AgentReminders.LateRule.Kind;
using static AgentReminders.ReminderAction;

namespace AgentReminders.Tests;

public sealed class AutomationTests
{
    [Fact]
    public void OldFilesDecodeWithTheNewDefaults()
    {
        var old = ReadReminder("""{"id":"aaaa0001","title":"t","dueAt":"2027-01-15T09:00:00Z"}""");
        Assert.Equal([""], new[] { old.Command });
        Assert.False(old.Auto);
        Assert.Empty(old.LateRules);
        Assert.Null(old.HandledAt);
        Assert.Null(old.LastRunAt);
        Assert.Null(old.ExitStatus);
    }

    [Fact]
    public void NewFieldsRoundTripAndExpiredDecodes()
    {
        using var folder = new TestFolder();
        var r = Sample(action: ReminderAction.Command, cwd: folder.Path) with
        {
            Command = "make backup", Auto = true, HandledAt = T0, LastRunAt = T0, ExitStatus = 3,
            LateRules = [new(3600, LateRule.Kind.Remind), new(86_400, LateRule.Kind.Command, "echo late")],
        };
        r = r.Closed(ReminderStatus.Expired, "rule", T0);
        var back = RoundTrip(r);
        Assert.Equal(r, back);
        Assert.Equal(ReminderState.Expired, back.State(T0));

        var decoded = ReadReminder("""{"id":"aaaa0002","title":"t","dueAt":"2027-01-15T09:00:00Z","status":"expired","lateRules":[{"after":60,"then":"remind","text":"x"}]}""");
        Assert.Equal(ReminderStatus.Expired, decoded.Status);
        Assert.Equal(new LateRule(60, LateRule.Kind.Remind), Assert.Single(decoded.LateRules));
        Assert.Equal("", decoded.LateRules[0].Text);
        Assert.Equal("", LateRule.FromJson(Json.Parse("""{"after":60,"then":"remind"}""")).Text);
    }

    [Fact]
    public void RuleSelection()
    {
        var r = Sample() with { LateRules = [new(3600, LateRule.Kind.Remind), new(86_400, Prompt, "p"), new(5 * 86_400, Expire)] };
        Assert.Null(r.LateRule(0));
        Assert.Null(r.LateRule(3599));
        Assert.Equal(LateRule.Kind.Remind, r.LateRule(3600)?.Then);
        Assert.Equal(LateRule.Kind.Remind, r.LateRule(86_399)?.Then);
        Assert.Equal(Prompt, r.LateRule(86_400)?.Then);
        Assert.Equal(Expire, r.LateRule(30 * 86_400)?.Then);
        Assert.Null((r with { LateRules = [] }).LateRule(30 * 86_400));
    }

    [Fact]
    public void Handling()
    {
        using var folder = new TestFolder();
        var r = Sample(action: ReminderAction.Command, cwd: folder.Path) with { Command = "true" };
        Assert.Equal(Reminder.Handling.Panel, r.HandlingAt(0, true));
        r = r with { Auto = true };
        Assert.Equal(Reminder.Handling.Run, r.HandlingAt(0, true));
        Assert.Equal(Reminder.Handling.Panel, r.HandlingAt(0, false));
        Assert.Equal(Reminder.Handling.Run, r.HandlingAt(3 * 86_400, true));
        r = r with { LateRules = [new(3600, LateRule.Kind.Remind), new(86_400, Run), new(5 * 86_400, Expire)] };
        Assert.Equal(Reminder.Handling.Run, r.HandlingAt(1800, true));
        Assert.Equal(Reminder.Handling.Panel, r.HandlingAt(7200, true));
        Assert.Equal(Reminder.Handling.Run, r.HandlingAt(2 * 86_400, true));
        Assert.Equal(Reminder.Handling.Expire, r.HandlingAt(5 * 86_400, false));
        var plain = Sample() with { LateRules = [new(60, LateRule.Kind.Command, "echo hi")] };
        Assert.Equal(ReminderAction.Command, plain.Applying(plain.LateRule(120)).Action);
        Assert.Equal(Reminder.Handling.Panel, plain.HandlingAt(120, true));
    }

    [Fact]
    public void EffectiveAppliesTheHandledRule()
    {
        using var folder = new TestFolder();
        var r = Sample(due: T0, action: Resume, cwd: folder.Path) with
        {
            LateRules = [new(3600, Prompt, "Late: report instead."), new(86_400, LateRule.Kind.Command, "echo late")],
        };
        Assert.Equal("Look at the dashboard.", r.Effective.Prompt);
        r = r with { HandledAt = T0.Plus(7200) };
        Assert.Equal(7200, r.Lateness);
        Assert.Equal("Late: report instead.", r.Effective.Prompt);
        Assert.Equal(Resume, r.Effective.Action);
        r = r with { HandledAt = T0.Plus(2 * 86_400) };
        Assert.Equal(["command", "echo late"], new[] { r.Effective.Action.Raw(), r.Effective.Command });
        Assert.Null(r.Effective.SessionID);
        r = r with { SnoozedUntil = T0.Plus(3 * 86_400) };
        Assert.Null(r.Lateness);
        Assert.Equal("Look at the dashboard.", r.Effective.Prompt);
    }

    [Fact]
    public void CatchUpHandlesEachMissedFireOnce()
    {
        using var folder = new TestFolder();
        Reminder Auto(string id, double due, ValueList<LateRule>? rules = null) =>
            Sample(id, due: T0.Plus(due), action: ReminderAction.Command, cwd: folder.Path) with { Command = "true", Auto = true, LateRules = rules ?? [] };
        var now = T0.Plus(3 * 86_400);
        List<Reminder> list =
        [
            Auto("aaaa0001", 0), Auto("aaaa0002", 0, [new(86_400, LateRule.Kind.Remind)]),
            Auto("aaaa0003", 0, [new(2 * 86_400, Expire)]), Sample("aaaa0004", due: T0), Auto("aaaa0005", 4 * 86_400),
        ];
        Assert.Equal(["aaaa0001"], Reminder.HandleDue(list, now, true).Runs.AsEnumerable());
        Assert.Equal([now, now, now, now, null], list.Select(x => x.HandledAt));
        Assert.Equal([ReminderState.Due, ReminderState.Due, ReminderState.Expired, ReminderState.Due, ReminderState.Upcoming], list.Select(x => x.State(now)));
        Assert.Equal("rule", list[2].ClosedBy);
        Assert.Empty(Reminder.HandleDue(list, now.Plus(30), true).Runs);
        Assert.Equal(now, list[0].HandledAt);
        List<Reminder> off = [Auto("aaaa0006", 0)];
        Assert.Empty(Reminder.HandleDue(off, T0.Plus(1), false).Runs);
        Assert.NotNull(off[0].HandledAt);
    }

    [Fact]
    public void CatchUpStartsAtMostFiveAutomaticRuns()
    {
        using var folder = new TestFolder();
        var list = Enumerable.Range(1, 8).Reverse().Select(n =>
            Sample($"bbbb000{n}", due: T0.Plus(n * 60), action: ReminderAction.Command, cwd: folder.Path) with { Command = "true", Auto = true }).ToList();
        list.Add(Sample("bbbb0009", due: T0));
        var now = T0.Plus(86_400);
        var pass = Reminder.HandleDue(list, now, true);
        Assert.Equal(["bbbb0001", "bbbb0002", "bbbb0003", "bbbb0004", "bbbb0005"], pass.Runs.AsEnumerable());
        Assert.Equal(["bbbb0006", "bbbb0007", "bbbb0008"], pass.Skipped.AsEnumerable());
        Assert.All(list, x => Assert.True(x.HandledAt == now && x.State(now) == ReminderState.Due));
        Assert.Empty(Reminder.HandleDue(list, now.Plus(30), true).Runs);
    }

    [Fact]
    public void Problems()
    {
        using var folder = new TestFolder();
        var r = Sample(action: ReminderAction.Command, cwd: folder.Path);
        Assert.Equal(Reminder.Field.Command, Assert.Single(r.Problems()).Field);
        Assert.Equal("The command is longer than 8 KB", Assert.Single((r with { Command = new string('x', Reminder.CommandMaxBytes + 1) }).Problems()).Message);
        Assert.Equal("The command contains a NUL character", Assert.Single((r with { Command = "echo a\0b" }).Problems()).Message);
        Assert.Empty((r with { Command = "echo ok" }).Problems());
        var plain = Sample();
        Assert.Equal(Reminder.Field.Auto, Assert.Single((plain with { Auto = true }).Problems()).Field);
        Assert.Equal(Reminder.Field.Late, Assert.Single((plain with { LateRules = [new(60, Prompt, "p")] }).Problems()).Field);
        Assert.Equal("Two late rules have the same time", Assert.Single((plain with { LateRules = [new(60, LateRule.Kind.Remind), new(60, Expire)] }).Problems()).Message);
        var many = Enumerable.Range(1, 11).Select(n => new LateRule(n * 60, LateRule.Kind.Remind)).ToValueList();
        Assert.Equal("At most 10 late rules", Assert.Single((plain with { LateRules = many }).Problems()).Message);
        Assert.Equal(Reminder.Field.Folder, Assert.Single((plain with { LateRules = [new(60, LateRule.Kind.Command, "echo")] }).Problems()).Field);
    }

    [Fact]
    public void RanCommandAndLogName()
    {
        using var folder = new TestFolder();
        var r = Sample(action: ReminderAction.Command, cwd: folder.Path);
        var failed = r.RanCommand(2, T0, T0.Plus(5));
        Assert.Equal(new long?[] { 2, 1 }, [failed.ExitStatus, failed.Status == ReminderStatus.Scheduled ? 1 : 0]);
        Assert.Equal(T0, failed.LastRunAt);
        Assert.Equal("aaaa0001-1800000000.log", failed.LastLogName);
        var done = r.RanCommand(0, T0, T0.Plus(5));
        Assert.Equal(ReminderStatus.Done, done.Status);
        Assert.Equal("launch", done.ClosedBy);
        Assert.Null(Reminder.LogName("../../x", T0));
    }

    [Fact]
    public void LateRuleParseAndText()
    {
        Assert.Equal(new LateRule(36 * 3600, LateRule.Kind.Remind), LateRule.Parse("1d12h", "remind"));
        Assert.Equal(new LateRule(3600, Prompt, "a=b"), LateRule.Parse("1h", "prompt=a=b"));
        Assert.Equal("command=echo hi", LateRule.Parse("90m", "command=echo hi").ThenText);
        foreach (var (duration, then) in new[] { ("1h", "later"), ("1h", "run=x"), ("1h", "prompt"), ("soon", "remind"), ("0m", "expire") })
            Assert.Throws<When.Invalid>(() => LateRule.Parse(duration, then));
        Assert.Equal("1d12h", LateRule.DurationText(36 * 3600));
        Assert.Equal("1h30m", LateRule.DurationText(90 * 60));
        Assert.Equal(5 * 86_400 + 60, When.Duration(LateRule.DurationText(5 * 86_400 + 60)));
    }
}
