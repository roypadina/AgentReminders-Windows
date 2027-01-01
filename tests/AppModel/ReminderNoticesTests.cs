namespace AgentReminders.Tests;

public sealed class ReminderNoticesTests
{
    [Theory]
    [InlineData("1a2b3c4d", 0, "4b6ebba7-7bc6-8ba7-b7e2-2adad302068c")]
    [InlineData("aaaa0001", 1798790400, "dd774182-c53d-8fd1-97aa-d2a1e825ec7c")]
    [InlineData("雪", -1.75, "37e0e5d3-f7fb-8597-825a-5e3043b38970")]
    public void MatchesSwiftRule(string id, double seconds, string expected)
    {
        var r = new Reminder(id, "Made up", Dates.FromUnix(seconds), DateTimeOffset.UnixEpoch, "user");
        Assert.Equal(Guid.Parse(expected), ReminderNotices.Id(r));
        Assert.Equal(ReminderNotices.Id(r), ReminderNotices.Id(r with { SnoozedUntil = r.DueAt.Plus(3600) }));
        Assert.NotEqual(ReminderNotices.Id(r), ReminderNotices.Id(r with { DueAt = r.DueAt.Plus(3600) }));
    }

    [Fact]
    public void SoundIsOncePerFireAndAtMostOnceInFiveSeconds()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var now = clock.Now;
        var first = new Reminder("aaaa0001", "First", now, now, "user");
        var second = first with { Id = "aaaa0002", DueAt = now.Plus(3) };
        file.Mutate(data => data.Reminders = [first, second]);
        using var store = fakes.Store(file, clock);
        store.Start();
        var firstNotice = store.Panels.View.Item!.ID;
        Assert.Equal(1, fakes.Sounds);
        clock.Now = now.Plus(3);
        store.Tick();
        Assert.Equal(1, fakes.Sounds);
        store.Pause(now.Plus(6));
        clock.Now = now.Plus(7);
        store.Tick();
        Assert.Equal(1, fakes.Sounds);
        Assert.True(store.Snooze([first.Id], now.Plus(70), EndedBy.Phone));
        Assert.Contains((firstNotice, EndedBy.Phone, Why.Snoozed), fakes.Ends);
        clock.Now = now.Plus(70);
        store.Tick();
        Assert.Equal(2, fakes.Sounds);
        Assert.Contains(store.Panels.View.Rows, row => row.Item.ID == firstNotice);
    }

    [Fact]
    public void ACardTurnsIntoAMarkAndExpiresAfterLeavingThePointer()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var first = new Reminder("aaaa0001", "First", clock.Now, clock.Now, "user");
        file.Mutate(data => data.Reminders = [first]);
        using var store = fakes.Store(file, clock);
        store.PopupPrefs = store.PopupPrefs.Set(PopupPrefs.Kind.Marks, null, false);
        store.Start();
        var opened = store.Panels.View.Item!;
        file.Mutate(data => data.Reminders = [data.Reminders[0].MarkedSeen("made-up-agent", "Reading it", clock.Now)]);
        store.Tick();
        var mark = store.Panels.View.Item!;
        Assert.Equal(NoticeKind.Mark, mark.Kind);
        Assert.Equal(opened.ID, mark.ID);
        Assert.Equal("Agent on it", store.Panels.View.Content?.State);
        store.Panels.Hold(true, false, false);
        clock.Now = clock.Now.Plus(5);
        store.Tick();
        Assert.Equal(mark.ID, store.Panels.View.Item?.ID);
        store.Panels.Hold(false, false, false);
        Assert.True(store.Panels.IsEmpty);
        Assert.Equal((mark.ID, EndedBy.App, Why.TimedOut), fakes.Ends[^1]);
    }
}
