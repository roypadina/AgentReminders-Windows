namespace AgentReminders.Tests;

/// <summary>Undo and Redo start nothing, a run that started before a restart never starts again, and no turn or result is lost.</summary>
public sealed class FollowupTests
{
    private static Prefs On() => Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true));
    private static Reminder Row(TestFolder folder, Clock clock, string id = "aaaa1111") =>
        new(id, "Sample", clock.Now, clock.Now.Plus(-300), "user")
        { Auto = true, Action = ReminderAction.New, Prompt = "Check example", Cwd = folder.Path };
    private static ReminderStore Seed(TestFolder folder, params Reminder[] rows)
    {
        var file = new ReminderStore(folder["reminders.json"], lockWait: TimeSpan.Zero);
        file.Mutate(f => f.Reminders = rows.ToValueList());
        return file;
    }

    [Theory]
    [InlineData("undo-delete")]
    [InlineData("redo-new")]
    [InlineData("undo-move")]
    public async Task RestoringOverdueRequiresClick(string scenario)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60) };
        var file = scenario == "redo-new" ? Seed(folder) : Seed(folder, row);
        var fake = new ModelFakes();
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        if (scenario == "undo-delete") Assert.True(store.Delete([row.Id]));
        else if (scenario == "undo-move") Assert.Null(store.Save(row.Id, x => x with { DueAt = clock.Now.Plus(600) }));
        else { Assert.NotNull(store.Add(row)); store.Undo(); }
        clock.Now = clock.Now.Plus(100);
        store.Tick();
        Assert.Empty(fake.Launches);
        if (scenario == "redo-new") store.Redo(); else store.Undo();
        await store.AutomaticDrain;
        Assert.Empty(fake.Launches);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Empty(fake.Launches);
    }

    [Fact]
    public async Task UndoMoveAfterCompletedEarlyRun()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return gate.Task; } };
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var manual = store.Run(row.Id, shown: store.Reminder(row.Id));
        Assert.NotNull(manual);
        Assert.Null(store.Save(row.Id, x => x with { DueAt = clock.Now.Plus(600) }));
        clock.Now = clock.Now.Plus(70);
        gate.SetResult((null, ""));
        await manual;
        Assert.Single(fake.Launches);
        store.Undo();
        await store.AutomaticDrain;
        Assert.Equal(new[] { false }, fake.Launches.Select(x => x.Request.Automatic).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MixedSelectionReopenLeavesScheduledTurnAlone(bool busy)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Row(folder, clock) with { DueAt = clock.Now.Plus(-1) };
        var waiting = Row(folder, clock, "bbbb2222");
        var closed = Row(folder, clock, "cccc3333").Closed(ReminderStatus.Dismissed, "user", clock.Now);
        var file = Seed(folder, first, waiting, closed);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return gate.Task; } };
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        store.Main.SetFilter(store, MainFilter.All);
        Assert.True(store.RunningAutomatically(waiting.Id));
        Assert.True(Menus.Selection(store, [waiting.Id, closed.Id]).Single(x => x.Kind == ActionKind.Reopen).Enabled);
        using (busy ? Files.Lock(folder["reminders.lock"], TimeSpan.Zero) : null)
            Assert.Equal(!busy, store.ReopenShown([store.Reminder(waiting.Id)!, store.Reminder(closed.Id)!]));
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Contains(fake.Launches, l => l.Reminder.Id == waiting.Id);
    }

    [Theory]
    [InlineData("tick")]
    [InlineData("save")]
    [InlineData("list-denied")]
    public async Task StartedSnoozeAcrossRestart(string entry)
    {
        if (entry == "list-denied" && OperatingSystem.IsWindows()) return;
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var first = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return new TaskCompletionSource<(string?, string)>().Task; } };
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            var launch = Assert.Single(first.Launches);
            Assert.True(Files.Claim(AgentRun.StartedPath(folder["runs"], launch.Request.RunID!)));
        }
        using (var after = new ModelFakes().Store(new(file.Path), clock, prefs: On(), home: folder.Path))
        {
            after.Start();
            Assert.Contains("result", after.Failures[row.Id].Message);
            Assert.True(after.Snooze([row.Id], clock.Now.Plus(60)));
        }
        var fake = new ModelFakes();
        using var restarted = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        restarted.Start();
        Assert.Empty(fake.Launches);
        clock.Now = clock.Now.Plus(60);
        if (entry == "save") Assert.NotNull(restarted.Add(Row(folder, clock, "cccc3333") with { DueAt = clock.Now.Plus(3600) }));
        else if (!OperatingSystem.IsWindows() && entry == "list-denied")
        {
            var mode = File.GetUnixFileMode(folder["runs"]);
            File.SetUnixFileMode(folder["runs"], UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            try { restarted.Tick(); await restarted.AutomaticDrain; }
            finally { File.SetUnixFileMode(folder["runs"], mode); }
        }
        else restarted.Tick();
        await restarted.AutomaticDrain;
        restarted.Tick();
        await restarted.AutomaticDrain;
        Assert.Empty(fake.Launches);
    }

    [Fact]
    public async Task WritableLockReadOnlyParent()
    {
        if (OperatingSystem.IsWindows()) return;
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60) };
        var file = Seed(folder, row);
        var fake = new ModelFakes();
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Directory.CreateDirectory(folder["runs"]);
            var mode = File.GetUnixFileMode(folder.Path);
            File.SetUnixFileMode(folder.Path, UnixFileMode.UserRead|UnixFileMode.UserExecute);
            try
            {
                if (store.Run(row.Id, shown: store.Reminder(row.Id)) is { } manual)
                {
                    await manual;
                    Assert.True(store.ResultPending(row.Id));
                }
            }
            finally { File.SetUnixFileMode(folder.Path, mode); }
        }
        clock.Now = row.DueAt;
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Equal(new[] { true }, fake.Launches.Select(x => x.Request.Automatic).ToArray());
    }

    [Fact]
    public async Task NewsSurvivesFileBanner()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return gate.Task; } };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        store.Pause(clock.Now.Plus(120));
        Assert.Null(store.Save(row.Id, x => x with { Prompt="Changed"}));
        gate.SetResult(("Example run failure", ""));
        await store.AutomaticDrain;
        var note = store.Panels.ShowNote("Nothing Changed", "Access denied.", "reminders.json");
        store.Pause(null);
        store.Panels.ClearNote(note);
        store.Tick();
        Assert.Contains(fake.Announcements, t => t.Contains("Example run failure", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("delete")]
    [InlineData("dismiss")]
    public void RedoWithNewMark(string action)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock) with { HandledAt = clock.Now };
        var file = Seed(folder, r);
        using var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        if (action == "edit") Assert.Null(store.Save(r.Id, x => x with { Title = "Changed" }));
        else if (action == "delete") Assert.True(store.Delete([r.Id]));
        else Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        store.Undo();
        clock.Now = clock.Now.Plus(5);
        file.Mutate(f => f.Reminders = [f.Reminders[0].MarkedSeen("sample", "New mark", clock.Now)]);
        store.Redo();
        var final = Assert.Single(file.Load().Reminders);
        Assert.Equal("New mark", final.AgentNote);
        Assert.Equal(ReminderStatus.Scheduled, final.Status);
        Assert.Equal(action == "edit" ? "Changed" : r.Title, final.Title);
        Assert.Equal(action != "edit", store.UndoRefusal is not null);
    }

    [Fact]
    public async Task UndoOfAMoveBeforeTheOldTimeKeepsAnEarlyRunTheOnlyOne()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return gate.Task; } };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        var manual = store.Run(row.Id, shown: store.Reminder(row.Id));
        Assert.Null(store.Save(row.Id, x => x with { DueAt = clock.Now.Plus(600) }));
        gate.SetResult((null, ""));
        await manual!;
        store.Undo();
        clock.Now = clock.Now.Plus(90);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Single(fake.Launches);
        Assert.Equal(row.DueAt, store.Reminder(row.Id)!.DueAt);
    }

    [Fact]
    public async Task UndoOfADeletedRepeatBringsItsNewestTimeBackForAClick()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60), Repeating = new(new Repeat.Rule.Every(1, Repeat.Unit.H)) };
        var fake = new ModelFakes();
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.True(store.Delete([row.Id]));
        clock.Now = clock.Now.Plus(7300);
        store.Undo();
        await store.AutomaticDrain;
        Assert.Empty(fake.Launches);
        Assert.Equal(row.DueAt.Plus(7200), store.Reminder(row.Id)!.DueAt);
        clock.Now = clock.Now.Plus(3600); // the next one runs by itself again
        store.Tick();
        await store.AutomaticDrain;
        Assert.Single(fake.Launches);
    }

    [Fact]
    public async Task AFolderOnTheNetworkIsNeverAskedWhileTyping()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        using var store = new ModelFakes().Store(Seed(folder), clock, home: folder.Path);
        var share = OperatingSystem.IsWindows() ? @"\\sample\share\" : "/share/";
        var asked = 0;
        var model = new EditorModel(store, new(Template: Row(folder, clock) with { Cwd = share + "a", DueAt = clock.Now.Plus(60) }))
        {
            IsRemote = path => path.StartsWith(share, StringComparison.Ordinal), TypingPause = TimeSpan.FromMilliseconds(50),
            Exists = path => { Interlocked.Increment(ref asked); return path == share + "good"; },
        };
        var told = new TaskCompletionSource();
        model.FolderChecked += () => told.TrySetResult();
        foreach (var text in new[] { "b", "ba", "bad" })
        {
            model.Update(r => r with { Cwd = share + text });
            Assert.True(model.CanSave);
            Assert.Equal(0, asked);
        }
        await told.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, asked);
        Assert.Equal(Reminder.Field.Folder, Assert.Single(model.Problems).Field);
        model.Update(r => r with { Cwd = share + "worse" });
        Assert.False(model.Save()); // not answered yet: Save asks for itself
        Assert.Empty(store.Reminders);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("dismiss")]
    [InlineData("done")]
    public async Task EarlyRunClosedBeforeResult(string how)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, req) => { req.Confirm?.Invoke(); return gate.Task; } };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = store.Run(row.Id, shown: row);
        Assert.NotNull(run);
        if (how == "delete") Assert.True(store.Delete([row.Id]));
        else Assert.True(store.Close([row.Id], how == "done" ? ReminderStatus.Done : ReminderStatus.Dismissed));
        gate.SetResult((null, ""));
        await run;
        store.Undo();
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder(row.Id)?.Status);
        clock.Now = row.DueAt;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(new[] { false }, fake.Launches.Select(l => l.Request.Automatic).ToArray());
    }

    [Fact]
    public async Task UndoMoveWithOtherFireLaunching()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, req) => { req.Confirm?.Invoke(); return gate.Task; } };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Null(store.Save(row.Id, x => x with { DueAt = clock.Now.Plus(600), Prompt = "Another action" }));
        clock.Now = row.DueAt.Plus(10);
        store.Tick();
        var run = store.Run(row.Id, shown: store.Reminder(row.Id));
        Assert.NotNull(run);
        store.Undo();
        Assert.Equal(row.DueAt, store.Reminder(row.Id)?.DueAt);
        gate.SetResult((null, ""));
        await run;
        await store.AutomaticDrain;
        Assert.Equal(new[] { "Another action" }, fake.Launches.Select(l => l.Reminder.Prompt).ToArray());
    }

    [Theory]
    [InlineData("dismiss")]
    [InlineData("move")]
    [InlineData("none")]
    public async Task SnoozedInterruptionUndo(string how)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { HandledAt = clock.Now };
        var file = Seed(folder, row);
        var id = Guid.NewGuid().ToString("D");
        folder.Write(id, "runs", $"auto-reminders.json-{row.Id}-{row.DueAt.UtcTicks}-{row.FireAt.UtcTicks}.claim");
        Files.Claim(AgentRun.StartedPath(folder["runs"], id));
        var fake = new ModelFakes();
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Contains("result", store.Failures[row.Id].Message);
        Assert.True(store.Snooze([row.Id], clock.Now.Plus(120)));
        if (how == "dismiss") Assert.True(store.Close([row.Id], ReminderStatus.Dismissed));
        if (how == "move") Assert.Null(store.Save(row.Id, x => x with { DueAt = clock.Now.Plus(600) }));
        if (how != "none") store.Undo();
        Assert.Equal(row.DueAt.Plus(120), store.Reminder(row.Id)?.FireAt);
        clock.Now = clock.Now.Plus(130);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Empty(fake.Launches);
        Assert.Contains(store.PanelDue, x => x.Id == row.Id);
    }

    [Fact]
    public async Task RemoteDisappearsBeforeNewSave()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        using var store = new ModelFakes().Store(Seed(folder), clock, home: folder.Path);
        var exists = folder.Folder("share");
        var model = new EditorModel(store, new(Template: Row(folder, clock) with { Cwd = exists, DueAt = clock.Now.Plus(60) }))
        {
            IsRemote = _ => true, TypingPause = TimeSpan.FromMilliseconds(10),
            Exists = Directory.Exists,
        };
        var told = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.FolderChecked += () => told.TrySetResult();
        Assert.True(model.CanSave);
        await told.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Directory.Move(exists, folder["no-longer-available"]);
        Assert.False(model.Save());
        Assert.Empty(store.Reminders);
    }

    [Fact]
    public void RemoteReplacedBeforeSave()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        using var store = new ModelFakes().Store(Seed(folder), clock, home: folder.Path);
        var bad = OperatingSystem.IsWindows() ? @"\\sample\share\bad" : "/share/bad";
        var wrong = 0;
        var model = new EditorModel(store, new(Template: Row(folder, clock) with { Cwd = bad, DueAt = clock.Now.Plus(60) }))
        {
            IsRemote = path => path == bad, TypingPause = TimeSpan.FromSeconds(5),
            Exists = path => { if (path == bad) wrong++; return path == folder.Path; },
        };
        Assert.True(model.CanSave);
        model.Update(r => r with { Cwd = folder.Path });
        Assert.True(model.Save());
        Assert.Equal(0, wrong);
    }

    [Fact]
    public async Task DueRetriesWhenListingReturns()
    {
        if (OperatingSystem.IsWindows()) return;
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var other = row with { Id = "bbbb2222", SnoozedUntil = clock.Now.Plus(180) };
        var file = Seed(folder, row, other);
        folder.Write(Guid.NewGuid().ToString("D"), "runs", $"auto-reminders.json-{other.Id}-{other.DueAt.UtcTicks}-{other.DueAt.UtcTicks}.claim");
        var fake = new ModelFakes();
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        clock.Now = clock.Now.Plus(180);
        var mode = File.GetUnixFileMode(folder["runs"]);
        try
        {
            File.SetUnixFileMode(folder["runs"], UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            store.Tick();
            await store.AutomaticDrain;
            Assert.Empty(fake.Launches);
            Assert.All(file.Load().Reminders, r => Assert.Null(r.HandledAt));
            Assert.Equal(2, store.PanelDue.Count());
        }
        finally { File.SetUnixFileMode(folder["runs"], mode); }
        store.Tick();
        await store.AutomaticDrain;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(new[] { row.Id, other.Id }, fake.Launches.Select(x => x.Reminder.Id).ToArray());
    }

    [Theory]
    [InlineData("dismiss", false)]
    [InlineData("move", false)]
    [InlineData("dismiss", true)]
    [InlineData("none", false)]
    public async Task RestoredInterruptionThenExit(string how, bool afterDue)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { HandledAt = clock.Now };
        var file = Seed(folder, row);
        var id = Guid.NewGuid().ToString("D");
        folder.Write(id, "runs", $"auto-reminders.json-{row.Id}-{row.DueAt.UtcTicks}-{row.FireAt.UtcTicks}.claim");
        Files.Claim(AgentRun.StartedPath(folder["runs"], id));
        var fake = new ModelFakes();
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Contains("result", store.Failures[row.Id].Message);
            Assert.True(store.Snooze([row.Id], clock.Now.Plus(120)));
            if (how == "dismiss") Assert.True(store.Close([row.Id], ReminderStatus.Dismissed));
            if (how == "move") Assert.Null(store.Save(row.Id, x => x with { DueAt = clock.Now.Plus(600) }));
            if (how != "none") store.Undo();
            Assert.Equal(row.DueAt.Plus(120), store.Reminder(row.Id)?.FireAt);
            if (afterDue)
            {
                clock.Now = row.DueAt.Plus(130);
                store.Tick();
                await store.AutomaticDrain;
                Assert.Contains(store.PanelDue, x => x.Id == row.Id);
            }
            Assert.Empty(fake.Launches);
        }
        clock.Now = row.DueAt.Plus(150);
        using var restarted = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        restarted.Start();
        await restarted.AutomaticDrain;
        Assert.Empty(fake.Launches);
        Assert.Contains(restarted.PanelDue, x => x.Id == row.Id);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("started")]
    [InlineData("saved")]
    public async Task EarlyRunThenRestart(string timing)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, req) => { req.Confirm?.Invoke(); return gate.Task; } };
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            var run = store.Run(row.Id, shown: row);
            Assert.NotNull(run);
            Assert.Single(fake.Launches);
            if (timing != "started")
            {
                using (timing == "pending" ? Files.Lock(folder["reminders.lock"], TimeSpan.Zero) : null)
                {
                    gate.SetResult((null, ""));
                    await run;
                    Assert.Equal(timing == "pending", store.ResultPending(row.Id));
                }
            }
        }
        fake.OnLaunch = null;
        clock.Now = row.DueAt;
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Equal(new[]{ false }, fake.Launches.Select(l => l.Request.Automatic).ToArray());
    }

    [Theory]
    [InlineData("prompt")]
    [InlineData("close")]
    [InlineData("undo")]
    public async Task SamePromptAndTimeAfterSuccess(string edit)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, req) => { req.Confirm?.Invoke(); return gate.Task; } };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = store.Run(row.Id, shown: row);
        Assert.NotNull(run);
        Assert.Null(store.Save(row.Id, r => edit == "close"?r with { CloseWhenDone = true }:r with { Prompt = "Interim"}));
        gate.SetResult((null, ""));
        await run;
        if (edit == "undo") store.Undo();
        if (edit == "prompt") Assert.Null(store.Save(row.Id, r => r with { Prompt = row.Prompt }));
        Assert.Equal(row.Prompt, store.Reminder(row.Id)!.Prompt);
        clock.Now = row.DueAt;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(new[]{ false }, fake.Launches.Select(l => l.Request.Automatic).ToArray());
        Assert.Contains(store.PanelDue, x => x.Id == row.Id);
    }

    [Fact]
    public void RefreshDuringSaveDoesNotAskAboutDiscardedShare()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var old = folder.Folder("old-share");
        var current = folder.Folder("new-share");
        var row = Row(folder, clock) with { Cwd = old, DueAt = clock.Now.Plus(300) };
        using var store = new ModelFakes().Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        var checkedPaths = new List<string>();
        var model = new EditorModel(store, new(row.Id))
        {
            IsRemote = _ => true, TypingPause = TimeSpan.FromSeconds(10),
            Exists = path => { checkedPaths.Add(path); return Directory.Exists(path); },
        };
        void Refresh() { _ = model.VisibleProblems().ToArray(); _ = model.Buttons; }
        store.Changed += Refresh;
        Refresh();
        model.Update(r => r with { Cwd = current });
        Refresh();
        Assert.Empty(checkedPaths);
        Assert.True(model.Save());
        Assert.Equal(current, store.Reminder(row.Id)!.Cwd);
        Assert.DoesNotContain(old, checkedPaths);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoPromptWhileWaitingBehindAnotherRun(bool behind)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var main = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var blocker = Row(folder, clock, "bbbb2222") with { DueAt = clock.Now.Plus(110) };
        var first = new TaskCompletionSource<(string?, string)>();
        var queue = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (r, req) => { req.Confirm?.Invoke(); return r.Id == blocker.Id?queue.Task:first.Task; }};
        using var store = fake.Store(Seed(folder, main, blocker), clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = store.Run(main.Id, shown: main);
        Assert.NotNull(run);
        Assert.Null(store.Save(main.Id, r => r with { Prompt = "Interim"}));
        first.SetResult((null, ""));
        await run;
        if (!behind) store.Undo();
        clock.Now = blocker.DueAt;
        store.Tick();
        Assert.Contains(blocker.Id, store.Launching);
        clock.Now = main.DueAt;
        store.Tick();
        if (behind) store.Undo();
        Assert.Equal(main.Prompt, store.Reminder(main.Id)?.Prompt);
        queue.SetResult((null, ""));
        await store.AutomaticDrain;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(new[] { main.Prompt }, fake.Launches.Where(l => l.Reminder.Id == main.Id).Select(l => l.Reminder.Prompt).ToArray());
        Assert.Contains(store.PanelDue, x => x.Id == main.Id);
    }

    [Theory]
    [InlineData("undo")]
    [InlineData("undoPending")]
    [InlineData("alwaysOn")]
    public async Task UndoAutoDuringManualThenRestart(string scenario)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, req) => {
            req.Confirm?.Invoke();
            Assert.True(Files.Claim(AgentRun.StartedPath(folder["runs"], req.RunID!)));
            return gate.Task;
        }};
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            if (scenario != "alwaysOn") Assert.Null(store.Save(row.Id, r => r with { Auto = false }));
            var run = store.Run(row.Id, shown: store.Reminder(row.Id));
            Assert.NotNull(run);
            Assert.Single(fake.Launches);
            if (scenario != "alwaysOn") store.Undo();
            Assert.True(store.Reminder(row.Id)!.Auto);
            Assert.True(file.Load().Reminders[0].Auto);
            if (scenario == "undoPending")
            {
                using var held = Files.Lock(folder["reminders.lock"], TimeSpan.Zero);
                gate.SetResult((null, ""));
                await run;
                Assert.True(store.ResultPending(row.Id));
            }
        }
        fake.OnLaunch = null;
        clock.Now = row.DueAt;
        using var restarted = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        restarted.Start();
        await restarted.AutomaticDrain;
        Assert.Equal(new[]{ false }, fake.Launches.Select(l => l.Request.Automatic).ToArray());
        Assert.Contains(restarted.PanelDue, r => r.Id == row.Id);
    }

    [Fact]
    public async Task RetryAfterPreflightInterruptionUsesNewToken()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var first = new ModelFakes { OnLaunch = (_, req) => new TaskCompletionSource<(string?, string)>().Task };
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Single(first.Launches);
        }
        var fake = new ModelFakes { OnLaunch = (_, req) => {
            Files.Claim(AgentRun.StartedPath(folder["runs"], req.RunID!));
            return new TaskCompletionSource<(string?, string)>().Task;
        }};
        using (var second = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path))
        {
            second.Start();
            Assert.Contains("before this could run", second.Failures[row.Id].Message);
            Assert.NotNull(second.Run(row.Id, shown: second.Reminder(row.Id)));
            var attempt = Assert.Single(fake.Launches);
            Assert.True(File.Exists(AgentRun.StartedPath(folder["runs"], attempt.Request.RunID!)));
        }
        using var after = new ModelFakes().Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Contains("before the result was known", after.Failures[row.Id].Message);
    }

    /// <summary>Whatever happens in between: Undo and Redo launch nothing, and a planned time that had its run never runs by itself again.</summary>
    [Fact]
    public async Task NoOrderOfActionsRunsAPlannedTimeTwice()
    {
        int[] often = [0, 0, 0, 1, 1, 2, 3, 4, 5, 6, 6, 6, 6, 6, 7, 8, 8, 8, 9, 10, 11, 11, 11, 11, 11, 12, 13, 14, 14, 15, 15, 16, 16, 17];
        // Exercise the completed move/restart/return case even when the random suffix never brings it about.
        int[] regression = [0, 1, 8, 12, 15, 11];
        var (byItself, undone, movedBackAfterRestart) = (0, 0, 0);
        var (closedDuringRun, reopened, crashedAfterUndo) = (0, 0, 0);
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("RUN_ONCE_SEEDS"), out var count) ? count : 200;
        for (var seed = 0; seed < seeds; seed++)
        {
            var random = new Random(seed);
            using var folder = new TestFolder();
            var clock = new Clock();
            var gate = new TaskCompletionSource<(string?, string)>();
            var ran = new HashSet<(DateTimeOffset Due, DateTimeOffset Fire)>();
            var story = new List<string>();
            var lost = new HashSet<(DateTimeOffset Due, DateTimeOffset Fire)>();
            string? wrong = null;
            Reminder? now = null;
            TaskCompletionSource<(string?, string)>? other = null;
            var fake = new ModelFakes();
            fake.OnLaunch = async (r, request) =>
            {
                request.Confirm?.Invoke();
                if (r.Id != "aaaa1111")
                {
                    story.Add("OTHER");
                    return await (other = new()).Task;
                }
                if (request.RunID is { } id) Files.Claim(AgentRun.StartedPath(folder["runs"], id));
                var fire = (r.DueAt, r.FireAt);
                story.Add($"{(request.Automatic ? "RAN BY ITSELF" : "RAN")} {r.DueAt:HH:mm:ss}/{r.FireAt:HH:mm:ss} {r.Prompt}");
                if (request.Automatic) byItself++;
                if (request.Automatic && (ran.Contains(fire) || lost.Contains(fire))) wrong ??= "twice";
                lost.Remove(fire); // the user decided
                now = r;
                var result = await gate.Task;
                if (result.Item1 is null) ran.Add(fire);
                now = null;
                return result;
            };
            var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60) };
            var dueDates = new SortedSet<DateTimeOffset> { row.DueAt };
            var restarted = false;
            var file = Seed(folder, row, Row(folder, clock, "bbbb2222") with { DueAt = clock.Now.Plus(random.Next(20, 400)) });
            var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
            store.Start();
            for (var step = 0; step < 40 && wrong is null; step++)
            {
                var launches = fake.Launches.Count;
                var replay = seed == 0 && step < regression.Length;
                var action = replay ? regression[step] : often[random.Next(often.Length)];
                story.Add(new[] { "run", "move", "prompt", "delete", "dismiss", "done", "undo", "redo", "end", "fail", "snooze", "wait", "restart", "end other", "auto", "move back", "reopen", "undo and crash" }[action]);
                switch (action)
                {
                    case 0: _ = store.Run(row.Id, shown: store.Reminder(row.Id)); break;
                    case 1:
                        var newTime = clock.Now.Plus(random.Next(1, 200));
                        while (dueDates.Contains(newTime)) newTime = newTime.Plus(1);
                        if (store.Save(row.Id, r => r with { DueAt = newTime }) is null &&
                            store.Reminder(row.Id) is { } moved)
                        {
                            dueDates.Add(moved.DueAt);
                            story.Add($"to {moved.DueAt:HH:mm:ss}");
                        }
                        break;
                    case 15:
                        if (store.Reminder(row.Id) is not { Status: ReminderStatus.Scheduled } current) break;
                        var earlier = dueDates.Where(due => due > clock.Now && due != current.DueAt).ToArray();
                        if (earlier.Length == 0) break;
                        var back = earlier[random.Next(earlier.Length)];
                        if (store.Save(row.Id, r => r with { DueAt = back }) is null)
                        {
                            if (restarted && ran.Contains((back, back))) movedBackAfterRestart++;
                            story.Add($"to {back:HH:mm:ss}");
                        }
                        break;
                    case 2: store.Save(row.Id, r => r with { Prompt = $"Prompt {step}" }); break;
                    case 3: store.Delete([row.Id]); break;
                    case 4 or 5:
                        var closingDuringRun = now is not null;
                        if (store.Close([row.Id], action == 4 ? ReminderStatus.Dismissed : ReminderStatus.Done) && closingDuringRun)
                            closedDuringRun++;
                        break;
                    case 16:
                        if (store.Reminder(row.Id) is { Status: not ReminderStatus.Scheduled } closed && store.ReopenShown([closed]))
                            reopened++;
                        break;
                    case 6 or 7:
                        var before = store.Reminder(row.Id);
                        var active = now;
                        if (action == 6) store.Undo(); else store.Redo();
                        undone++;
                        if (launches != fake.Launches.Count) wrong = "launched by Undo";
                        if (wrong is null && active is not null &&
                            store.Reminder(row.Id) is { Status: ReminderStatus.Scheduled, Auto: true } restored &&
                            restored.FireAt < clock.Now &&
                            restored.DueAt == active.DueAt && restored.FireAt == active.FireAt &&
                            !Store.SameAction(restored, active) &&
                            (before?.Status != ReminderStatus.Scheduled || before.FireAt != restored.FireAt ||
                                before.DueAt != restored.DueAt || !Store.SameAction(before, restored)))
                        {
                            // Let the old action fail before the tick so its in-flight state cannot hide a launch.
                            story.Add("check overdue restore");
                            var activeRun = gate;
                            gate = new();
                            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            void ObserveFinish()
                            {
                                if (!store.Launching.Contains(row.Id)) finished.TrySetResult();
                            }
                            store.Changed += ObserveFinish;
                            try
                            {
                                activeRun.SetResult(("Example failure", ""));
                                ObserveFinish();
                                await finished.Task.WaitAsync(TimeSpan.FromSeconds(3));
                            }
                            finally { store.Changed -= ObserveFinish; }
                            store.Tick();
                            if (fake.Launches.Skip(launches).Any(call => call.Request.Automatic &&
                                call.Reminder.Id == row.Id && call.Reminder.FireAt == restored.FireAt &&
                                Store.SameAction(call.Reminder, restored)))
                                wrong = "launched the overdue restored action";
                        }
                        break;
                    case 8 or 9:
                        var ended = gate;
                        gate = new();
                        ended.SetResult((action == 8 ? null : "Example failure", ""));
                        for (var i = 0; i < 20; i++) await Task.Yield();
                        break;
                    case 10: store.Snooze([row.Id], clock.Now.Plus(random.Next(10, 90))); break;
                    case 14: store.Save(row.Id, r => r with { Auto = !r.Auto }); break;
                    case 13: other?.TrySetResult((null, "")); for (var i = 0; i < 20; i++) await Task.Yield(); break;
                    case 11:
                        clock.Now = (replay ? row.DueAt : clock.Now).Plus(random.Next(1, 90));
                        store.Tick();
                        break;
                    case 17:
                        if (now is null) break;
                        var beforeUndo = store.Reminder(row.Id);
                        store.Undo();
                        if (launches != fake.Launches.Count) wrong = "launched by Undo";
                        if (store.Reminder(row.Id) != beforeUndo) crashedAfterUndo++;
                        goto case 12;
                    case 12:
                        store.Dispose(); // what ran now never gets an answer, and nobody knows how far it came
                        if (now is { } cut) lost.Add((cut.DueAt, cut.FireAt));
                        (now, gate) = (null, new());
                        restarted = true;
                        store = fake.Store(new(file.Path, lockWait: TimeSpan.Zero), clock, prefs: On(), home: folder.Path);
                        store.Start();
                        break;
                }
            }
            store.Dispose();
            Assert.True(wrong is null, $"{wrong}, seed {seed}: {string.Join(", ", story)}");
        }
        Assert.True(byItself > 50 && undone > 500 && movedBackAfterRestart > 0, $"{byItself} {undone} {movedBackAfterRestart}");
        Assert.True(closedDuringRun > 0 && reopened > 0 && crashedAfterUndo > 0, $"{closedDuringRun} {reopened} {crashedAfterUndo}");
    }
}
