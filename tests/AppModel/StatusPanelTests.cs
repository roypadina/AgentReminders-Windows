namespace AgentReminders.Tests;

public sealed class StatusPanelTests
{
    [Fact]
    public void DuePillsKeepTheFullWordsAndTheirSymbols()
    {
        using var store = Fixtures.SampleStore(new Clock());
        var panel = new StatusPanelView().Content(store);
        Assert.Equal(3, panel.UpcomingCount);
        Assert.Collection(panel.Due,
            row => Check(row, "Was due 1d 1h ago", "bell.badge", "checkmark"),
            row => Check(row, "Was due 2h 10m ago", "bell.badge", "play.fill"),
            row => Check(row, "Launch failed", "exclamationmark.triangle", "arrow.clockwise"),
            row => Check(row, "Due now", "bell.badge", "play.fill"));

        static void Check(PanelRow row, string label, string statusSymbol, string actionSymbol)
        {
            var pill = Assert.Single(row.Row.Pills);
            Assert.Equal(label, pill.Label);
            Assert.Null(pill.Short);
            Assert.Equal(statusSymbol, row.StatusSymbol);
            Assert.Equal(actionSymbol, row.Action.Symbol);
        }
    }

    [Fact]
    public void ShowsFirstFiveUpcomingAndAnUndoLineForTenSeconds()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var r = new Reminder("abcd0001", "First", clock.Now, clock.Now, "user");
        file.Mutate(data => data.Reminders = new[] { r }
            .Concat(Enumerable.Range(2, 7).Select(i => r with { Id = $"abcd{i:0000}", DueAt = clock.Now.Plus(i * 60) })).ToValueList());
        using var store = fakes.Store(file, clock);
        store.Start();
        var panel = new StatusPanelView();
        var before = panel.Content(store);
        Assert.Equal("1 of 8 needs you", before.Header.Sentence);
        Assert.Equal(5, before.Upcoming.Count);
        Assert.Equal(2, before.MoreUpcoming);
        var row = Assert.Single(before.Due);
        Assert.Equal("Do it, then mark it done", row.Step);
        Assert.True(row.Action.Prominent);
        panel.Toggle(r.Id);
        Assert.True(Assert.Single(panel.Content(store).Due).Expanded);
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed, offerUndo: true));
        Assert.Equal("Dismissed: First", panel.Content(store).UndoLine);
        Assert.Equal(clock.Now.Plus(10), fakes.NextAt);
        clock.Now = clock.Now.Plus(10);
        fakes.NextFire?.Invoke();
        Assert.Null(panel.Content(store).UndoLine);
        Assert.Null(panel.ExpandedID);
        store.Undo();
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder(r.Id)?.Status);
    }
}
