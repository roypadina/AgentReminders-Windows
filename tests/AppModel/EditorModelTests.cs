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
    public async Task RunNowRefusesAnUnseenDiskEditAndAllowsAReload()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(folder["reminders.json"]);
        var r = new Reminder("ab000001", "Example", clock.Now.Plus(3600), clock.Now, "user")
            { Action = ReminderAction.New, Cwd = folder.Path, Prompt = "First" };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, home: folder.Path);
        var editor = new EditorModel(store, new(r.Id));
        file.Mutate(data => data.Reminders = [data.Reminders[0] with { Prompt = "Replacement" }]);

        Assert.False(await editor.RunNow());
        Assert.True(editor.SavedChanged);
        Assert.False(editor.RunButton?.Enabled);
        Assert.Empty(fakes.Launches);
        var reloaded = new EditorModel(store, new(r.Id));
        Assert.True(await reloaded.RunNow());
        Assert.Equal("Replacement", Assert.Single(fakes.Launches).Reminder.Prompt);
    }

    [Fact]
    public async Task RunNowRequiresReloadBeforeUsingAnAppliedLatePrompt()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var r = new Reminder("ab000001", "Example", clock.Now.Plus(-3600), clock.Now.Plus(-7200), "user")
        {
            Action = ReminderAction.New, Prompt = "First", LateRules = [new(1800, LateRule.Kind.Prompt, "Late prompt")],
        };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock);
        var editor = new EditorModel(store, new(r.Id));

        Assert.Null(editor.ShownLateAction);
        Assert.False(await editor.RunNow());
        Assert.True(editor.SavedChanged);
        Assert.Empty(fakes.Launches);

        var reloaded = new EditorModel(store, new(r.Id));
        Assert.Equal("Late prompt", reloaded.ShownLateAction?.Prompt);
        Assert.True(await reloaded.RunNow());
        Assert.Equal("Late prompt", Assert.Single(fakes.Launches).Reminder.Prompt);
    }

    [Fact]
    public void ComingDueOrAnAgentsMarkIsNoChangeOfWhatTheEditorShows()
    {
        var clock = new Clock();
        var file = new ReminderStore(null);
        var r = new Reminder("ab000001", "Example", clock.Now.Plus(-60), clock.Now.Plus(-7200), "user") { Action = ReminderAction.New, Prompt = "First" };
        file.Mutate(data => data.Reminders = [r]);
        using var store = new ModelFakes().Store(file, clock);
        var editor = new EditorModel(store, new(r.Id));
        store.Change(null, list => list[0] = list[0] with { HandledAt = clock.Now, SeenAt = clock.Now, AgentBy = "agent", AgentNote = "on it" });
        Assert.False(editor.SavedChanged);
        store.Change(null, list => list[0] = list[0] with { Prompt = "Second" });
        Assert.True(editor.SavedChanged);
    }

    [Fact]
    public async Task RunNowKeepsTheDraftReadOnlyUntilItFinishes()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var gate = new TaskCompletionSource<(string?, string)>();
        fakes.OnLaunch = (_, _) => gate.Task;
        var r = new Reminder("ab000001", "Example", clock.Now.Plus(3600), clock.Now, "user")
            { Action = ReminderAction.New, Prompt = "First" };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock);
        var editor = new EditorModel(store, new(r.Id));

        var run = editor.RunNow();
        Assert.True(editor.Running);
        Assert.False(editor.CanSave);
        editor.Update(d => d with { Title = "Typed during run" });
        Assert.False(editor.Dirty);
        gate.SetResult((null, ""));
        Assert.True(await run);
        Assert.False(editor.Running);
    }

    [Fact]
    public async Task CopyForAgentReportsClipboardFailureWithoutConfirming()
    {
        using var store = Fixtures.SampleStore(new Clock());
        var editor = new EditorModel(store, new("7a3c9eb2"));
        Assert.False(await editor.CopyForAgent());
        Assert.Equal(Store.ClipboardBusy, editor.Refusal);
        Assert.DoesNotContain(editor.Buttons, b => b.Label == "Copied");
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

    [Theory]
    [InlineData("New", "Prompt")]
    [InlineData("Resume", "Session")]
    [InlineData("Command", "Command")]
    public void NewEditorShowsOnlyTouchedFieldsBeforeSave(string action, string requiredField)
    {
        var required = Enum.Parse<Reminder.Field>(requiredField);
        using var store = Fixtures.EmptyStore(new Clock());
        var model = new EditorModel(store, new());
        Assert.Empty(model.VisibleProblems());
        Assert.False(model.CanSave);
        model.Touch(Reminder.Field.Title);
        Assert.Equal(Reminder.Field.Title, Assert.Single(model.VisibleProblems()).Field);
        model.Update(r => r with { Title = "Example", Action = Enum.Parse<ReminderAction>(action) });
        Assert.Empty(model.VisibleProblems());
        Assert.False(model.CanSave);
        model.Touch(required);
        Assert.Equal(required, Assert.Single(model.VisibleProblems()).Field);
        Assert.False(model.Save());
        Assert.Contains(model.VisibleProblems(), p => p.Field == Reminder.Field.Folder);
    }

    [Fact]
    public void ExistingEditorsShowSavedProblemsBeforeTheFieldIsTouched()
    {
        var clock = new Clock();
        using var store = Fixtures.EmptyStore(clock);
        var row = new Reminder("abcd0001", "Example", clock.Now.Plus(60), clock.Now, "user") { Action = ReminderAction.New };
        store.File.Mutate(data => data.Reminders = [row]);
        store.Tick();
        var model = new EditorModel(store, new(row.Id));
        Assert.Contains(model.VisibleProblems(), p => p.Field == Reminder.Field.Prompt);
        Assert.False(model.CanSave);
    }

}
