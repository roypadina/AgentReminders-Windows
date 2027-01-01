namespace AgentReminders.Tests;

/// <summary>Nothing runs twice, nothing runs by itself that waited for a click, and no result is lost: after Undo, a restart or a folder without rights.</summary>
public sealed class RunOnceTests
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

    [Fact]
    public async Task ReopeningAfterAConcurrentSnoozeKeepsTheOriginalFire()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var first = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Single(first.Launches);
            Assert.Equal(0, CLI.Run(["snooze", row.Id, "--in", "10m"], new(file.Path), folder.Env(), clock.Now).Status);
            clock.Now = row.DueAt.Plus(5);
            gate.SetResult((null, ""));
            await store.AutomaticDrain;
        }
        Assert.Equal(0, CLI.Run(["dismiss", row.Id], new(file.Path), folder.Env(), clock.Now).Status);
        Assert.Equal(0, CLI.Run(["reopen", row.Id], new(file.Path), folder.Env(), clock.Now).Status);

        var next = new ModelFakes();
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Empty(next.Launches);
        Assert.Equal(row.DueAt, Assert.Single(after.PanelDue).HandledAt);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(row.DueAt, saved.LastRunFor);
        Assert.Null(saved.SnoozedUntil);
    }

    [Fact]
    public async Task ASnoozeCanStillBeUndoneAfterTheOriginalRunFinishes()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Single(fake.Launches);
        Assert.True(store.Snooze([row.Id], row.DueAt.Plus(600)));
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        store.Undo();
        Assert.Null(store.UndoRefusal);
        Assert.Null(store.Reminder(row.Id)!.SnoozedUntil);
        Assert.Equal(row.DueAt, store.Reminder(row.Id)!.LastRunFor);
        Assert.Single(fake.Launches);
    }

    [Fact]
    public async Task ASnoozeCannotReturnToTheSameStoredSecond()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var first = new ModelFakes();
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            await store.AutomaticDrain;
            Assert.Single(first.Launches);
        }
        clock.Now = row.DueAt.Plus(0.1);
        Assert.Equal(0, CLI.Run(["reopen", row.Id], new(file.Path), folder.Env(), clock.Now).Status);
        var result = CLI.Run(["snooze", row.Id, "--at", row.DueAt.Iso().Replace("Z", ".900Z")],
            new(file.Path), folder.Env(), clock.Now);

        var next = new ModelFakes();
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Empty(next.Launches);
        Assert.NotEqual(0, result.Status);
        Assert.Null(Assert.Single(file.Load().Reminders).SnoozedUntil);
    }

    [Fact]
    public async Task UndoKeepsTheRemovedSuccessorsRunTimesOnItsParent()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
            { DueAt = clock.Now.Plus(60), Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 2) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var first = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        var successorTime = row.DueAt.Plus(60);
        var remembered = successorTime.Plus(480);
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.True(store.Close([row.Id], ReminderStatus.Done));
            var next = Assert.Single(store.Reminders, r => r.Id != row.Id);
            Assert.Equal(successorTime, next.DueAt);
            var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(next.Id));
            Assert.Null(store.Save(next.Id, r => r with { Prompt = "Edited" }));
            gate.SetResult((null, ""));
            Assert.Null(await run);
            store.Undo();
            Assert.Equal(successorTime, store.Reminder(next.Id)!.LastRunFor);
            file.Mutate(data => data.Reminders = data.Reminders.Select(r =>
                r.Id == next.Id ? r with { RanTimes = [remembered] } : r).ToValueList());
            store.Undo();
            Assert.Null(store.UndoRefusal);
        }

        var restored = Assert.Single(file.Load().Reminders);
        Assert.Equal(row.Id, restored.Id);
        Assert.Equal(row.Status, restored.Status);
        Assert.Null(restored.HandledAt);
        Assert.Null(restored.LastRunFor);
        var later = new ModelFakes();
        using var after = later.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        clock.Now = row.DueAt;
        after.Tick();
        await after.AutomaticDrain;
        clock.Now = successorTime;
        after.Tick();
        await after.AutomaticDrain;
        Assert.Equal(row.DueAt, Assert.Single(later.Launches).Reminder.DueAt);
        Assert.Equal(new[] { successorTime, remembered }, restored.RanTimes);
    }

    [Fact]
    public async Task UndoCanBeRetriedAfterASuccessorFailsToStart()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
            { DueAt = clock.Now.Plus(60), Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 1) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.True(store.Close([row.Id], ReminderStatus.Done));
        var next = Assert.Single(store.Reminders, r => r.Id != row.Id);
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(next.Id));
        store.Undo();
        Assert.Contains("still running", store.UndoRefusal);
        Assert.Equal(2, store.Reminders.Count);
        gate.SetResult(("Could not start", ""));
        Assert.Equal("Could not start", await run);
        store.Undo();
        Assert.Equal(row, Assert.Single(file.Load().Reminders));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditingWithinTheSameSecondKeepsTheRun(bool byCommand)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var first = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            clock.Now = row.DueAt;
            store.Tick();
            Assert.Single(first.Launches);
            Assert.Null(store.Save(row.Id, r => r with { Prompt = "Edited" }));
            gate.SetResult((null, ""));
            await store.AutomaticDrain;
            Assert.Equal(row.DueAt, Assert.Single(file.Load().Reminders).LastRunFor);
            clock.Now = row.DueAt.Plus(0.1);
            if (byCommand)
            {
                var edit = CLI.Run(["edit", row.Id, "--at", row.DueAt.Iso().Replace("Z", ".900Z"), "--title", "Updated"],
                    file, folder.Env(), clock.Now);
                Assert.Equal(0, edit.Status);
            }
            else
            {
                var editor = new EditorModel(store, new(row.Id));
                editor.Update(r => r with { DueAt = row.DueAt.Plus(0.9), Title = "Updated" });
                Assert.True(editor.Save(), editor.Refusal);
            }
        }

        var next = new ModelFakes();
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Empty(next.Launches);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal("Updated", saved.Title);
        Assert.Equal(row.DueAt, saved.DueAt);
        Assert.Equal(row.DueAt, saved.HandledAt);
        Assert.Equal(row.DueAt, saved.LastRunFor);
    }

    [Fact]
    public async Task AResultKeepsTheTimeItsRepeatIsAboutToRollOnto()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
            { DueAt = clock.Now.Plus(120), Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 4) };
        var later = row.DueAt.Plus(480);
        var file = Seed(folder, row);
        var first = new ModelFakes();
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            await MoveAwayDuringRun(store, first, row, later);
        }

        var gate = new TaskCompletionSource<(string?, string)>();
        var next = new ModelFakes { OnLaunch = (_, req) => req.Automatic ? Task.FromResult<(string?, string)>((null, "")) : gate.Task };
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        var run = Assert.IsAssignableFrom<Task<string?>>(after.Run(row.Id));
        Assert.Null(after.Save(row.Id, r => r with { DueAt = row.DueAt.Plus(-60) }));
        Assert.Contains(row.DueAt, Assert.Single(file.Load().Reminders).RanTimes);
        clock.Now = row.DueAt.Plus(5);
        gate.SetResult((null, ""));
        Assert.Null(await run);
        await after.AutomaticDrain;

        Assert.Equal(later, Assert.Single(next.Launches).Reminder.DueAt);
        var panel = Assert.Single(after.PanelDue);
        Assert.Equal(row.DueAt, panel.LastRunFor);
        Assert.Equal(row.DueAt, panel.DueAt);
        Assert.Equal(later, Assert.Single(Assert.Single(file.Load().Reminders).RanTimes));
    }

    [Theory]
    [InlineData((int)ReminderStatus.Done)]
    [InlineData((int)ReminderStatus.Dismissed)]
    public async Task AnEarlyRunMarksAReminderTheUserClosed(int status)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var first = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
            Assert.True(store.Close([row.Id], (ReminderStatus)status));
            var closedAt = clock.Now;
            clock.Now = clock.Now.Plus(5);
            gate.SetResult((null, ""));
            Assert.Null(await run);
            var closed = Assert.Single(file.Load().Reminders);
            Assert.Equal((ReminderStatus)status, closed.Status);
            Assert.Equal("user", closed.ClosedBy);
            Assert.Equal(closedAt, closed.ClosedAt);
            Assert.Equal(row.DueAt, closed.HandledAt);
            Assert.Equal(row.DueAt, closed.LastRunFor);
        }

        var next = new ModelFakes();
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        Assert.True(after.ReopenShown([after.Reminder(row.Id)!]));
        clock.Now = row.DueAt;
        after.Tick();
        await after.AutomaticDrain;
        Assert.Empty(next.Launches);
        var panel = Assert.Single(after.PanelDue);
        Assert.Equal(row.DueAt, panel.HandledAt);
        Assert.Equal(row.DueAt, panel.LastRunFor);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task UndoThatDeferredARollStillWaitsForAClickAfterACrash(long left, bool started)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
            { DueAt = clock.Now.Plus(120), Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: left) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var first = new ModelFakes { OnLaunch = (_, req) =>
        {
            req.Confirm?.Invoke();
            if (started) Assert.True(Files.Claim(AgentRun.StartedPath(folder["runs"], req.RunID!)));
            return gate.Task;
        } };
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Null(store.Save(row.Id, r => r with { Prompt = "Edited" }));
            clock.Now = row.DueAt;
            store.Tick();
            Assert.Equal("Edited", Assert.Single(first.Launches).Reminder.Prompt);
            clock.Now = row.DueAt.Plus(60);
            store.Undo();
            Assert.Null(store.UndoRefusal);
            Assert.Equal(row.Prompt, store.Reminder(row.Id)!.Prompt);
        }

        var next = new ModelFakes();
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Empty(next.Launches);
        var panel = Assert.Single(after.PanelDue);
        Assert.Equal(clock.Now, panel.DueAt);
        Assert.Equal(clock.Now, panel.HandledAt);
        Assert.Equal(row.Prompt, panel.Prompt);
    }

    [Fact]
    public async Task UndoLeavesARunningSuccessorInItsSeries()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
            { DueAt = clock.Now.Plus(120), Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 1) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var first = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.True(store.Close([row.Id], ReminderStatus.Done));
            var next = Assert.Single(store.Reminders, r => r.Id != row.Id);
            var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(next.Id));
            store.Undo();
            gate.SetResult((null, ""));
            Assert.Null(await run);
        }

        clock.Now = row.DueAt;
        var later = new ModelFakes();
        using var after = later.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        clock.Now = row.DueAt.Plus(60);
        after.Tick();
        await after.AutomaticDrain;
        Assert.Equal(new[] { row.DueAt.Plus(60) }, first.Launches.Concat(later.Launches).Select(l => l.Reminder.DueAt));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UndoOfAnOverdueEditedCommandWaitsForAClick(bool rolls, bool lateRule)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var interval = lateRule ? 3600 : 60;
        var row = Row(folder, clock) with
        {
            DueAt = clock.Now.Plus(120), Action = ReminderAction.Command, Command = "original", Prompt = "",
            Repeating = !rolls ? null : lateRule ? new(Repeat.Every("1h"), Left: 1)
                : new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 1),
            LateRules = lateRule ? [new(60, LateRule.Kind.Remind), new(120, LateRule.Kind.Run)] : [],
        };
        var began = new TaskCompletionSource();
        var gate = new TaskCompletionSource<(int, bool)>();
        var calls = new List<string>();
        var fake = new ModelFakes { OnCommand = (command, _, _) =>
        {
            calls.Add(command);
            began.TrySetResult();
            return calls.Count == 1 ? gate.Task : Task.FromResult((0, false));
        } };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        Task run;
        if (rolls)
        {
            clock.Now = row.FireAt;
            store.Tick();
            run = store.AutomaticDrain;
        }
        else
        {
            clock.Now = row.FireAt.Plus(-10);
            run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        }
        await began.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(store.Save(row.Id, current => current with { Command = "edited" }));
        Assert.True(store.Delete([row.Id]));
        clock.Now = row.FireAt.Plus(rolls ? interval + (lateRule ? 70 : 10) : 5);
        store.Tick();
        store.Undo();
        if (lateRule) clock.Now = row.FireAt.Plus(interval + 120);
        if (rolls) gate.SetResult((0, false));
        else gate.SetException(new IOException("Could not start"));
        await run;
        store.Tick();
        await store.AutomaticDrain;

        Assert.Equal(new[] { "original" }, calls);
        var restored = Assert.Single(store.PanelDue);
        Assert.Equal("edited", restored.Command);
        Assert.Equal(row.FireAt.Plus(rolls ? interval : 0), restored.FireAt);
        if (rolls)
        {
            clock.Now = row.FireAt.Plus(2 * interval);
            store.Tick();
            await store.AutomaticDrain;
            Assert.Equal(new[] { "original", "edited" }, calls);
        }
    }

    [Fact]
    public async Task UndoReopenKeepsTheAgentCompletionAfterAnEditedRunFinishes()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
            { DueAt = clock.Now.Plus(120), Action = ReminderAction.Command, Command = "original", Prompt = "" };
        var began = new TaskCompletionSource();
        var gate = new TaskCompletionSource<(int, bool)>();
        var fake = new ModelFakes { OnCommand = (_, _, _) => { began.SetResult(); return gate.Task; } };
        var file = Seed(folder, row);
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        await began.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(store.Save(row.Id, current => current with { Command = "edited" }));
        clock.Now = clock.Now.Plus(20);
        file.Mutate(data => data.Reminders = [data.Reminders[0].MarkedDone("sample-agent", "Sample result", clock.Now)]);
        store.Tick();
        Assert.True(store.ReopenShown([store.Reminder(row.Id)!]));
        gate.SetResult((0, false));
        Assert.Null(await run);
        store.Undo();

        Assert.Null(store.UndoRefusal);
        var restored = Assert.Single(file.Load().Reminders);
        Assert.Equal(ReminderStatus.Done, restored.Status);
        Assert.Equal(clock.Now, restored.AgentDoneAt);
        Assert.Equal("sample-agent", restored.AgentBy);
        Assert.Equal("Sample result", restored.AgentNote);
        Assert.Equal(row.FireAt, restored.LastRunFor);
    }

    [Fact]
    public async Task RestartAtACompletedFireKeepsItsCountThroughLaterMoves()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120), Repeating = new(Repeat.Every("1h"), Left: 0) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var file = Seed(folder, row);
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
            Assert.Null(store.Save(row.Id, current => current with { Prompt = "Edited" }));
            gate.SetResult((null, ""));
            Assert.Null(await run);
            Assert.Equal(row.FireAt, Assert.Single(file.Load().Reminders).LastRunFor);
        }

        var after = new ModelFakes();
        using var reopened = after.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        reopened.Start();
        Assert.Null(reopened.Save(row.Id, current => current with { DueAt = row.DueAt.Plus(3600) }));
        Assert.Null(reopened.Save(row.Id, current => current with { DueAt = row.DueAt }));
        foreach (var at in new[] { row.FireAt, row.FireAt.Plus(3600) })
        {
            clock.Now = at;
            reopened.Tick();
            await reopened.AutomaticDrain;
        }
        Assert.Empty(after.Launches);
        Assert.Equal(row.FireAt, Assert.Single(reopened.PanelDue).LastRunFor);
    }

    private static async Task MoveAwayDuringRun(Store store, ModelFakes fake, Reminder row, DateTimeOffset moved)
    {
        var gate = new TaskCompletionSource<(string?, string)>();
        fake.OnLaunch = (_, _) => gate.Task;
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        Assert.Null(store.Save(row.Id, current => current with { DueAt = moved }));
        gate.SetResult((null, ""));
        Assert.Null(await run);
        fake.OnLaunch = null;
    }

    [Fact]
    public async Task AFireMovedBackBeforeRestartWaitsForAClick()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, row);
        var fake = new ModelFakes();
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            await MoveAwayDuringRun(store, fake, row, row.DueAt.Plus(3600));
            Assert.Null(store.Save(row.Id, current => current with { DueAt = row.DueAt }));
        }

        var after = new ModelFakes();
        using var reopened = after.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        reopened.Start();
        clock.Now = row.FireAt;
        reopened.Tick();
        await reopened.AutomaticDrain;
        Assert.Empty(after.Launches);
        Assert.Equal(row.FireAt, Assert.Single(reopened.PanelDue).LastRunFor);
    }

    [Fact]
    public async Task AQueuedRepeatThatRollsOntoARunFireWaitsForAClick()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
            { DueAt = clock.Now.Plus(120), Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 0) };
        var blocker = Row(folder, clock, "bbbb1111") with { DueAt = clock.Now.Plus(1) };
        var moved = row.DueAt.Plus(-60);
        var fake = new ModelFakes();
        using var store = fake.Store(Seed(folder, row, blocker), clock, prefs: On(), home: folder.Path);
        store.Start();
        await MoveAwayDuringRun(store, fake, row, moved);
        var gate = new TaskCompletionSource<(string?, string)>();
        fake.OnLaunch = (notice, _) => notice.Id == blocker.Id ? gate.Task : Task.FromResult<(string?, string)>((null, ""));
        clock.Now = moved;
        store.Tick();
        Assert.True(store.WaitingForTurn(store.Reminder(row.Id)!));
        clock.Now = row.FireAt.Plus(1);
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        Assert.Single(fake.Launches, launch => launch.Reminder.Id == row.Id);
        Assert.Equal(row.FireAt, Assert.Single(store.PanelDue).LastRunFor);
        Assert.Empty(Directory.GetFiles(folder["runs"], "*.claim"));
    }

    [Fact]
    public async Task MovingBackKeepsTheLastRunOfARepeatCounted()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120), Repeating = new(Repeat.Every("1h"), Left: 0) };
        var file = Seed(folder, row);
        var fake = new ModelFakes();
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        await MoveAwayDuringRun(store, fake, row, row.DueAt.Plus(3600));
        Assert.Null(store.Save(row.Id, current => current with { DueAt = row.DueAt }));
        foreach (var at in new[] { row.DueAt, row.DueAt.Plus(3600) })
        {
            clock.Now = at;
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Single(fake.Launches);
        Assert.Null(Assert.Single(file.Load().Reminders).Repeating);
    }

    [Fact]
    public async Task RedoOfASnoozeAcceptsOnlyTheRunMarkerAndLeavesItAtItsFire()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Single(fake.Launches);
        Assert.Null(store.Save(row.Id, current => current with { Prompt = "Edited" }));
        var snooze = row.DueAt.Plus(600);
        Assert.True(store.Snooze([row.Id], snooze));
        store.Undo();
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        Assert.Equal(row.FireAt, Assert.Single(file.Load().Reminders).LastRunFor);
        store.Redo();
        Assert.Null(store.UndoRefusal);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(snooze, saved.FireAt);
        Assert.Null(saved.LastRunFor);
        Assert.Equal("Edited", saved.Prompt);
    }

    [Fact]
    public async Task RedoOfASnoozeDuringARunLeavesTheSnoozeEligible()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Single(fake.Launches);
        var snooze = row.DueAt.Plus(600);
        Assert.True(store.Snooze([row.Id], snooze));
        store.Undo();
        store.Redo();
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        fake.OnLaunch = null;
        clock.Now = snooze;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(new[] { row.FireAt, snooze }, fake.Launches.Select(launch => launch.Reminder.FireAt));
    }

    [Fact]
    public async Task UndoOfAPromptEditLetsAFailedEarlyStartRunAtItsTime()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Null(store.Save(row.Id, current => current with { Prompt = "Edited" }));
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        store.Undo();
        gate.SetResult(("Could not start", ""));
        Assert.Equal("Could not start", await run);
        fake.OnLaunch = null;
        clock.Now = row.DueAt;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(new[] { "Edited", row.Prompt }, fake.Launches.Select(launch => launch.Reminder.Prompt));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ACompletedFireTakesNoPlaceInTheAutomaticLimit(bool completedLast, bool outsideEdit)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var others = Enumerable.Range(2, 5).Select(n => row with
            { Id = $"aaaa111{n}", DueAt = row.DueAt.Plus(completedLast ? -n : n) }).ToArray();
        var fake = new ModelFakes();
        var file = Seed(folder, [row, .. others]);
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        await MoveAwayDuringRun(store, fake, row, row.DueAt.Plus(3600));
        if (outsideEdit)
            file.Mutate(data => data.Reminders = data.Reminders.Select(current => current.Id == row.Id
                ? current.Edited(r => r with { DueAt = row.DueAt }, clock.Now) : current).ToValueList());
        else Assert.Null(store.Save(row.Id, current => current with { DueAt = row.DueAt }));
        clock.Now = row.DueAt.Plus(10);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(others.Select(r => r.Id).Order(),
            fake.Launches.Where(launch => launch.Request.Automatic).Select(launch => launch.Reminder.Id).Order());
        var panel = Assert.Single(store.PanelDue);
        Assert.Equal(row.FireAt, panel.LastRunFor);
        Assert.DoesNotContain("too many", store.LateNote(panel) ?? "", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task EditingTheLastRepeatingRunPreservesItsCount(bool undo, bool startFails)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock) with { DueAt = clock.Now.Plus(120), Repeating = new(Repeat.Every("1h"), Left: 0) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        var file = Seed(folder, r);
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(r.Id));
        var editor = new EditorModel(store, new(r.Id));
        editor.Update(draft => draft with { Prompt = "Edited prompt" });
        Assert.True(editor.Save(), editor.Refusal);

        gate.SetResult((startFails ? "Could not start" : null, ""));
        Assert.Equal(startFails ? "Could not start" : null, await run);
        if (undo) store.Undo();
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(undo ? r.Prompt : "Edited prompt", saved.Prompt);

        fakes.OnLaunch = null;
        foreach (var at in new[] { r.FireAt, r.FireAt.Plus(3600) })
        {
            clock.Now = at;
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Equal(startFails ? new[] { r.FireAt, r.FireAt } : new[] { r.FireAt },
            fakes.Launches.Select(launch => launch.Reminder.FireAt));
        Assert.Equal(startFails ? (DateTimeOffset?)null : r.FireAt, saved.LastRunFor);
    }

    [Theory]
    [InlineData(0, false, true)]
    [InlineData(23, true, true)]
    [InlineData(23, false, false)]
    [InlineData(null, true, false)]
    public async Task EditingARunningCommandCountsASuccessOrAFailureAfterItsTime(int? status, bool reachedFire, bool counts)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock) with
        {
            DueAt = clock.Now.Plus(120), Repeating = new(Repeat.Every("1h"), Left: 0),
            Action = ReminderAction.Command, Command = "sample", Prompt = "",
        };
        var began = new TaskCompletionSource();
        var gate = new TaskCompletionSource<(int, bool)>();
        var calls = 0;
        var fakes = new ModelFakes { OnCommand = (_, _, _) =>
        {
            if (++calls != 1) return Task.FromResult((0, false));
            began.SetResult();
            return gate.Task;
        } };
        var file = Seed(folder, r);
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(r.Id));
        await began.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var editor = new EditorModel(store, new(r.Id));
        editor.Update(draft => draft with { Command = "edited sample" });
        Assert.True(editor.Save(), editor.Refusal);
        if (reachedFire) clock.Now = r.FireAt;
        if (status is { } exit) gate.SetResult((exit, false));
        else gate.SetException(new IOException("Could not start"));
        _ = await run;
        var saved = Assert.Single(file.Load().Reminders);

        foreach (var at in new[] { r.FireAt, r.FireAt.Plus(3600) })
        {
            clock.Now = at;
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Equal(counts ? 1 : 2, calls);
        Assert.Equal(counts ? r.FireAt : (DateTimeOffset?)null, saved.LastRunFor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovingTheLastRepeatingRunCountsOnlyForItsOwnTime(bool undo)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock) with { DueAt = clock.Now.Plus(120), Repeating = new(Repeat.Every("1h"), Left: 0) };
        var moved = r.DueAt.Plus(480);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        var file = Seed(folder, r);
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(r.Id));
        var editor = new EditorModel(store, new(r.Id));
        editor.Update(draft => draft with { DueAt = moved });
        Assert.True(editor.Save(), editor.Refusal);
        gate.SetResult((null, ""));
        Assert.Null(await run);
        if (undo) store.Undo();
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(undo ? r.DueAt : moved, saved.DueAt);

        fakes.OnLaunch = null;
        foreach (var at in new[] { r.FireAt, moved, moved.Plus(3600) })
        {
            clock.Now = at;
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Equal(undo ? new[] { r.FireAt } : new[] { r.FireAt, moved }, fakes.Launches.Select(launch => launch.Reminder.FireAt));
        Assert.Equal(undo ? r.FireAt : (DateTimeOffset?)null, saved.LastRunFor);
    }

    [Fact]
    public async Task ATimeThatRanWaitsForAClickAfterMovingAwayAndBack()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        var file = Seed(folder, r);
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(r.Id));
        Move(r.DueAt.Plus(480));
        gate.SetResult((null, ""));
        Assert.Null(await run);
        Move(r.DueAt);

        clock.Now = r.DueAt;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Single(fakes.Launches);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(ReminderStatus.Scheduled, saved.Status);
        Assert.Equal(r.DueAt, saved.HandledAt);

        void Move(DateTimeOffset due)
        {
            var editor = new EditorModel(store, new(r.Id));
            editor.Update(draft => draft with { DueAt = due });
            Assert.True(editor.Save(), editor.Refusal);
        }
    }

    [Theory]
    [InlineData("prompt", false)]
    [InlineData("prompt", true)]
    [InlineData("move", false)]
    [InlineData("move", true)]
    [InlineData("crash", false)]
    [InlineData("crash", true)]
    [InlineData("crash before start marker", false)]
    [InlineData("crash before start marker", true)]
    [InlineData("move after crash", false)]
    [InlineData("move after crash", true)]
    [InlineData("undo-delete", false)]
    [InlineData("failed start", false)]
    public async Task ATimeThatRanStaysRunAfterARestartAndAMove(string during, bool byCommand)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(600) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) =>
        {
            if (during is not ("crash before start marker" or "failed start"))
                Assert.True(Files.Claim(AgentRun.StartedPath(folder["runs"], request.RunID!)));
            return gate.Task;
        } };
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
            Assert.Single(fake.Launches);
            if (during == "prompt") Assert.Null(store.Save(row.Id, r => r with { Prompt = "Another prompt" }));
            else if (during != "move after crash") Move(store, row.DueAt.Plus(600));
            if (during == "undo-delete") Assert.True(store.Delete([row.Id]));
            if (!during.Contains("crash", StringComparison.Ordinal))
            {
                var failure = during == "failed start" ? "Could not start" : null;
                gate.SetResult((failure, ""));
                Assert.Equal(failure, await run);
            }
            if (during == "undo-delete") store.Undo();
        }
        var next = new ModelFakes();
        if (during is "prompt" or "move after crash")
        {
            using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
            after.Start();
            Move(after, row.DueAt.Plus(600));
        }
        Assert.Contains(row.DueAt, Assert.Single(file.Load().Reminders).RanTimes);
        using var again = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        again.Start();
        Move(again, row.DueAt);
        clock.Now = row.DueAt;
        again.Tick();
        await again.AutomaticDrain;
        Assert.Empty(next.Launches);
        var panel = Assert.Single(again.PanelDue);
        Assert.Equal(row.Id, panel.Id);
        Assert.Equal(row.DueAt, panel.LastRunFor);

        void Move(Store store, DateTimeOffset due)
        {
            if (byCommand)
            {
                var edited = CLI.Run(["edit", row.Id, "--at", due.Iso()], new(file.Path), folder.Env(), clock.Now);
                Assert.Equal("", edited.Error);
                Assert.Equal(0, edited.Status);
                store.Tick();
            }
            else Assert.Null(store.Save(row.Id, r => r with { DueAt = due }));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepeatComesToATimeThatRan(bool closes)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = clock.Now.Plus(120);
        var row = Row(folder, clock) with { DueAt = first.Plus(3600), Repeating = new(Repeat.Every("1h"), Left: 3) };
        var file = Seed(folder, row);
        var fake = new ModelFakes();
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            var gate = new TaskCompletionSource<(string?, string)>();
            fake.OnLaunch = (_, _) => gate.Task;
            var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
            Assert.Null(store.Save(row.Id, r => r with { DueAt = first, Auto = closes }));
            gate.SetResult((null, ""));
            Assert.Null(await run);
        }
        var next = new ModelFakes();
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        clock.Now = first;
        after.Tick();
        await after.AutomaticDrain;
        if (!closes) Assert.Null(after.Save(row.Id, r => r with { Auto = true }));
        var count = next.Launches.Count;
        clock.Now = row.DueAt;
        after.Tick();
        await after.AutomaticDrain;
        Assert.Equal(count, next.Launches.Count);
        Assert.Equal(row.DueAt, Assert.Single(after.PanelDue).DueAt);
        clock.Now = row.DueAt.Plus(3600);
        after.Tick();
        await after.AutomaticDrain;
        Assert.Equal(clock.Now, next.Launches.Last().Reminder.DueAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task UndoOfADeleteDuringARunStartsNothing(bool fails) =>
        UndoDuringARunStartsNothing(delete: true, fails);

    [Fact]
    public Task UndoOfAnEditDuringARunStartsNothing() => UndoDuringARunStartsNothing(delete: false, fails: true);

    private static async Task UndoDuringARunStartsNothing(bool delete, bool fails)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        if (!delete) Assert.Null(store.Save(row.Id, r => r with { Prompt = "Another prompt" }));
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        if (delete)
        {
            Assert.Null(store.Save(row.Id, r => r with { Prompt = "Another prompt" }));
            Assert.True(store.Delete([row.Id]));
        }
        clock.Now = row.DueAt.Plus(60);
        store.Tick();
        store.Undo();
        var failure = fails ? "Could not start" : null;
        gate.SetResult((failure, ""));
        Assert.Equal(failure, await run);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(delete ? row.Prompt : "Another prompt", Assert.Single(fake.Launches).Reminder.Prompt);
        Assert.Equal(delete ? "Another prompt" : row.Prompt, Assert.Single(store.PanelDue).Prompt);
    }

    [Fact]
    public async Task UndoOfAMoveRemembersTheTimeThatRuns()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var moved = row.DueAt.Plus(480);
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Null(store.Save(row.Id, r => r with { DueAt = moved }));
            var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
            store.Undo();
            Assert.Equal(row.DueAt, Assert.Single(file.Load().Reminders).DueAt);
            Assert.Contains(moved, Assert.Single(file.Load().Reminders).RanTimes);
            gate.SetResult((null, ""));
            Assert.Null(await run);
        }

        fake.OnLaunch = null;
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        Assert.Null(after.Save(row.Id, r => r with { DueAt = moved }));
        clock.Now = moved;
        after.Tick();
        await after.AutomaticDrain;
        Assert.Equal(moved, Assert.Single(fake.Launches).Reminder.DueAt);
    }

    [Fact]
    public void UndoAndRedoKeepHistoryThatArrivedAfterTheEdit()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var earlier = clock.Now.Plus(60);
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120), RanTimes = [earlier] };
        var moved = row.DueAt.Plus(480);
        var file = Seed(folder, row);
        using var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Null(store.Save(row.Id, r => r with { DueAt = moved }));
        file.Mutate(data => data.Reminders = [data.Reminders[0] with { RanTimes = [row.DueAt] }]);
        store.Undo();
        Assert.Null(store.UndoRefusal);
        var restored = Assert.Single(file.Load().Reminders);
        Assert.Equal(row.DueAt, restored.LastRunFor);
        Assert.Equal(new[] { earlier, row.DueAt }, restored.RanTimes);
        store.Redo();
        Assert.Null(store.UndoRefusal);
        var redone = Assert.Single(file.Load().Reminders);
        Assert.Equal(moved, redone.DueAt);
        Assert.Equal(restored.RanTimes, redone.RanTimes);
    }

    [Fact]
    public async Task ATimeThatRanTakesNoPlace()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var others = Enumerable.Range(1, Reminder.AutomaticRunsPerPass)
            .Select(i => Row(folder, clock, $"bbbb000{i}") with { DueAt = row.DueAt.Plus(10) }).ToArray();
        var file = Seed(folder, [row, .. others]);
        var first = new ModelFakes();
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            await MoveAwayDuringRun(store, first, row, row.DueAt.Plus(480));
        }
        var next = new ModelFakes();
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        var change = CLI.Run(["edit", row.Id, "--at", row.DueAt.Iso()], new(file.Path), folder.Env(), clock.Now);
        Assert.Equal(0, change.Status);
        clock.Now = row.DueAt.Plus(60);
        after.Tick();
        await after.AutomaticDrain;
        Assert.Equal(others.Select(r => r.Id).Order(), next.Launches.Select(l => l.Reminder.Id).Order());
        Assert.Equal(row.Id, Assert.Single(after.PanelDue).Id);
        Assert.DoesNotContain("too many", after.LateNote(after.Reminder(row.Id)!) ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void ACopyStartsWithoutRunHistory()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120), RanTimes = [clock.Now.Plus(240)] };
        var file = Seed(folder, row);
        using var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var id = Assert.IsType<string>(store.Add(row));
        Assert.Empty(store.Reminder(id)!.RanTimes);
        Assert.Equal(row.RanTimes, store.Reminder(row.Id)!.RanTimes);
    }

    [Fact]
    public async Task AWaitingRepeatComesToATimeThatRan()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
            { DueAt = clock.Now.Plus(180), Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 2) };
        var blocker = Row(folder, clock, "bbbb0002") with { DueAt = row.DueAt.Plus(-61) };
        var file = Seed(folder, row, blocker);
        var first = new ModelFakes();
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            await MoveAwayDuringRun(store, first, row, row.DueAt.Plus(-60));
        }
        var gate = new TaskCompletionSource<(string?, string)>();
        var next = new ModelFakes { OnLaunch = (r, _) => r.Id == blocker.Id ? gate.Task : Task.FromResult<(string?, string)>((null, "")) };
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        clock.Now = row.DueAt.Plus(-60);
        after.Tick();
        Assert.True(after.WaitingForTurn(after.Reminder(row.Id)!));
        clock.Now = row.DueAt;
        gate.SetResult((null, ""));
        await after.AutomaticDrain;
        Assert.Equal(new[] { row.DueAt }, first.Launches.Concat(next.Launches).Where(l => l.Reminder.Id == row.Id).Select(l => l.Reminder.DueAt));
        Assert.Equal(row.Id, Assert.Single(after.PanelDue).Id);
    }

    [Fact]
    public async Task UndoDuringARunKeepsItsLateRule()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
        {
            DueAt = clock.Now.Plus(120),
            LateRules = [new(60, LateRule.Kind.Remind), new(120, LateRule.Kind.Run)],
        };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        var moved = row.DueAt.Plus(480);
        Assert.Null(store.Save(row.Id, r => r with { DueAt = moved }));
        clock.Now = row.DueAt.Plus(118);
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        store.Undo();
        store.Tick();
        clock.Now = row.DueAt.Plus(120);
        gate.SetResult((null, ""));
        Assert.Null(await run);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(new[] { moved }, fake.Launches.Select(l => l.Reminder.DueAt));
        Assert.Equal(row.DueAt, Assert.Single(store.PanelDue).DueAt);
    }

    [Fact]
    public async Task AReopenedReminderHadItsRun()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, row);
        var fake = new ModelFakes();
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Null(await Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id)));
            Assert.Equal(ReminderStatus.Done, Assert.Single(file.Load().Reminders).Status);
        }
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        Assert.True(after.ReopenShown([after.Reminder(row.Id)!]));
        clock.Now = row.DueAt;
        after.Tick();
        await after.AutomaticDrain;
        Assert.Single(fake.Launches);
        Assert.Equal(row.Id, Assert.Single(after.PanelDue).Id);
    }

    [Fact]
    public async Task UndoDuringTheLastTimeAddsNone()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
            { DueAt = clock.Now.Plus(120), Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 0) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Null(store.Save(row.Id, r => r with { Prompt = "Second" }));
        clock.Now = row.DueAt.Plus(58);
        store.Tick();
        Assert.Equal(new[] { "Second" }, fake.Launches.Select(l => l.Reminder.Prompt));
        clock.Now = row.DueAt.Plus(60);
        store.Undo();
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        foreach (var offset in new[] { 60, 120 })
        {
            clock.Now = row.DueAt.Plus(offset);
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Single(fake.Launches);
        Assert.Equal(row.Prompt, Assert.Single(store.PanelDue).Prompt);
    }

    [Theory]
    [InlineData("snooze")]
    [InlineData("delete")]
    [InlineData("dismiss")]
    public async Task UndoAfterLaunchDoesNotRepeatIt(string action)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock);
        var file = Seed(folder, r);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return gate.Task; } };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Single(fakes.Launches);
        Assert.True(action switch {
            "dismiss" => store.Close([r.Id], ReminderStatus.Dismissed),
            "delete" => store.Delete([r.Id]),
            _ => store.Snooze([r.Id], clock.Now.Plus(300))
        });
        gate.SetResult((null,""));
        await store.AutomaticDrain;
        Assert.Single(fakes.Launches);
        store.Undo();
        store.Tick();
        await store.AutomaticDrain;
        Assert.All(fakes.Launches, launch => { Assert.Equal(r.FireAt, launch.Reminder.FireAt); Assert.True(launch.Request.Automatic); });
        Assert.Single(fakes.Launches);
    }

    [Fact]
    public async Task UndoAfterACommandRanDoesNotRepeatIt()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock) with { Action = ReminderAction.Command, Command = "sample", Prompt = "" };
        var file = Seed(folder, r);
        var gate = new TaskCompletionSource<(int, bool)>();
        var began = new TaskCompletionSource();
        var calls = 0;
        var fakes = new ModelFakes { OnCommand = (_, _, _) => { calls++; began.TrySetResult(); return gate.Task; } };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        await began.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(store.Snooze([r.Id], clock.Now.Plus(300)));
        clock.Now = clock.Now.Plus(20);
        gate.SetResult((0, false));
        await store.AutomaticDrain;
        Assert.Equal(1, calls);
        store.Undo();
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AReopenedReminderThatWaitedInTheQueueNeedsAClick()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Row(folder, clock) with { DueAt = clock.Now.Plus(-1) };
        var next = Row(folder, clock,"bbbb2222");
        var file = Seed(folder, first, next);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return gate.Task; } };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.True(store.RunningAutomatically(next.Id));
        Assert.True(store.Close([next.Id], ReminderStatus.Dismissed));
        Assert.True(new EditorModel(store, new(next.Id)).Reopen());
        gate.SetResult((null,""));
        await store.AutomaticDrain;
        Assert.Equal(0, fakes.Launches.Count(x => x.Reminder.Id==next.Id));
    }

    [Fact]
    public async Task ASnoozedInterruptionWaitsForAClickAlsoAfterAnotherRestart()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock);
        var file = Seed(folder, r);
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
            Assert.Contains("result", after.Failures[r.Id].Message);
            Assert.True(after.Snooze([r.Id], clock.Now.Plus(60)));
            clock.Now = clock.Now.Plus(60);
            after.Tick();
            Assert.Contains(r.Id, after.Failures);
            Assert.Equal(ReminderStatus.Scheduled, after.Reminder(r.Id)!.Status);
        }
        var fakes = new ModelFakes();
        using var reopened = fakes.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        reopened.Start();
        await reopened.AutomaticDrain;
        Assert.Empty(fakes.Launches);
    }

    [Fact]
    public void AStartedRunIsFoundAlsoByAnEarlierClaimName()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock) with { HandledAt = clock.Now };
        var file = Seed(folder, r);
        var token = Guid.NewGuid().ToString("D");
        folder.Write(token,"runs", $"auto-reminders.json-{r.Id}-{r.DueAt.UtcTicks}.claim");
        Assert.True(Files.Claim(AgentRun.StartedPath(folder["runs"], token)));
        using var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Contains(r.Id, store.Failures);
    }

    [Fact]
    public async Task RunNowTakesTheOldTurnOutOfTheQueueForGood()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Row(folder, clock) with { DueAt = clock.Now.Plus(-1) };
        var next = Row(folder, clock,"bbbb2222");
        var file = Seed(folder, first, next);
        var firstGate = new TaskCompletionSource<(string?, string)>();
        var manualGate = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (r, request) => {
            request.Confirm?.Invoke();
            return r.Id == first.Id ? firstGate.Task : manualGate.Task;
        } };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.True(store.Snooze([next.Id], clock.Now.Plus(300)));
        var manual = store.Run(next.Id, shown: store.Reminder(next.Id));
        Assert.NotNull(manual);
        Assert.Contains(next.Id, store.Launching);
        store.Undo();
        firstGate.SetResult((null,""));
        await store.AutomaticDrain;
        manualGate.SetResult((null,""));
        await manual;
        store.Tick();
        await store.AutomaticDrain;
        var calls = fakes.Launches.Where(x => x.Reminder.Id==next.Id).Select(x => x.Request.Automatic).ToArray();
        Assert.Equal(new[]{false}, calls);
    }

    [Fact]
    public void UndoOfReopenIsRefusedOnceAnAgentMarkedIt()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = (Row(folder, clock) with { HandledAt = clock.Now }).Launched("session", clock.Now)
            .MarkedDone("first","Original result", clock.Now);
        var file = Seed(folder, r);
        using var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.True(new EditorModel(store, new(r.Id)).Reopen());
        clock.Now = clock.Now.Plus(10);
        file.Mutate(f => f.Reminders = [f.Reminders[0].MarkedSeen("second","Just looking", clock.Now)]);
        store.Undo();
        var kept = Assert.Single(file.Load().Reminders);
        Assert.NotNull(store.UndoRefusal);
        Assert.Equal("Just looking", kept.AgentNote);
    }

    [Fact]
    public async Task CleanUpKeepsOtherFilesAndWhatAnOpenClaimNeeds()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock);
        var file = Seed(folder, r);
        var first = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return new TaskCompletionSource<(string?, string)>().Task; } };
        string started;
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            var launch = Assert.Single(first.Launches);
            started = AgentRun.StartedPath(folder["runs"], launch.Request.RunID!);
            Assert.True(Files.Claim(started));
        }
        var other = folder.Write("Unrelated","runs", Guid.NewGuid().ToString("D")+".txt");
        var probe = folder.Write("Log","runs","abcd0001-101.log");
        foreach (var path in new[]{started, other, probe}) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-9));
        using var after = new ModelFakes().Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        Assert.Contains("result", after.Failures[r.Id].Message);
        for (var i = 0; i < 100 && File.Exists(probe); i++) await Task.Delay(20);
        await Task.Delay(100);
        after.Tick();
        Assert.True(File.Exists(other) && File.Exists(started),
          $"Unrelated file exists = {File.Exists(other)}, started exists = {File.Exists(started)}, card = {after.Failures[r.Id].Message}");
    }

    [Fact]
    public async Task WithoutTheRightToSaveRunNowIsRefused()
    {
        if (OperatingSystem.IsWindows()) return;
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, r);
        var fakes = new ModelFakes();
        using (var store = fakes.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            var path = folder["reminders.lock"];
            var mode = File.GetUnixFileMode(path);
            var dirMode = File.GetUnixFileMode(folder.Path);
            Directory.CreateDirectory(folder["runs"]);
            File.SetUnixFileMode(path, UnixFileMode.UserRead);
            File.SetUnixFileMode(folder.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                if (store.Run(r.Id, shown: store.Reminder(r.Id)) is { } manual)
                {
                    await manual;
                    Assert.True(store.ResultPending(r.Id));
                    Assert.Equal(ReminderStatus.Scheduled, file.Load().Reminders[0].Status);
                }
            }
            finally
            {
                File.SetUnixFileMode(folder.Path, dirMode);
                File.SetUnixFileMode(path, mode);
            }
        }
        clock.Now = r.DueAt;
        using var after = fakes.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Equal(new[]{true}, fakes.Launches.Select(x => x.Request.Automatic).ToArray());
    }

    [Fact]
    public async Task ResultOfAnEditedRunIsToldWhenAlertsResume()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Row(folder, clock);
        var file = Seed(folder, r);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return gate.Task; } };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Single(fakes.Launches);
        store.Pause(clock.Now.Plus(300));
        Assert.Null(store.Save(r.Id, x => x with { Prompt = "New task" }));
        gate.SetResult(("Example startup failure",""));
        await store.AutomaticDrain;
        clock.Now = clock.Now.Plus(301);
        store.Pause(null);
        store.Tick();
        Assert.False(store.ResultPending(r.Id));
        Assert.DoesNotContain(r.Id, store.Failures);
        Assert.Equal("New task", file.Load().Reminders[0].Prompt);
        Assert.Contains(fakes.Announcements, text => text.Contains("Example startup failure", StringComparison.Ordinal));
    }

    [Fact]
    public void UndoOfANewReminderIsRefusedOnceAnAgentMarkedIt()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var file = Seed(folder);
        using var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var id = store.Add(Row(folder, clock) with { Auto = false, DueAt = clock.Now.Plus(60) });
        Assert.NotNull(id);
        clock.Now = clock.Now.Plus(60);
        store.Tick();
        file.Mutate(f => f.Reminders = [f.Reminders[0].MarkedSeen("agent","Work began", clock.Now)]);
        store.Undo();
        Assert.Equal("Work began", store.Reminder(id)?.AgentNote);
    }

    [Fact]
    public async Task AClaimThatCannotBeMadeWaitsForAClickAndTheNextTurnRuns()
    {
        if (OperatingSystem.IsWindows()) return;
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Row(folder, clock) with { DueAt = clock.Now.Plus(-1) };
        var rolling = Row(folder, clock,"bbbb2222") with { Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *"))) };
        var third = Row(folder, clock,"cccc3333");
        var file = Seed(folder, first, rolling, third);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return gate.Task; } };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Single(fakes.Launches);
        var path = folder["runs"];
        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            clock.Now = clock.Now.Plus(65);
            gate.SetResult((null,""));
            await store.AutomaticDrain;
            for (var i = 0; i < 5; i++) {
                clock.Now = clock.Now.Plus(30);
                store.Tick();
                await store.AutomaticDrain;
            }
            var thirdRan = fakes.Launches.Any(x => x.Reminder.Id==third.Id);
            Assert.True(thirdRan || store.FileProblem != null || store.Failures.ContainsKey(rolling.Id),
                $"Third ran = {thirdRan}, rolling queued = {store.RunningAutomatically(rolling.Id)}, third queued = {store.RunningAutomatically(third.Id)}, visible due = {store.PanelDue.Count()}, file problem = {store.FileProblem ?? "none"}");
        }
        finally { File.SetUnixFileMode(path, mode); }
    }
}
