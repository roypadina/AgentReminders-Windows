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
        folder.Write(ReminderStore.Encode(new(rows.ToValueList())), "reminders.json");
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
    public async Task DueRetriesWhenTheRecordIsFree()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var other = row with { Id = "bbbb2222", SnoozedUntil = clock.Now.Plus(180) };
        var file = Seed(folder, row, other);
        file.Mutate(data => data.Reminders = [row, other with { Notes = "Example" }]);
        var fake = new ModelFakes();
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        store.PopupPrefs = store.PopupPrefs.Set(PopupPrefs.Kind.Due, agent: null, false);
        clock.Now = clock.Now.Plus(180);
        using (Files.Lock(file.RunRecordPath!, TimeSpan.Zero))
        {
            store.Tick();
            await store.AutomaticDrain;
            Assert.Empty(fake.Launches);
            Assert.All(store.Reminders, r => Assert.Null(r.HandledAt));
            Assert.Equal(2, store.PanelDue.Count());
        }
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
        var first = new ModelFakes { Prepare = (_, _) => new TaskCompletionSource().Task };
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Equal(RunRecord.Result.Waiting, Assert.Single(file.Load().Runs.Runs).Result);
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
        int[] often = [0, 0, 0, 1, 1, 2, 3, 4, 5, 6, 6, 6, 6, 6, 7, 8, 8, 8, 9, 10, 11, 11, 11, 11, 11, 12, 13, 14, 14, 15, 15, 16, 16, 17, 18, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28];
        // Exercise the completed move/restart/return case even when the random suffix never brings it about.
        int[] regression = [0, 1, 8, 12, 15, 11];
        var (byItself, undone, movedBackAfterRestart) = (0, 0, 0);
        var (closedDuringRun, reopened, crashedAfterUndo, historyRuns) = (0, 0, 0, 0);
        var historyChanges = new int[5];
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("RUN_ONCE_SEEDS"), out var count) ? count : 200;
        var first = int.TryParse(Environment.GetEnvironmentVariable("RUN_ONCE_FIRST"), out var start) ? start : 0;
        for (var offset = 0; offset < seeds; offset++)
        {
            var seed = checked(first + offset);
            var random = new Random(seed);
            using var folder = new TestFolder();
            var clock = new Clock();
            var gate = new TaskCompletionSource<(string?, string)>();
            var ran = new HashSet<(DateTimeOffset Due, DateTimeOffset Fire)>();
            var story = new List<string>();
            var settledHistory = new HashSet<(DateTimeOffset Due, DateTimeOffset Fire)>();
            var lost = new HashSet<(DateTimeOffset Due, DateTimeOffset Fire)>();
            string? wrong = null;
            Reminder? now = null;
            var outcomes = new List<((DateTimeOffset Due, DateTimeOffset Fire) Fire, bool Interrupted)>();
            var handedOff = new Dictionary<Guid, (Reminder Row, RunRecord.Actor Actor)>();
            var settled = new Dictionary<Guid, RunRecord.Result>();
            var otherID = "bbbb2222";
            var process = 0;
            TaskCompletionSource<(string?, string)>? other = null;
            var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60) };
            var file = Seed(folder, row, Row(folder, clock, "bbbb2222") with { DueAt = clock.Now.Plus(random.Next(20, 400)) });
            Assert.False(File.Exists(file.RunRecordPath));
            var fake = new ModelFakes();
            fake.OnLaunch = async (r, request) =>
            {
                request.Confirm?.Invoke();
                var entry = Guid.Parse(request.RunID!);
                var actor = request.Automatic ? RunRecord.Actor.App : RunRecord.Actor.User;
                var record = file.Load().Runs;
                var started = record.Runs.SingleOrDefault(run => run.Id == entry);
                if (started is null || (r.Id, (DateTimeOffset?)r.DueAt, (DateTimeOffset?)r.FireAt, actor, RunRecord.Result.Started) !=
                    (started.Reminder, started.Due, started.Fire, started.By, started.Result))
                    wrong ??= $"invalid handoff for {r.Id}: {started}";
                if (!handedOff.TryAdd(entry, (r, actor))) wrong ??= $"entry {entry} started twice";
                var launchedBy = process;
                if (r.Id == otherID)
                {
                    story.Add("OTHER");
                    var answer = await (other = new()).Task;
                    if (launchedBy == process) settled[entry] = RunRecord.Result.Ran;
                    return answer;
                }
                var fire = (r.DueAt, r.FireAt);
                story.Add($"{(request.Automatic ? "RAN BY ITSELF" : "RAN")} {r.DueAt:HH:mm:ss}/{r.FireAt:HH:mm:ss} {r.Prompt}");
                if (request.Automatic) byItself++;
                if (request.Automatic && (ran.Contains(fire) || lost.Contains(fire) || settledHistory.Contains(fire)))
                    wrong ??= "twice";
                lost.Remove(fire); // the user decided
                now = r;
                var result = await gate.Task;
                if (launchedBy == process && result.Item1 is null) settled[entry] = RunRecord.Result.Ran;
                if (result.Item1 is null)
                {
                    ran.Add(fire);
                    if (launchedBy == process) outcomes.Add((fire, false));
                }
                if (r.CanRunFromHistory && result.Item1 is null)
                {
                    settledHistory.Add(fire);
                }
                now = null;
                return result;
            };
            var dueDates = new SortedSet<DateTimeOffset> { row.DueAt };
            var restarted = false;
            var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
            store.Start();
            store.PopupPrefs = store.PopupPrefs.Set(PopupPrefs.Kind.Due, agent: null, false);
            for (var step = 0; step < 40 && wrong is null; step++)
            {
                var launches = fake.Launches.Count;
                var existed = store.Reminder(row.Id) is not null;
                var replay = seed % 32 == 0 && step < regression.Length;
                var action = replay ? regression[step] : often[random.Next(often.Length)];
                story.Add(new[] { "run", "move", "prompt", "delete", "dismiss", "done", "undo", "redo", "end", "fail", "snooze", "wait", "restart", "end other", "auto", "move back", "reopen", "undo and crash", "run closed history",
                    "history app reopen", "CLI reopen during run", "history undo", "history app edit", "history CLI edit",
                    "CLI dismiss during run", "run due or snoozed history", "move during run", "CLI move during run",
                    "CLI reopen, snooze, dismiss and reopen" }[action]);
                switch (action)
                {
                    case 0: _ = Click(store.Reminder(row.Id)); break;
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
                        var diskBefore = file.Load().Reminders.FirstOrDefault(r => r.Id == row.Id);
                        var active = now;
                        if (action == 6) store.Undo(); else store.Redo();
                        undone++;
                        if (launches != fake.Launches.Count) wrong = "launched by Undo";
                        if (wrong is null && store.UndoRefusal is null && active is not null &&
                            store.Reminder(row.Id) is { Status: ReminderStatus.Scheduled, Auto: true } restored &&
                            restored.FireAt < clock.Now &&
                            restored.DueAt == active.DueAt && restored.FireAt == active.FireAt &&
                            !Store.SameAction(restored, active) &&
                            (diskBefore?.Status != ReminderStatus.Scheduled || diskBefore.FireAt != restored.FireAt ||
                                diskBefore.DueAt != restored.DueAt || !Store.SameAction(diskBefore, restored)))
                        {
                            // Let the old action fail before the tick so its in-flight state cannot hide a launch.
                            story.Add($"check overdue restore (disk {diskBefore?.Status}/{diskBefore?.Prompt}, " +
                                $"restored {restored.Status}/{restored.Prompt}/{restored.HandledAt:HH:mm:ss}, {store.UndoRefusal})");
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
                        var beforeTick = file.Load().Reminders.Where(r => r.Auto && r.NeedsHandling(clock.Now) &&
                            !store.Launching.Contains(r.Id) && !store.WaitingForTurn(r) &&
                            (r.Id == otherID || !outcomes.Any(item => item.Fire.Due == r.DueAt &&
                                (r.FireAt == r.DueAt || r.FireAt == item.Fire.Fire)) &&
                                !outcomes.LastOrDefault(item => item.Fire.Due == r.DueAt).Interrupted)).ToArray();
                        store.Tick();
                        foreach (var eligible in beforeTick)
                            if (!store.WaitingForTurn(eligible) && !fake.Launches.Skip(launches).Any(call => call.Request.Automatic &&
                                (call.Reminder.Id, call.Reminder.DueAt, call.Reminder.FireAt) == (eligible.Id, eligible.DueAt, eligible.FireAt)))
                                wrong ??= $"eligible fire was neither queued nor launched: {eligible.Id} at {eligible.FireAt:HH:mm:ss}";
                        break;
                    case 18:
                        if (store.Reminder(row.Id) is { CanRunFromHistory: true } fromHistory &&
                            Click(fromHistory, fromHistory: true) is not null)
                            historyRuns++;
                        break;
                    case 19 or 20:
                        if (now is null || store.Reminder(row.Id) is not { CanRunFromHistory: true } closedHistory) break;
                        if (action == 19 && !now.CanRunFromHistory) break;
                        var opened = action == 19 ? store.ReopenShown([closedHistory]) : Cli("reopen", row.Id);
                        if (opened && now?.CanRunFromHistory == true) historyChanges[action - 19]++;
                        break;
                    case 21:
                        if (now?.CanRunFromHistory != true) break;
                        var beforeHistoryUndo = store.Reminder(row.Id);
                        store.Undo();
                        if (launches != fake.Launches.Count) wrong = "launched by history Undo";
                        if (beforeHistoryUndo != store.Reminder(row.Id)) historyChanges[2]++;
                        break;
                    case 22 or 23 or 26 or 27:
                        if (now is null || action is 22 or 23 && !now.CanRunFromHistory ||
                            store.Reminder(row.Id)?.Status != ReminderStatus.Scheduled) break;
                        var movedTo = clock.Now.Plus(random.Next(100, 500));
                        while (dueDates.Contains(movedTo)) movedTo = movedTo.Plus(1);
                        var changed = action is 22 or 26
                            ? store.Save(row.Id, r => r with { DueAt = movedTo, Prompt = $"Example {step}" }) is null
                            : Cli("edit", row.Id, "--at", movedTo.Iso(), "--prompt", $"Example {step}");
                        if (changed && store.RefreshForNoticeAction() && store.Reminder(row.Id) is { } move)
                        {
                            if (now?.CanRunFromHistory == true) historyChanges[action is 22 or 26 ? 3 : 4]++;
                            dueDates.Add(move.DueAt);
                            story.Add($"to {move.DueAt:HH:mm:ss}");
                        }
                        break;
                    case 28:
                        if (store.Reminder(row.Id) is { Status: ReminderStatus.Done } done && done.DueAt <= clock.Now &&
                            Cli("reopen", row.Id) && Cli("snooze", row.Id, "--at", clock.Now.Plus(random.Next(60, 600)).Iso()) &&
                            Cli("dismiss", row.Id) && Cli("reopen", row.Id))
                            goto case 12;
                        break;
                    case 24:
                        if (now is not null && store.Reminder(row.Id)?.Status == ReminderStatus.Scheduled)
                        {
                            if (Cli("dismiss", row.Id) && random.Next(2) == 0)
                                Cli("reopen", row.Id);
                        }
                        break;
                    case 25:
                        if (store.Reminder(row.Id) is { } open && open.State(clock.Now) is ReminderState.Due or ReminderState.Snoozed)
                            _ = Click(open, fromHistory: true);
                        break;
                    case 17:
                        if (now is null) break;
                        var beforeUndo = store.Reminder(row.Id);
                        store.Undo();
                        if (launches != fake.Launches.Count) wrong = "launched by Undo";
                        if (store.Reminder(row.Id) != beforeUndo) crashedAfterUndo++;
                        goto case 12;
                    case 12:
                        // What ran now never gets an answer. A queued turn that a click already took out is gone.
                        if (now is { } cut)
                        {
                            lost.Add((cut.DueAt, cut.FireAt));
                            outcomes.Add(((cut.DueAt, cut.FireAt), true));
                        }
                        // Moving a reminder can queue its new fire while an older turn still waits.
                        var beforeCrash = file.Load();
                        foreach (var turn in store.QueuedTurns(row.Id))
                            if (beforeCrash.Reminders.FirstOrDefault(r => r.Id == row.Id) is { } waitingRow &&
                                beforeCrash.Runs.IsWaiting(turn.Entry, waitingRow))
                                outcomes.Add(((turn.Notice.DueAt, turn.Notice.FireAt), true));
                        store.Dispose();
                        process++;
                        (now, gate) = (null, new());
                        restarted = true;
                        store = fake.Store(new(file.Path, lockWait: TimeSpan.Zero), clock, prefs: On(), home: folder.Path);
                        store.Start();
                        break;
                }

                var record = file.Load().Runs;
                var context = $"seed {seed}, step {step + 1}: {string.Join(", ", story)}";
                Assert.NotNull(store.Reminder(otherID));
                if (existed && action != 3 && action is not (6 or 7 or 17)) Assert.NotNull(store.Reminder(row.Id));
                foreach (var id in new[] { row.Id, otherID })
                {
                    var current = store.Reminder(id);
                    var turns = store.QueuedTurns(id).ToArray();
                    foreach (var waiting in record.Runs.Where(run => run.Reminder == id && run.Result == RunRecord.Result.Waiting))
                    {
                        var queued = Assert.Single(turns, turn => turn.Entry == waiting.Id).Notice;
                        Assert.Equal((queued.DueAt, queued.FireAt, RunRecord.Actor.App), (waiting.Due!.Value, waiting.Fire!.Value, waiting.By));
                    }
                    foreach (var attempt in record.Runs.Where(run => run.Reminder == id && run.Result is RunRecord.Result.Started or RunRecord.Result.Ran))
                    {
                        Assert.True(handedOff.TryGetValue(attempt.Id, out var sent), context);
                        Assert.Equal((sent.Row.DueAt, sent.Row.FireAt, sent.Actor), (attempt.Due!.Value, attempt.Fire!.Value, attempt.By));
                    }
                    foreach (var (entry, result) in settled.Where(pair => handedOff[pair.Key].Row.Id == id))
                        if (!store.ResultPending(id))
                            Assert.Equal(result, Assert.Single(record.Runs, run => run.Id == entry).Result);
                    if (current is not { Status: ReminderStatus.Scheduled } || store.Launching.Contains(id) ||
                        store.WaitingForTurn(current)) continue;
                    if (current.Auto && current.State(clock.Now) == ReminderState.Due)
                        Assert.Contains(store.PanelDue, shown => shown.Id == id);
                    if (id != row.Id) continue;
                    var sameDue = outcomes.Where(item => item.Fire.Due == current.DueAt).ToArray();
                    var waitingHere = record.Runs.Any(run => run.Reminder == id && run.Result == RunRecord.Result.Waiting &&
                        run.Due == current.DueAt && (current.FireAt == current.DueAt || run.Fire == current.FireAt));
                    var blocked = waitingHere || (current.DueAt == current.FireAt ? sameDue.Length != 0 :
                        sameDue.Any(item => item.Fire.Fire == current.FireAt) || sameDue.LastOrDefault().Interrupted);
                    Assert.True(record.Blocks(current) == blocked,
                        $"Expected this fire to {(blocked ? "wait" : "run")}, {current.DueAt:HH:mm:ss}/{current.FireAt:HH:mm:ss}: {context}. " +
                        $"Record: {string.Join(", ", record.Runs)}. Expected outcomes: {string.Join(", ", outcomes)}");
                }
            }
            store.Dispose();
            Assert.True(wrong is null, $"{wrong}, seed {seed}: {string.Join(", ", story)}");
            if (seed % 16 == 0)
            {
                var exit = random.Next(2) == 0 ? 0 : random.Next(1, 256);
                var snooze = random.Next(60, 600);
                var left = random.Next(1, 4);
                var delay = random.Next(1, 60);
                try
                {
                    var patience = TimeSpan.FromSeconds(20);
                    await CheckHistoryRepeatBudget(new Random(seed)).WaitAsync(patience);
                    await RunOnceTests.CheckCommandReopen(exit, snooze).WaitAsync(patience);
                    await RunOnceTests.CheckPassedSlotBudget(left, delay).WaitAsync(patience);
                    switch (seed / 16 % 4)
                    {
                        case 0: await RunOnceTests.CheckRetryAfterSnoozing(snooze).WaitAsync(patience); break;
                        case 1: await RunOnceTests.CheckFailedRepeatStart(delay, random.Next(2) == 0).WaitAsync(patience); break;
                        case 2: await RunOnceTests.CheckRepeatSnoozedPastItsRun(delay).WaitAsync(patience); break;
                        case 3: await RunOnceTests.CheckUndoOfInterruptedFinalRun(60 + delay).WaitAsync(patience); break;
                    }
                }
                catch (Exception error) when (error is Xunit.Sdk.XunitException or TimeoutException)
                {
                    Assert.Fail($"seed {seed}, command exit {exit}, snooze {snooze}s, repeat left {left}, delay {delay}s: {error}");
                }
            }
            // Keep every transition in the short run. Longer runs vary the timing and the order across seeds.
            if (seed < 5 || seed % 16 == 0)
            {
                var reviewOrder = seed < 5 ? seed + 1 : random.Next(1, 6);
                await HistoryRunOrderTests.Exercise(reviewOrder, random,
                    restoreSnoozed: seed >= 5 && reviewOrder == 4 && random.Next(2) == 0);
            }

            Task<string?>? Click(Reminder? shown, bool fromHistory = false) =>
                store.Run(row.Id, shown: shown, fromHistory: fromHistory);

            bool Cli(params string[] args) =>
                CLI.Run(args, new(file.Path), folder.Env(), clock.Now, calendar: TimeZoneInfo.Utc).Status == 0;
        }
        if (seeds >= 100)
        {
            Assert.True(byItself > seeds / 6 && undone > seeds * 2 && movedBackAfterRestart > 0, $"{byItself} {undone} {movedBackAfterRestart}");
            Assert.True(historyRuns > 0);
            Assert.True(closedDuringRun > 0 && reopened > 0 && crashedAfterUndo > 0, $"{closedDuringRun} {reopened} {crashedAfterUndo}");
        }
        if (seeds >= 1000) Assert.All(historyChanges, attempts => Assert.True(attempts > 0));
    }

    private static async Task CheckHistoryRepeatBudget(Random random)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var firstRun = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes();
        fake.OnLaunch = (_, request) =>
        {
            request.Confirm?.Invoke();
            return fake.Launches.Count == 1 ? firstRun.Task : Task.FromResult<(string?, string)>((null, ""));
        };
        var r = Row(folder, clock) with { Repeating = new(new Repeat.Rule.Every(1, Repeat.Unit.D), Left: 1) };
        var file = Seed(folder, r);
        using var store = fake.Store(file, clock, home: folder.Path);
        store.Start();
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        clock.Now = clock.Now.Plus(86_400 + random.Next(1, 240));
        store.SetPreference(LaunchSettings.Key.AllowAutomaticRuns, true);
        var closed = store.Reminder(r.Id)!;
        var run = store.Run(r.Id, shown: closed, fromHistory: true);
        Assert.NotNull(run);

        switch (random.Next(3))
        {
            case 0: Assert.True(store.ReopenShown([closed])); break;
            case 1: Cli("reopen", r.Id); store.Tick(); break;
            case 2: store.Undo(); break;
        }
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder(r.Id)!.Status);
        Assert.Single(fake.Launches);
        var next = r.DueAt.Plus(86_400);
        switch (random.Next(4))
        {
            case 0:
                next = clock.Now.Plus(600);
                Assert.Null(store.Save(r.Id, row => row with { DueAt = next, Prompt = "App edit" }));
                break;
            case 1:
                next = clock.Now.Plus(600);
                Cli("edit", r.Id, "--in", "10m", "--prompt", "CLI edit");
                break;
            case 2:
                Assert.Null(store.Save(r.Id, row => row with { DueAt = clock.Now.Plus(600) }));
                store.Undo();
                break;
        }
        firstRun.SetResult((null, ""));
        Assert.Null(await run);
        var second = Assert.Single(store.Reminders);
        Assert.Equal(next, second.DueAt);
        var moved = next != r.DueAt.Plus(86_400);
        if (fake.Launches.Count == 1) Assert.Equal(moved ? 1 : 0, second.Repeating?.Left);
        else Assert.Equal(ReminderStatus.Done, second.Status);
        if (clock.Now < next) clock.Now = next.Plus(1);
        store.Tick();
        await store.AutomaticDrain;
        if (fake.Launches.Count == 1) Assert.NotNull(store.Run(second.Id, shown: store.Reminder(second.Id)));
        clock.Now = next.Plus(2 * 86_400);
        store.Tick();
        await store.AutomaticDrain;
        var expected = moved ? new[] { r.DueAt, next, next.Plus(2 * 86_400) } : new[] { r.DueAt, next };
        Assert.Equal(expected, fake.Launches.Select(call => call.Reminder.DueAt));

        void Cli(params string[] args)
        {
            var result = CLI.Run(args, new(file.Path), folder.Env(), clock.Now, calendar: TimeZoneInfo.Utc);
            Assert.True(result.Status == 0, result.Error);
        }
    }
}
