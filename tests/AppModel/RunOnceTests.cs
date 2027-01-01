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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoOfAnOverdueEditedCommandWaitsForAClick(bool rolls)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with
        {
            DueAt = clock.Now.Plus(120), Action = ReminderAction.Command, Command = "original", Prompt = "",
            Repeating = rolls ? new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 1) : null,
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
        clock.Now = row.FireAt.Plus(rolls ? 70 : 5);
        store.Tick();
        store.Undo();
        if (rolls) gate.SetResult((0, false));
        else gate.SetException(new IOException("Could not start"));
        await run;
        store.Tick();
        await store.AutomaticDrain;

        Assert.Equal(new[] { "original" }, calls);
        var restored = Assert.Single(store.PanelDue);
        Assert.Equal("edited", restored.Command);
        Assert.Equal(row.FireAt.Plus(rolls ? 60 : 0), restored.FireAt);
        if (rolls)
        {
            clock.Now = row.FireAt.Plus(120);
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
