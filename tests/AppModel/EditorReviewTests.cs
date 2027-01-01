namespace AgentReminders.Tests;

public sealed class EditorReviewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditorMergesOnlyChangedFieldsAgainstTheNewestRecord(bool refresh)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = new Reminder("abcd0001", "Before", clock.Now.Plus(60), clock.Now, "user")
            { Action = ReminderAction.New, Prompt = "Before", Auto = true, Cwd = folder.Path };
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [r]);
        using var store = new ModelFakes().Store(file, clock, home: folder.Path);
        var editor = new EditorModel(store, new(r.Id));
        editor.Update(x => x with { Title = "My title" });
        file.Mutate(data => data.Reminders = [r with { Title = "Other title", Prompt = "Updated prompt", Auto = false }]);
        if (refresh) store.Tick();
        Assert.True(editor.Save(), editor.Refusal);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal("My title", saved.Title);
        Assert.Equal("Updated prompt", saved.Prompt);
        Assert.False(saved.Auto);
    }

    [Fact]
    public void EditorChangingActionKeepsAConcurrentWriteToAnUntouchedField()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = new Reminder("abcd0001", "Before", clock.Now.Plus(60), clock.Now, "user")
            { Action = ReminderAction.New, Prompt = "Before", Cwd = folder.Path, CloseWhenDone = true };
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [r]);
        using var store = new ModelFakes().Store(file, clock, home: folder.Path);
        var editor = new EditorModel(store, new(r.Id));
        editor.Update(x => x with { Action = ReminderAction.Command, Command = "test" });
        file.Mutate(data => data.Reminders = [r with { Prompt = "Updated outside the editor" }]);
        Assert.True(editor.Save(), editor.Refusal);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(ReminderAction.Command, saved.Action);
        Assert.Equal("Updated outside the editor", saved.Prompt);
        Assert.False(saved.CloseWhenDone);
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("closed")]
    [InlineData("invalid merge")]
    public void EditorReportsStaleTargetOrInvalidMerge(string change)
    {
        var clock = new Clock();
        var r = new Reminder("abcd0001", "Before", clock.Now.Plus(60), clock.Now, "user");
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [r]);
        using var store = new ModelFakes().Store(file, clock);
        var editor = new EditorModel(store, new(r.Id));
        editor.Update(x => x with { Title = "My title" });
        ValueList<Reminder> latest = change switch
        {
            "deleted" => [],
            "closed" => [r.Closed(ReminderStatus.Done, "cli", clock.Now)],
            _ => [r with { Action = ReminderAction.Resume }],
        };
        file.Mutate(data => data.Reminders = latest);
        store.Tick();
        Assert.False(editor.Save());
        Assert.NotNull(editor.Refusal);
        Assert.Equal(latest, file.Load().Reminders);
    }

    [Theory]
    [InlineData("Undo")]
    [InlineData("Redo")]
    public void UndoAndRedoDropAChangeWhenTheExpectedRecordIsGone(string action)
    {
        var clock = new Clock();
        var r = new Reminder("abcd0001", "Before", clock.Now.Plus(60), clock.Now, "user");
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [r]);
        using var store = new ModelFakes().Store(file, clock);
        Assert.Null(store.Save(r with { Title = "After" }));
        if (action == "Redo") store.Undo();
        file.Mutate(data => data.Reminders = []);
        if (action == "Undo") store.Undo();
        else store.Redo();
        Assert.Empty(file.Load().Reminders);
        Assert.False(store.UndoManager.CanUndo);
        Assert.False(store.UndoManager.CanRedo);
        Assert.Contains("changed elsewhere", store.UndoRefusal);
        Assert.Null(store.UndoLine);
    }
}
