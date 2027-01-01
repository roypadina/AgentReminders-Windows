namespace AgentReminders.Tests;

public sealed class EditorModelTests
{
    [Fact]
    public void NewDraftQuickTimesAndFieldProblems()
    {
        var clock = new Clock();
        using var store = Fixtures.EmptyStore(clock);
        var editor = new EditorModel(store, new());
        Assert.Equal("New Reminder", editor.Heading);
        Assert.Equal(Remind.Option.Tomorrow.Date(clock.Now, store.Calendar), editor.Draft.DueAt);
        Assert.Equal(ReminderAction.Remind, editor.Draft.Action);
        Assert.False(editor.Push);
        Assert.Contains(editor.Problems, p => p.Field == Reminder.Field.Title);
        editor.Update(r => r with { Title = "  A reminder  " });
        editor.Quick(Remind.Option.Hour1);
        Assert.Equal(clock.Now.Plus(3600), editor.Draft.DueAt);
        Assert.True(editor.CanSave);
        Assert.True(editor.Save());
        Assert.Equal("A reminder", Assert.Single(store.Reminders).Title);
    }

    [Fact]
    public void UnchangedPastTimeIsEditableButMovingIntoThePastIsRefused()
    {
        var clock = new Clock();
        using var store = Fixtures.GroupStore(clock);
        var editor = new EditorModel(store, new("9a000003"));
        Assert.True(editor.CanSave);
        editor.Update(r => r with { DueAt = r.DueAt.Plus(-60) });
        Assert.False(editor.CanSave);
        Assert.Contains(editor.Problems, p => p.Field == Reminder.Field.When);
        editor.Quick(Remind.Option.Tomorrow);
        Assert.True(editor.CanSave);
    }

    [Fact]
    public void RunNowReadsSavedDraftAndBecomesDisabledWhenEdited()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var r = Fixtures.Reminders(clock.Now).First(x => x.Id == "7a3c9eb2") with { Cwd = folder.Path };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, home: folder.Path);
        var editor = new EditorModel(store, new(r.Id));
        Assert.Equal("Run Now", editor.RunButton?.Label);
        Assert.True(editor.RunButton?.Enabled);
        editor.Update(d => d with { Notes = "Unsaved changes" });
        Assert.False(editor.RunButton?.Enabled);
        Assert.Equal("Save or undo your changes first", editor.RunButton?.Tip);
        Assert.Empty(fakes.Launches);
    }

    [Fact]
    public void ChangingTargetClearsItsOldConfigAndIncompatibleFields()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var r = Fixtures.Reminders(clock.Now).First(x => x.Id == "7a3c9eb2") with { Cwd = folder.Path, ConfigDir = folder["old-config"] };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, Store.Mode.Fixture, home: folder.Path);
        var editor = new EditorModel(store, new(r.Id));
        editor.Update(d => d with { Action = ReminderAction.Command, Command = "Write-Output example", CloseWhenDone = true });
        Assert.True(editor.Save());
        var updated = store.Reminder(r.Id)!;
        Assert.Null(updated.ConfigDir);
        Assert.Null(updated.SessionID);
        Assert.Empty(updated.Prompt);
        Assert.False(updated.CloseWhenDone);
        Assert.Equal("Write-Output example", updated.Command);
    }

    [Fact]
    public void ClosedDraftIsReadOnlyAndDuplicateMovesItsTime()
    {
        var clock = new Clock();
        using var store = Fixtures.SampleStore(clock);
        var editor = new EditorModel(store, new("6f2b8da1"));
        Assert.True(editor.ReadOnly);
        Assert.Equal("Reminder", editor.Heading);
        Assert.False(editor.CanSave);
        editor.Update(r => r with { Title = "Changed" });
        Assert.Equal(editor.Original?.Title, editor.Draft.Title);
        var duplicate = new EditorModel(store, editor.Duplicate()!);
        Assert.Equal("New Reminder", duplicate.Heading);
        Assert.Equal(Remind.Option.Tomorrow.Date(clock.Now, store.Calendar), duplicate.Draft.DueAt);
        Assert.True(editor.Reopen());
        Assert.False(editor.ReadOnly);
    }

    [Fact]
    public void LateRulesAndRecentSessionsFollowTheDraft()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        using var store = fakes.Store(new(null), clock, Store.Mode.Fixture, home: folder.Path);
        var session = new ClaudeSessions.RecentSession(Fixtures.SessionA, folder.Path, "Made-up session", clock.Now.Plus(-90));
        var editor = new EditorModel(store, new(), [session]);
        editor.AddRule();
        editor.AddRule();
        Assert.Equal(new double[] { 3600, 90_000 }, editor.Draft.LateRules.Select(r => r.After));
        editor.ChangeRule(0, r => r with { Then = LateRule.Kind.Command, Text = "Write-Output sample" });
        Assert.True(editor.ShowFolder);
        Assert.Contains(editor.Problems, p => p.Field == Reminder.Field.Folder);
        editor.RemoveRule(0);
        Assert.False(editor.ShowFolder);
        editor.Update(r => r with { Action = ReminderAction.Resume });
        Assert.True(editor.ShowRecents);
        editor.PickRecent(session);
        Assert.Equal(Fixtures.SessionA, editor.Draft.SessionID);
        Assert.Equal("~", editor.Draft.Cwd);
        Assert.StartsWith("Made-up session — ~", editor.RecentTitle(session));
    }
}
