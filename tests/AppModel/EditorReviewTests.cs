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

    [Theory]
    [InlineData("command", "auto", false)]
    [InlineData("title", "auto", true)]
    [InlineData("rule", "auto", false)]
    [InlineData("rule", "rule", false)]
    [InlineData("command", "rule", true)]
    [InlineData("auto", "rule", false)]
    [InlineData("auto", "notes", false)]
    public void WhatNobodySawIsNotSaved(string mine, string theirs, bool saved)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = new Reminder("abcd0001", "Before", clock.Now.Plus(600), clock.Now, "user")
            { Action = ReminderAction.Command, Command = "old", Cwd = folder.Path };
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [r]);
        using var store = new ModelFakes().Store(file, clock, home: folder.Path);
        var editor = new EditorModel(store, new(r.Id));
        if (mine == "rule") editor.AddRule();
        else editor.Update(x => mine switch { "command" => x with { Command = "new" }, "auto" => x with { Auto = true }, _ => x with { Title = "My title" } });
        var changed = theirs switch
        {
            "auto" => r with { Auto = true },
            "notes" => r with { Notes = "Theirs" },
            _ => r with { LateRules = [new LateRule(7200, LateRule.Kind.Expire)] },
        };
        file.Mutate(data => data.Reminders = [changed]);
        Assert.Equal(saved, editor.Save());
        var now = Assert.Single(file.Load().Reminders);
        if (saved)
        {
            Assert.Equal(mine == "command" ? "new" : "old", now.Command);
            Assert.Equal((changed.Auto, changed.LateRules), (now.Auto, now.LateRules));
            return;
        }
        Assert.Equal(changed, now);
        Assert.Equal(EditorModel.ReloadMessage, editor.Refusal);
        Assert.True(editor.CanReload);
    }

    [Fact]
    public void ACommandOfTwoLinesFromATextBoxIsSavedWithPlainLineEnds()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = new Reminder("abcd0001", "Before", clock.Now.Plus(600), clock.Now, "user")
            { Action = ReminderAction.Command, Command = "old", Cwd = folder.Path, LateRules = [new LateRule(3600, LateRule.Kind.Command, "late")] };
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [r]);
        using var store = new ModelFakes().Store(file, clock, home: folder.Path);
        var editor = new EditorModel(store, new(r.Id));
        editor.Update(x => x with { Command = "one\r\ntwo" });
        editor.ChangeRule(0, rule => new LateRule(rule.After, rule.Then, "three\r\nfour"));
        Assert.True(editor.Save(), editor.Refusal);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(("one\ntwo", "three\nfour"), (saved.Command, saved.LateRules[0].Text));

        editor = new EditorModel(store, new(r.Id));
        editor.Update(x => x with { Command = "one\rtwo" });
        Assert.False(editor.Save());
    }

    [Fact]
    public async Task ExitAsksOnlyWhenSomethingWouldBeLost()
    {
        var clock = new Clock();
        var r = new Reminder("abcd0001", "Nightly copy", clock.Now.Plus(600), clock.Now, "user")
            { Action = ReminderAction.New, Prompt = "Go" };
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [r]);
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(string?, string)>();
        fakes.OnLaunch = (_, _) => release.Task;
        using var store = fakes.Store(file, clock);
        store.Start();
        Assert.Null(store.QuitWarning(unsavedEditor: false));
        Assert.Equal("Quit Without Saving?", store.QuitWarning(unsavedEditor: true)?.Title);
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(r.Id));
        Assert.Contains("“Nightly copy”", store.QuitWarning(unsavedEditor: false)?.Text);
        Assert.EndsWith("not saved.", store.QuitWarning(unsavedEditor: true)?.Text);
        release.SetResult((null, ""));
        await run;
        Assert.Null(store.QuitWarning(unsavedEditor: false));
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

    [Theory]
    [InlineData("tray")]
    [InlineData("editor")]
    [InlineData("selection")]
    public async Task RunRefusesUnseenNotes(string source)
    {
        var clock = new Clock();
        using var folder = new TestFolder();
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now, clock.Now, "user")
        { Action = ReminderAction.New, Auto = false, Prompt = "Original prompt", Cwd = folder.Path };
        var file = new ReminderStore(folder["reminders.json"], lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [row]);
        var fakes = new ModelFakes();
        using var store = fakes.Store(file, clock);
        store.Start();
        var shown = store.Reminder(row.Id)!;
        var model = new EditorModel(store, new(row.Id));
        file.Mutate(data => data.Reminders = [shown with { Notes = "Unseen notes" }]);
        var ran = source switch
        {
            "editor" => await model.RunNow(),
            "tray" => await store.Panels.InvokeTray(shown, new("Run Now", ActionKind.Run)),
            _ => store.Run(row.Id) is { } run && await run is null,
        };
        Assert.False(ran);
        Assert.Empty(fakes.Launches);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReopenShowsTheSavedReminderAndKeepsTypedChanges(bool draftDirty)
    {
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Before", clock.Now.Plus(300), clock.Now, "user");
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [row]);
        using var store = new ModelFakes().Store(file, clock, Store.Mode.Fixture);
        if (!draftDirty) Assert.True(store.Close([row.Id], ReminderStatus.Done));
        var model = new EditorModel(store, new(row.Id));
        if (draftDirty)
        {
            model.Update(r => r with { Title = "Typed title" });
            Assert.True(store.Close([row.Id], ReminderStatus.Done));
        }
        file.Mutate(data => data.Reminders = [store.Reminder(row.Id)! with { Notes = "Saved elsewhere" }]);

        Assert.True(model.Reopen());
        Assert.False(model.ReadOnly);
        Assert.Equal(ReminderStatus.Scheduled, model.Original?.Status);
        if (!draftDirty)
        {
            Assert.Equal(model.Original, model.Draft);
            Assert.False(model.SavedChanged);
            Assert.False(model.Dirty);
        }
        else
        {
            Assert.Equal("Typed title", model.Draft.Title);
            Assert.True(model.Dirty);
            Assert.True(model.Save());
            Assert.Equal("Typed title", store.Reminder(row.Id)?.Title);
            Assert.Equal("Saved elsewhere", store.Reminder(row.Id)?.Notes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReopeningADueAutomaticReminderWaitsForAClick(bool repeats)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Example", clock.Now.Plus(-120), clock.Now, "user")
        {
            Status = ReminderStatus.Dismissed, ClosedAt = clock.Now, Auto = true,
            Action = ReminderAction.New, Prompt = "Read the note.", Cwd = folder.Path,
            Repeating = repeats ? new(new Repeat.Rule.Cron(new Cron("* * * * *"))) : null,
        };
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [row]);
        var fakes = new ModelFakes();
        using var store = fakes.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)));
        store.Start();
        var model = new EditorModel(store, new(row.Id));
        Assert.True(model.Reopen());
        store.Tick();
        Assert.Equal(ReminderStatus.Scheduled, model.Original?.Status);
        if (repeats) Assert.True(model.Original!.DueAt > row.DueAt);
        Assert.Empty(fakes.Launches);
    }
}
