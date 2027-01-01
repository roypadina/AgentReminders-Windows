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
            File.SetUnixFileMode(folder["runs"], UnixFileMode.UserWrite|UnixFileMode.UserExecute);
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
}
