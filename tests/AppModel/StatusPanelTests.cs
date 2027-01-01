namespace AgentReminders.Tests;

public sealed class StatusPanelTests
{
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
