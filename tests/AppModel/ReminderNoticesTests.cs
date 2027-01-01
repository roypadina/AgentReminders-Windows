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
        store.Panels.Shown([firstNotice]);
        Assert.Equal(1, fakes.Sounds);
        clock.Now = now.Plus(3);
        store.Tick();
        store.Panels.Shown(store.Panels.View.Rows.Select(row => row.Item.ID));
        Assert.Equal(1, fakes.Sounds);
        store.Pause(now.Plus(6));
        clock.Now = now.Plus(7);
        store.Tick();
        Assert.Equal(1, fakes.Sounds);
        Assert.True(store.Snooze([first.Id], now.Plus(70), EndedBy.Phone));
        Assert.Contains((firstNotice, EndedBy.Phone, Why.Snoozed), fakes.Ends);
        clock.Now = now.Plus(70);
        store.Tick();
        store.Panels.Shown([firstNotice]);
        Assert.Equal(2, fakes.Sounds);
        Assert.Contains(store.Panels.View.Rows, row => row.Item.ID == firstNotice);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWaitingSoundBelongsToItsOwnOccurrence(bool dismissBeforeDelivery)
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var first = new Reminder("aaaa0001", "First", clock.Now, clock.Now, "user");
        var second = first with { Id = "aaaa0002", Title = "Second", DueAt = clock.Now.Plus(6) };
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [first, second]);
        using var store = fakes.Store(file, clock);
        store.Start();
        var firstId = store.Panels.View.Item!.ID;
        store.Panels.Shown([firstId]);
        store.Panels.Hold(true, false, false);
        clock.Now = second.DueAt;
        store.Tick();

        Assert.Equal(firstId, store.Panels.View.Item?.ID);
        store.Panels.Shown([firstId]);
        Assert.Equal(1, fakes.Sounds);
        Assert.DoesNotContain("Reminder due: Second", fakes.Announcements);
        if (dismissBeforeDelivery) Assert.True(store.Close([second.Id], ReminderStatus.Dismissed));
        store.Panels.Hold(false, false, false);
        var view = store.Panels.View;
        store.Panels.Shown([view.Item!.ID, .. view.Rows.Select(row => row.Item.ID)]);
        Assert.Equal(dismissBeforeDelivery ? 1 : 2, fakes.Sounds);
    }

    [Fact]
    public void AMarkOutsideTheDeliveredRowsKeepsItsFreshnessDeadline()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var first = new Reminder("aaaa0001", "First", clock.Now, clock.Now, "user");
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = Enumerable.Range(1, 6)
            .Select(i => first with { Id = $"aaaa000{i}" }).ToValueList());
        using var store = fakes.Store(file, clock);
        store.Start();
        file.Mutate(data => data.Reminders = [.. data.Reminders.Take(5),
            data.Reminders[5].MarkedSeen("made-up-agent", "Reading it", clock.Now)]);
        store.Tick();

        var mark = MarkIn(store.Panels.View);
        var drawn = store.Panels.View.Rows.Take(5).Select(row => row.Item.ID).ToArray();
        Assert.DoesNotContain(mark.ID, drawn);
        store.Panels.Shown(drawn);
        clock.Now = clock.Now.Plus(PopupPrefs.MarkSeconds);
        store.Tick();
        Assert.Equal(mark.ID, MarkIn(store.Panels.View).ID);
        Assert.DoesNotContain("Agent on it: First", fakes.Announcements);
        store.Panels.Shown([mark.ID]);
        Assert.Equal(clock.Now.Plus(PopupPrefs.MarkSeconds), fakes.NextAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACardTurnsIntoAMarkAndExpiresWhenThePointerOrDragLetsGo(bool dragging)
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
        store.Panels.Shown([mark.ID]);
        store.Panels.Hold(!dragging, false, dragging);
        clock.Now = clock.Now.Plus(5);
        store.Tick();
        Assert.Equal(mark.ID, store.Panels.View.Item?.ID);
        store.Panels.Hold(false, false, false);
        Assert.True(store.Panels.IsEmpty);
        Assert.Equal((mark.ID, EndedBy.App, Why.TimedOut), fakes.Ends[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADelayedMarkGetsFiveSecondsFromItsFirstVisibleDelivery(bool grouped)
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        using var store = WithWaitingMark(fakes, clock, grouped);
        var mark = MarkIn(store.Panels.View);
        var start = clock.Now;

        clock.Now = start.Plus(10);
        store.Tick();
        Assert.Equal(mark, MarkIn(store.Panels.View));
        // The window can become visible between store ticks.
        clock.Now = start.Plus(20);
        Assert.DoesNotContain("Agent on it: First", fakes.Announcements);
        var view = store.Panels.View;
        Guid[] visible = [view.Item!.ID, .. view.Rows.Select(row => row.Item.ID)];
        store.Panels.Shown(visible);
        Assert.Equal(start.Plus(20 + PopupPrefs.MarkSeconds), fakes.NextAt);
        Assert.Contains("Agent on it: First", fakes.Announcements);

        clock.Now = start.Plus(20 + PopupPrefs.MarkSeconds - 1);
        store.Tick();
        store.Panels.Shown(visible); // Redraw and re-show must not start the clock again.
        Assert.Equal(mark.ID, MarkIn(store.Panels.View).ID);
        Assert.Equal(start.Plus(20 + PopupPrefs.MarkSeconds), fakes.NextAt);
        Assert.Single(fakes.Announcements, s => s == "Agent on it: First");

        clock.Now = start.Plus(20 + PopupPrefs.MarkSeconds);
        Assert.NotNull(fakes.NextFire);
        fakes.NextFire();
        Assert.Contains((mark.ID, EndedBy.App, Why.TimedOut), fakes.Ends);
        Assert.Equal(grouped ? NoticeKind.Reminder : (NoticeKind?)null, store.Panels.View.Item?.Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnUndeliveredMarkExpiresAtItsFreshnessDeadline(bool visibilityWinsTheDispatcherTurn)
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var markedAt = clock.Now.Plus(-20);
        using var store = WithWaitingMark(fakes, clock, grouped: false, markedAt: markedAt);
        var mark = MarkIn(store.Panels.View);
        var deadline = markedAt.Plus(Reminder.AgentMarkFreshSeconds);
        Assert.Equal(deadline, fakes.NextAt);

        clock.Now = deadline.Plus(-1);
        store.Tick();
        Assert.Equal(mark.ID, store.Panels.View.Item?.ID);
        Assert.Equal(deadline, fakes.NextAt);

        clock.Now = deadline;
        Assert.NotNull(fakes.NextFire);
        if (visibilityWinsTheDispatcherTurn) store.Panels.Shown([mark.ID]);
        else fakes.NextFire();
        Assert.True(store.Panels.IsEmpty);
        Assert.Equal((mark.ID, EndedBy.App, Why.TimedOut), fakes.Ends[^1]);
        Assert.DoesNotContain("Agent on it: First", fakes.Announcements);
    }

    private static AlertItem MarkIn(PopupView view) => view.Item is { Kind: NoticeKind.Mark } item
        ? item : Assert.Single(view.Rows, row => row.Item.Kind == NoticeKind.Mark).Item;

    private static Store WithWaitingMark(ModelFakes fakes, Clock clock, bool grouped, DateTimeOffset? markedAt = null)
    {
        var file = new ReminderStore(null);
        var first = new Reminder("aaaa0001", "First", markedAt ?? clock.Now, clock.Now, "user");
        file.Mutate(data => data.Reminders = grouped ? [first, first with { Id = "aaaa0002", Title = "Second" }] : [first]);
        var store = fakes.Store(file, clock);
        store.Start();
        file.Mutate(data => data.Reminders = [data.Reminders[0].MarkedSeen("sample-agent", "Reading it", markedAt ?? clock.Now),
            .. data.Reminders.Skip(1)]);
        store.Tick();
        return store;
    }

    [Fact]
    public void ACountedOverflowReminderChimesWhenItsGroupIsShown()
    {
        var clock = new Clock();
        var rows = Enumerable.Range(1, 6).Select(i => new Reminder(i.ToString("x8"), $"Reminder {i}",
            i == 6 ? clock.Now.Plus(60) : clock.Now, clock.Now, "user")).ToArray();
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = rows.ToValueList());
        var fakes = new ModelFakes();
        using var store = fakes.Store(file, clock);
        store.Start();
        var visible = store.Panels.View.Rows.Select(r => r.Item.ID).ToArray();
        Assert.Equal(5, visible.Length);
        store.Panels.Shown(visible);
        Assert.Equal(1, fakes.Sounds);

        clock.Now = rows[^1].DueAt;
        store.Tick();
        Assert.Equal(6, store.Panels.View.Rows.Count);
        var counted = store.Panels.View.Rows.Select(r => r.Item.ID).Except(visible).ToArray();
        Assert.Single(counted);
        store.Panels.Shown(visible);
        Assert.Equal(1, fakes.Sounds);
        store.Panels.Shown(visible, counted);
        Assert.Equal(2, fakes.Sounds);
        store.Panels.Shown(visible, counted);
        Assert.Equal(2, fakes.Sounds);
    }

}
