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
        folder.Write(ReminderStore.Encode(new(rows.ToValueList())), "reminders.json");
        return file;
    }

    private static void RecordRun(ReminderStore file, Reminder row, DateTimeOffset due) =>
        file.Mutate(data => data.Runs = data.Runs.Begin(row with { DueAt = due, SnoozedUntil = null },
            RunRecord.Actor.User, RunRecord.Result.Ran, due, out _));

    private static DateTimeOffset[] RunTimes(ReminderStore file, Reminder row)
    {
        var record = file.Load().Runs;
        return record.Runs.Where(run => run.Due is not null && record.Root(run.Reminder) == record.Root(row.Id))
            .Select(run => run.Due!.Value).Distinct().Order().ToArray();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SnoozeAfterReopeningKeepsTheSessionRun(bool crash, bool deletes)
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
            if (crash) Assert.True(store.Close([row.Id], ReminderStatus.Dismissed));
            else { gate.SetResult((null, "")); await store.AutomaticDrain; }
            if (deletes) { Assert.True(store.Delete([row.Id])); store.Undo(); }
        }
        var middle = new ModelFakes();
        using (var store = middle.Store(new(file.Path), clock, prefs: On(), home: folder.Path)) { store.Start(); await store.AutomaticDrain; }
        void Cli(params string[] args) { var r = CLI.Run(args, new(file.Path), folder.Env(), clock.Now); Assert.True(r.Status == 0, r.Error); }
        Cli("reopen", row.Id); Cli("snooze", row.Id, "--in", "10m"); Cli("dismiss", row.Id); Cli("reopen", row.Id);
        var next = new ModelFakes();
        using var after = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Empty(middle.Launches);
        Assert.Empty(next.Launches);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public Task SnoozeAndReopenKeepACommandRun(int exit) =>
        CheckCommandReopen(exit, 600);

    internal static async Task CheckCommandReopen(int exit, int snoozeSeconds)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { Action = ReminderAction.Command, Command = "example", Prompt = "" };
        var file = Seed(folder, row);
        var runs = 0;
        var fake = new ModelFakes { OnCommand = (_, _, _) => { runs++; return Task.FromResult((exit, false)); } };
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            await store.AutomaticDrain;
            Assert.Equal(1, runs);
            Assert.Equal(exit, store.Reminder(row.Id)!.ExitStatus);
            Assert.Contains(row.DueAt, RunTimes(file, row));
        }

        if (exit == 0) Cli(file, folder, clock, "reopen", row.Id);
        Cli(file, folder, clock, "snooze", row.Id, "--at", clock.Now.Plus(snoozeSeconds).Iso());
        Cli(file, folder, clock, "dismiss", row.Id);
        Cli(file, folder, clock, "reopen", row.Id);
        clock.Now = clock.Now.Plus(1);
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Equal(1, runs);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id);
    }

    [Fact]
    public Task ASlotPassedDuringARunCountsWhenItAlreadyRan() =>
        CheckPassedSlotBudget(1, 1);

    internal static async Task CheckPassedSlotBudget(int left, int delay)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = MinuteRepeat(folder, clock, left);
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var next = row.DueAt.Plus(60);
        Assert.Null(store.Save(row.Id, r => r with { DueAt = next }));
        var early = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        Assert.Null(store.Save(row.Id, r => r with { DueAt = row.DueAt }));
        gate.SetResult((null, ""));
        Assert.Null(await early);
        Assert.Contains(next, RunTimes(store.File, row));
        gate = new();
        clock.Now = row.DueAt;
        store.Tick();
        Assert.Equal(new[] { next, row.DueAt }, fake.Launches.Select(call => call.Reminder.DueAt));
        clock.Now = next.Plus(delay);
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        Assert.Null(store.Reminder(row.Id)!.Repeating);
        if (left == 1)
            Assert.Single(store.Reminders);
        else
        {
            var successor = Assert.Single(store.Reminders, r => r.Id != row.Id);
            Assert.Equal(next.Plus(60), successor.DueAt);
            Assert.Equal(left - 2, successor.Repeating!.Left);
        }
    }

    [Fact]
    public void ClosingThroughTheCliCountsOnlyEarlierRunsOnTheSchedule()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = MinuteRepeat(folder, clock, 2);
        var file = Seed(folder, row);
        RecordRun(file, row, clock.Now.Plus(150));
        RecordRun(file, row, clock.Now.Plus(180));
        clock.Now = clock.Now.Plus(181);
        Cli(file, folder, clock, "done", row.Id);
        var successor = Assert.Single(file.Load().Reminders, r => r.Id != row.Id);
        Assert.Equal(row.DueAt.Plus(120), successor.DueAt);
        Assert.Equal(0, successor.Repeating!.Left);
    }

    [Fact]
    public async Task UndoDeleteKeepsTheRunOfADismissedReminder()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = Running(folder, (_, _) => gate.Task);
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
            Assert.True(store.Close([row.Id], ReminderStatus.Dismissed));
            Assert.True(store.Delete([row.Id]));
            gate.SetResult((null, ""));
            Assert.Null(await run);
            store.Undo();
            Assert.Null(store.UndoRefusal);
            Assert.Equal(ReminderStatus.Dismissed, store.Reminder(row.Id)!.Status);
        }
        Cli(file, folder, clock, "reopen", row.Id);
        clock.Now = row.DueAt;
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Single(fake.Launches);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id);
    }

    [Fact]
    public async Task RedoDoneKeepsTheRunOfTheSuccessor()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = MinuteRepeat(folder, clock, 1);
        var nextTime = row.DueAt.Plus(60);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = Running(folder, (_, _) => gate.Task);
        using var store = fake.Store(Seed(folder, row with { DueAt = nextTime }), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Null(store.Save(row.Id, r => r with { DueAt = row.DueAt }));
        Assert.True(store.Close([row.Id], ReminderStatus.Done));
        var next = Assert.Single(store.Reminders, r => r.Id != row.Id);
        Assert.Equal(nextTime, next.DueAt);
        store.Undo();
        store.Undo();
        Assert.Equal(nextTime, store.Reminder(row.Id)!.DueAt);
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        store.Redo();
        Assert.Null(store.UndoRefusal);
        gate.SetResult((null, ""));
        Assert.Null(await run);
        Assert.Contains(nextTime, RunTimes(store.File, row));
        store.Redo();
        Assert.Null(store.UndoRefusal);
        Assert.Equal(nextTime, store.Reminder(next.Id)!.DueAt);
        clock.Now = nextTime;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Single(fake.Launches);
        Assert.Contains(store.PanelDue, r => r.Id == next.Id);
    }

    [Fact]
    public async Task UndoSnoozeKeepsTheRunOfTheSnoozedTime()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var until = row.DueAt.Plus(3600);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = Running(folder, (_, _) => gate.Task);
        using (var store = fake.Store(file, clock, home: folder.Path))
        {
            store.Start();
            Assert.True(store.Snooze([row.Id], until));
            var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id, shown: store.Reminder(row.Id), fromHistory: true));
            store.Undo();
            Assert.Null(store.UndoRefusal);
            Assert.Null(store.Reminder(row.Id)!.SnoozedUntil);
            gate.SetResult((null, ""));
            Assert.Null(await run);
        }
        clock.Now = row.DueAt.Plus(60);
        Cli(file, folder, clock, "snooze", row.Id, "--at", until.Iso());
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        clock.Now = until;
        after.Tick();
        await after.AutomaticDrain;
        Assert.Equal(until, Assert.Single(fake.Launches).Reminder.FireAt);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id);
    }

    [Fact]
    public async Task UndoGoesOnAfterAnUndoThatWaitsForAClick()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(60) };
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = Running(folder, (_, _) => gate.Task);
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.True(store.Close([row.Id], ReminderStatus.Done));
        Assert.True(store.Reopen([row.Id]));
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        clock.Now = row.DueAt;
        store.Tick();
        Assert.True(store.Close([row.Id], ReminderStatus.Done));
        gate.SetResult((null, ""));
        Assert.Null(await run);
        clock.Now = row.DueAt.Plus(30);
        store.Undo();
        Assert.Contains(store.PanelDue, r => r.Id == row.Id);
        store.Undo();
        Assert.Null(store.UndoRefusal);
        Assert.Equal(ReminderStatus.Done, store.Reminder(row.Id)!.Status);
        store.Redo();
        Assert.Null(store.UndoRefusal);
        Assert.Contains(store.PanelDue, r => r.Id == row.Id);
        await store.AutomaticDrain;
        Assert.Single(fake.Launches);
    }

    [Fact]
    public void TheDemoRefusesAReminderThatMovedToo()
    {
        var clock = new Clock();
        using var store = Fixtures.EmptyStore(clock);
        var row = new Reminder("abcd0001", "Example", clock.Now, clock.Now, "user") { Action = ReminderAction.New };
        store.Change(null, list => list.Add(row));
        var shown = store.Reminder(row.Id);
        var moved = row with { DueAt = clock.Now.Plus(120) };
        store.File.Mutate(data => data.Reminders = [moved]);
        Assert.Null(store.Run(row.Id, shown: shown));
        Assert.Equal(moved, store.Reminder(row.Id));
        Assert.Empty(store.Failures);
        Assert.Null(store.Run(row.Id));
        Assert.Single(store.Failures);
    }

    [Fact]
    public async Task ACutOffRunCountsForTheLastSlot()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = MinuteRepeat(folder, clock, 0);
        var file = Seed(folder, row);
        var fake = Running(folder, (_, _) => new TaskCompletionSource<(string?, string)>().Task);
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            clock.Now = row.DueAt;
            store.Tick();
            Assert.Single(fake.Launches);
        }
        fake.OnLaunch = null;
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        Assert.Contains("result", after.Failures[row.Id].Message);
        clock.Now = row.DueAt.Plus(60);
        after.Tick();
        await after.AutomaticDrain;
        Assert.Single(fake.Launches);
        Assert.Null(after.Reminder(row.Id)!.Repeating);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id && r.DueAt == row.DueAt);
    }

    [Fact]
    public async Task AnOlderRunMarkDoesNotHideACutOffRun()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = MinuteRepeat(folder, clock, null);
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = Running(folder, (_, _) => gate.Task);
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            clock.Now = row.DueAt;
            store.Tick();
            Cli(file, folder, clock, "edit", row.Id, "--prompt", "Changed");
            gate.SetResult((null, ""));
            await store.AutomaticDrain;
            gate = new();
            clock.Now = row.DueAt.Plus(60);
            store.Tick();
            Assert.Equal(new[] { row.DueAt, clock.Now }, fake.Launches.Select(call => call.Reminder.DueAt));
            Assert.True(file.Load().Runs.Blocks(store.Reminder(row.Id)!));
            Cli(file, folder, clock, "snooze", row.Id, "--in", "10m");
            Cli(file, folder, clock, "dismiss", row.Id);
        }
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        Cli(file, folder, clock, "reopen", row.Id);
        clock.Now = clock.Now.Plus(1);
        after.Tick();
        Assert.Equal(2, fake.Launches.Count);
        Assert.Contains("result", after.Failures[row.Id].Message);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedRetryKeepsTheEarlierCutOffRun(bool snoozed)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = Running(folder, (_, _) => gate.Task);
        using (var first = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            first.Start();
            Assert.Single(fake.Launches);
        }

        gate = new();
        using (var store = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Contains("result", store.Failures[row.Id].Message);
            if (snoozed) Cli(file, folder, clock, "snooze", row.Id, "--in", "10m");
            else Assert.Null(store.Save(row.Id, r => r with { DueAt = row.DueAt.Plus(1200) }));
            store.Tick();
            var retry = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
            if (snoozed) Assert.True(store.Close([row.Id], ReminderStatus.Dismissed));
            else
            {
                store.Undo();
                Assert.Null(store.UndoRefusal);
            }
            gate.SetResult(("Example failure", ""));
            Assert.Equal("Example failure", await retry);
            if (snoozed) Cli(file, folder, clock, "reopen", row.Id);
            clock.Now = row.DueAt.Plus(60);
            store.Tick();
            await store.AutomaticDrain;
            Assert.Equal(2, fake.Launches.Count);
        }
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Equal(2, fake.Launches.Count);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id && r.DueAt == row.DueAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoDuringARunKeepsItAfterRestart(bool reopened)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var fake = Running(folder, (_, _) => new TaskCompletionSource<(string?, string)>().Task);
        using (var store = fake.Store(file, clock, home: folder.Path))
        {
            store.Start();
            if (reopened)
            {
                Cli(file, folder, clock, "snooze", row.Id, "--in", "10m");
                Cli(file, folder, clock, "done", row.Id);
                store.Tick();
                Assert.True(store.Reopen([row.Id]));
            }
            Assert.NotNull(store.Run(row.Id));
            if (!reopened)
            {
                Cli(file, folder, clock, "snooze", row.Id, "--in", "10m");
                store.Tick();
                Assert.True(store.Close([row.Id], ReminderStatus.Dismissed));
            }
            store.Undo();
            if (reopened) Assert.Contains("changed elsewhere", store.UndoRefusal);
            else Assert.Null(store.UndoRefusal);
            Assert.Equal(ReminderStatus.Scheduled, store.Reminder(row.Id)!.Status);
        }

        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        Cli(file, folder, clock, "dismiss", row.Id);
        Cli(file, folder, clock, "reopen", row.Id);
        after.Tick();
        Assert.Single(fake.Launches);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosingAnInterruptedReminderKeepsItsClaimAfterRestart(bool done)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var fake = Running(folder, (_, _) => new TaskCompletionSource<(string?, string)>().Task);
        using (var first = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            first.Start();
            Assert.Single(fake.Launches);
        }
        using (var store = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Contains("result", store.Failures[row.Id].Message);
            Assert.True(store.Close([row.Id], done ? ReminderStatus.Done : ReminderStatus.Dismissed));
        }
        Cli(file, folder, clock, "reopen", row.Id);
        Cli(file, folder, clock, "snooze", row.Id, "--in", "10m");
        Cli(file, folder, clock, "dismiss", row.Id);
        Cli(file, folder, clock, "reopen", row.Id);

        var later = new ModelFakes();
        using var after = later.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Empty(later.Launches);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id);
    }

    [Fact]
    public async Task AFailedRetryAtTheSameFireKeepsTheInterruptedRun()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var fake = Running(folder, (_, _) => new TaskCompletionSource<(string?, string)>().Task);
        using (var first = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            first.Start();
            Assert.Single(fake.Launches);
        }
        fake.OnLaunch = (_, _) => Task.FromResult<(string?, string)>(("Example failure", ""));
        using (var store = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Contains("result", store.Failures[row.Id].Message);
            Assert.Equal("Example failure", await Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id)));
        }
        Cli(file, folder, clock, "snooze", row.Id, "--in", "10m");
        Cli(file, folder, clock, "dismiss", row.Id);
        Cli(file, folder, clock, "reopen", row.Id);
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Equal(2, fake.Launches.Count);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id);
        var record = file.Load().Runs;
        Assert.Equal(RunRecord.Result.Unknown, Assert.Single(record.Runs).Result);
        Assert.True(record.Blocks(after.Reminder(row.Id)!));
    }

    [Fact]
    public async Task ChangingThenClosingARunningReminderKeepsItsRun()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = Running(folder, (_, _) => gate.Task);
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Single(fake.Launches);
            Assert.Null(store.Save(row.Id, r => r with { Prompt = "Edited" }));
            Assert.True(store.Close([row.Id], ReminderStatus.Dismissed));
            gate.SetResult((null, ""));
            await store.AutomaticDrain;
        }
        Cli(file, folder, clock, "reopen", row.Id);
        Cli(file, folder, clock, "snooze", row.Id, "--in", "10m");
        Cli(file, folder, clock, "dismiss", row.Id);
        Cli(file, folder, clock, "reopen", row.Id);
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Single(fake.Launches);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id && r.Prompt == "Edited");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopeningKeepsAnEarlyRunOfTheSameSnooze(bool legacy)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var until = clock.Now.Plus(3600);
        Cli(file, folder, clock, "snooze", row.Id, "--at", until.Iso());
        var fake = new ModelFakes();
        using (var store = fake.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Null(await Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id)));
            Assert.Equal(until, Assert.Single(fake.Launches).Reminder.FireAt);
        }
        if (legacy)
            file.Mutate(data => data.Reminders = [Assert.Single(data.Reminders) with { HandledAt = null }]);

        Cli(file, folder, clock, "reopen", row.Id);
        Cli(file, folder, clock, "snooze", row.Id, "--in", "10m");
        Cli(file, folder, clock, "dismiss", row.Id);
        Cli(file, folder, clock, "reopen", row.Id);
        Cli(file, folder, clock, "snooze", row.Id, "--at", until.Iso());
        clock.Now = until;
        var later = new ModelFakes();
        using var after = later.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Empty(later.Launches);
        Assert.Contains(after.PanelDue, r => r.Id == row.Id && r.FireAt == until);
        Assert.True(file.Load().Runs.Blocks(after.Reminder(row.Id)!));
    }

    [Fact]
    public async Task ReturningToAnEarlierSnoozeKeepsItsRun()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var fake = new ModelFakes();
        var until = clock.Now.Plus(3600);
        foreach (var fire in new[] { until, clock.Now.Plus(600) })
        {
            Cli(file, folder, clock, "snooze", row.Id, "--at", fire.Iso());
            using var store = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
            store.Start();
            Assert.Null(await store.Run(row.Id)!);
            Cli(file, folder, clock, "reopen", row.Id);
        }
        Cli(file, folder, clock, "snooze", row.Id, "--at", until.Iso());
        clock.Now = until;
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.DoesNotContain(fake.Launches, x => x.Request.Automatic);
        var record = file.Load().Runs;
        Assert.True(record.Blocks(after.Reminder(row.Id)!));
        Assert.Equal([until, row.DueAt.Plus(600)], record.Runs.Select(run => run.Fire!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopeningAReminderFromAnOlderVersionKeepsItsRun(bool moved)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        // 0.7.0 launched at its due time and then reopened, retaining launchedAt and handledAt.
        var row = (Row(folder, clock) with { HandledAt = clock.Now }).Launched(null, clock.Now, true).ClearAgentMarks() with
        { Status = ReminderStatus.Scheduled, ClosedAt = null, ClosedBy = "" };
        var file = Seed(folder, row);
        if (moved)
        {
            var due = clock.Now.Plus(60);
            Cli(file, folder, clock, "edit", row.Id, "--at", due.Iso());
            clock.Now = due;
        }
        Cli(file, folder, clock, "snooze", row.Id, "--in", "1h");
        Cli(file, folder, clock, "dismiss", row.Id);
        Cli(file, folder, clock, "reopen", row.Id);
        var fake = new ModelFakes();
        using var store = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        store.Start();
        await store.AutomaticDrain;
        if (moved) Assert.Equal(clock.Now, Assert.Single(fake.Launches).Reminder.DueAt);
        else Assert.Empty(fake.Launches);
    }

    [Fact]
    public async Task TheRecordKeepsAnObservedLaunchAfterAnOlderSaveDropsTheMark()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        Assert.False(File.Exists(file.RunRecordPath));
        using (var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            await store.AutomaticDrain;
        }
        Cli(file, folder, clock, "reopen", row.Id);
        Cli(file, folder, clock, "snooze", row.Id, "--in", "1h");
        Cli(file, folder, clock, "dismiss", row.Id);
        Cli(file, folder, clock, "reopen", row.Id);
        var fake = new ModelFakes();
        using var after = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.Start();
        await after.AutomaticDrain;
        Assert.Empty(fake.Launches);
        Assert.True(file.Load().Runs.Blocks(after.Reminder(row.Id)!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AFailedStartOnlySpendsASkippedSlotIfItRanBefore(bool previouslyRan) =>
        CheckFailedRepeatStart(1, previouslyRan);

    internal static async Task CheckFailedRepeatStart(int finishLateBy, bool previouslyRan)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = MinuteRepeat(folder, clock, 1);
        var file = Seed(folder, row);
        if (previouslyRan) RecordRun(file, row, row.DueAt);
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        var earlier = row.DueAt.Plus(-60);
        Assert.Null(store.Save(row.Id, x => x with { DueAt = earlier }));
        gate.SetResult(("Could not start", ""));
        Assert.Equal("Could not start", await run);
        Assert.Equal(previouslyRan, file.Load().Runs.IsSpent(row));
        Assert.Equal(previouslyRan ? [row.DueAt] : Array.Empty<DateTimeOffset>(), file.Load().Runs.SpentSlots(store.Reminder(row.Id)!, row.DueAt.Plus(60), TimeZoneInfo.Utc));
        gate = new();
        clock.Now = earlier.Plus(59);
        store.Tick();
        Assert.Equal(2, fake.Launches.Count);
        clock.Now = row.DueAt.Plus(finishLateBy);
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        if (previouslyRan) Assert.DoesNotContain(store.Reminders, r => r.Status == ReminderStatus.Scheduled);
        else Assert.Contains(store.Reminders, r => r.Status == ReminderStatus.Scheduled && r.DueAt == row.DueAt.Plus(60));
    }

    [Fact]
    public Task ARepeatCountsARunBeforeItsSnoozeEnds() => CheckRepeatSnoozedPastItsRun(10);

    internal static async Task CheckRepeatSnoozedPastItsRun(int snoozePastSlot)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = MinuteRepeat(folder, clock, 1);
        var file = Seed(folder, row);
        var fake = new ModelFakes();
        using var store = fake.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        await MoveAwayDuringRun(store, fake, row, row.DueAt.Plus(-60));
        clock.Now = row.DueAt.Plus(-60);
        Cli(file, folder, clock, "snooze", row.Id, "--at", row.DueAt.Plus(snoozePastSlot).Iso());
        var snoozed = Assert.Single(file.Load().Reminders);
        Assert.Equal([row.DueAt], file.Load().Runs.SpentSlots(snoozed, row.DueAt.Plus(60), TimeZoneInfo.Utc));
        clock.Now = row.DueAt.Plus(60);
        store.Tick();
        await store.AutomaticDrain;
        clock.Now = row.DueAt.Plus(120);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(2, fake.Launches.Count);
    }

    [Fact]
    public Task UndoOfDismissKeepsAnInterruptedFinalRun() => CheckUndoOfInterruptedFinalRun(60);

    internal static async Task CheckUndoOfInterruptedFinalRun(int afterDue)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = MinuteRepeat(folder, clock, 0);
        var file = Seed(folder, row);
        clock.Now = row.DueAt;
        var fake = Running(folder, (_, _) => new TaskCompletionSource<(string?, string)>().Task);
        using (var first = fake.Store(file, clock, prefs: On(), home: folder.Path)) first.Start();
        Assert.Single(fake.Launches);
        fake.OnLaunch = null;
        using var store = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Contains("result", store.Failures[row.Id].Message);
        Assert.True(store.Close([row.Id], ReminderStatus.Dismissed));
        clock.Now = row.DueAt.Plus(afterDue);
        store.Undo();
        Assert.Null(store.UndoRefusal);
        clock.Now = row.DueAt.Plus(120);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Single(fake.Launches);
        Assert.Equal(row.DueAt, Assert.Single(store.PanelDue).DueAt);
    }

    [Fact]
    public async Task UndoOfAutoOffAfterTheDueTimeWaitsForAClick()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = MinuteRepeat(folder, clock, 1);
        var fake = new ModelFakes();
        using var store = fake.Store(Seed(folder, row), clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Null(store.Save(row.Id, x => x with { Auto = false }));
        clock.Now = row.DueAt.Plus(0.2);
        store.Undo();
        await store.AutomaticDrain;
        Assert.Empty(fake.Launches);
    }

    [Fact]
    public async Task RepeatedFailuresKeepTheOriginalClaimUntilARetrySucceeds()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var fake = Running(folder, (_, _) => new TaskCompletionSource<(string?, string)>().Task);
        using (var first = fake.Store(file, clock, prefs: On(), home: folder.Path)) first.Start();
        var original = Assert.Single(file.Load().Runs.Runs).Id;
        fake.OnLaunch = (_, _) => Task.FromResult<(string?, string)>(("failed", ""));
        using var store = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        store.Start();
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal("failed", await store.Run(row.Id)!);
            store.Tick();
            Assert.Equal(original, Assert.Single(file.Load().Runs.Runs).Id);
        }
        fake.OnLaunch = null;
        Assert.Null(await store.Run(row.Id)!);
        Assert.Equal(6, fake.Launches.Count);
        Assert.DoesNotContain(store.File.Load().Runs.Runs, run => run.Result is RunRecord.Result.Waiting or RunRecord.Result.Started);
    }

    [Fact]
    public void FollowSeriesCountsOnlyScheduledRunsAcrossClockChanges()
    {
        using var folder = new TestFolder();
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        foreach (var day in new[] {new DateTime(2026, 3, 7, 2, 30, 0), new DateTime(2026, 10, 31, 1, 30, 0)})
        foreach (var schedule in new Repeat.Rule[] {Repeat.Every("1d"), Repeat.Every("1h"), new Repeat.Rule.Cron(new Cron("30 1,2 * * *"))})
        foreach (var left in new long?[] { null, 0, 1, 2, 3 })
        foreach (var early in new[] { false, true })
        {
            var due = Dates.FromWall(day, zone);
            var repeat = new Repeat(schedule, Left: left);
            var ran = repeat.Next(due, due, zone)!.Value;
            var now = early ? due.Plus(-60) : ran.Plus(1);
            var row = Row(folder, new Clock()) with { DueAt = due, Repeating = repeat };
            List<Reminder> list = [row.Closed(ReminderStatus.Done, "user", now)];
            Dictionary<string, string> map = [];
            var record = new RunRecord().Begin(row with { DueAt = ran.Plus(-1) }, RunRecord.Actor.User, RunRecord.Result.Ran, now, out _)
                .Begin(row with { DueAt = ran }, RunRecord.Actor.User, RunRecord.Result.Ran, now, out _);
            Reminder.FollowSeries(list, now, zone, successors: map, runs: record);
            var spent = early ? 1 : 2;
            Assert.Equal(left < spent ? 1 : 2, list.Count);
            Assert.Equal(list.Count - 1, map.Count);
            if (list.Count == 2)
            {
                Assert.Equal(left - spent, list[1].Repeating!.Left);
                Assert.Equal(row.Id, map[list[1].Id]);
                if (early) Assert.True(record.Follow(list[1].Id, row.Id).Blocks(list[1]));
            }
        }
    }

    [Fact]
    public Task ASuccessfulRetryLetsTheNextSnoozeRun() => CheckRetryAfterSnoozing(600);

    internal static async Task CheckRetryAfterSnoozing(int firstSnooze)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var fake = Running(folder, (_, _) => new TaskCompletionSource<(string?, string)>().Task);
        using (var first = fake.Store(file, clock, prefs: On(), home: folder.Path)) first.Start();
        fake.OnLaunch = (_, _) => Task.FromResult<(string?, string)>(("failed", ""));
        using (var store = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Contains("result", store.Failures[row.Id].Message);
            Assert.True(store.Snooze([row.Id], clock.Now.Plus(firstSnooze)));
            Assert.Equal("failed", await store.Run(row.Id)!);
            fake.OnLaunch = null;
            Assert.Null(await store.Run(row.Id)!);
            Assert.Equal(ReminderStatus.Done, store.Reminder(row.Id)!.Status);
        }
        Cli(file, folder, clock, "reopen", row.Id);
        Cli(file, folder, clock, "snooze", row.Id, "--in", "1h");
        clock.Now = clock.Now.Plus(3600);
        using var next = fake.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        next.Start();
        await next.AutomaticDrain;
        Assert.Equal(4, fake.Launches.Count);
    }

    private static ModelFakes Running(TestFolder folder, Func<Reminder, LaunchRequest, Task<(string?, string)>> launch) =>
        new() { OnLaunch = (row, request) =>
        {
            request.Confirm?.Invoke();
            Assert.True(Files.Claim(AgentRun.StartedPath(folder["runs"], request.RunID!)));
            return launch(row, request);
        } };

    private static Reminder MinuteRepeat(TestFolder folder, Clock clock, long? left) =>
        Row(folder, clock) with
        {
            DueAt = clock.Now.Plus(120), Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: left),
        };

    private static void Cli(ReminderStore file, TestFolder folder, Clock clock, params string[] args)
    {
        var result = CLI.Run(args, new(file.Path), folder.Env(), clock.Now, calendar: TimeZoneInfo.Utc);
        Assert.True(result.Status == 0, result.Error);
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
        Assert.Equal(clock.Now, Assert.Single(after.PanelDue).HandledAt);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Contains(row.DueAt, RunTimes(file, row));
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
        Assert.True(store.File.Load().Runs.Blocks(store.Reminder(row.Id)!));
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
            Assert.True(file.Load().Runs.Blocks(store.Reminder(next.Id)!));
            RecordRun(file, next, remembered);
            store.Undo();
            Assert.Null(store.UndoRefusal);
        }

        var restored = Assert.Single(file.Load().Reminders);
        Assert.Equal(row.Id, restored.Id);
        Assert.Equal(row.Status, restored.Status);
        Assert.Null(restored.HandledAt);
        Assert.False(file.Load().Runs.Blocks(restored));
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
        Assert.Equal(new[] { row.DueAt, successorTime, remembered }, RunTimes(file, row));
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
            Assert.Contains(row.DueAt, RunTimes(file, row));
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
        Assert.Contains(row.DueAt, RunTimes(file, row));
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
        Assert.Contains(row.DueAt, RunTimes(file, row));
        clock.Now = row.DueAt.Plus(5);
        gate.SetResult((null, ""));
        Assert.Null(await run);
        await after.AutomaticDrain;

        Assert.Equal(later, Assert.Single(next.Launches).Reminder.DueAt);
        var panel = Assert.Single(after.PanelDue);
        Assert.Contains(row.DueAt, RunTimes(file, row));
        Assert.Equal(row.DueAt, panel.DueAt);
        Assert.Contains(later, RunTimes(file, row));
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
            Assert.Null(closed.HandledAt);
            Assert.Contains(row.DueAt, RunTimes(file, row));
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
        Assert.Contains(row.DueAt, RunTimes(file, row));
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
        var first = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        if (!started) first.Prepare = (_, _) => gate.Task;
        using (var store = first.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Null(store.Save(row.Id, r => r with { Prompt = "Edited" }));
            clock.Now = row.DueAt;
            store.Tick();
            Assert.Equal("Edited", store.Reminder(row.Id)!.Prompt);
            Assert.Equal(started ? RunRecord.Result.Started : RunRecord.Result.Waiting, Assert.Single(file.Load().Runs.Runs).Result);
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
        Assert.Equal(started && left == 0 ? row.DueAt : clock.Now, panel.DueAt);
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
        Assert.Contains(row.DueAt, RunTimes(file, row));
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
            Assert.Contains(row.DueAt, RunTimes(file, row));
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
        Assert.True(file.Load().Runs.Blocks(Assert.Single(reopened.PanelDue)));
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
        Assert.True(file.Load().Runs.Blocks(Assert.Single(reopened.PanelDue)));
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
        Assert.True(store.File.Load().Runs.Blocks(Assert.Single(store.PanelDue)));
        Assert.DoesNotContain(store.File.Load().Runs.Runs, run => run.Result is RunRecord.Result.Waiting or RunRecord.Result.Started);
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
        Assert.Contains(row.DueAt, RunTimes(file, row));
        store.Redo();
        Assert.Null(store.UndoRefusal);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(snooze, saved.FireAt);
        Assert.False(file.Load().Runs.Blocks(saved));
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
        Assert.Contains(row.DueAt, RunTimes(file, row));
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
        Assert.True(file.Load().Runs.IsSpent(r));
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
        var fakes = new ModelFakes { CommandStarts = status is not null, OnCommand = (_, _, _) =>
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
        Assert.Equal(counts, file.Load().Runs.IsSpent(r));
        fakes.CommandStarts = true;

        foreach (var at in new[] { r.FireAt, r.FireAt.Plus(3600) })
        {
            clock.Now = at;
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Equal(counts ? 1 : 2, calls);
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
        Assert.True(file.Load().Runs.IsSpent(r));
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
        var failed = during == "failed start";
        Assert.Equal(!failed, file.Load().Runs.IsSpent(row));
        using var again = next.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        again.Start();
        Move(again, row.DueAt);
        clock.Now = row.DueAt;
        again.Tick();
        await again.AutomaticDrain;
        if (failed) Assert.Equal(row.Id, Assert.Single(next.Launches).Reminder.Id);
        else
        {
            Assert.Empty(next.Launches);
            Assert.Equal(row.Id, Assert.Single(again.PanelDue).Id);
        }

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
            Assert.Contains(moved, RunTimes(file, row));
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
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var moved = row.DueAt.Plus(480);
        var file = Seed(folder, row);
        RecordRun(file, row, earlier);
        using var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.Null(store.Save(row.Id, r => r with { DueAt = moved }));
        RecordRun(file, row, row.DueAt);
        store.Undo();
        Assert.Null(store.UndoRefusal);
        var restored = Assert.Single(file.Load().Reminders);
        Assert.True(file.Load().Runs.Blocks(restored));
        Assert.Equal(new[] { earlier, row.DueAt }, RunTimes(file, row));
        store.Redo();
        Assert.Null(store.UndoRefusal);
        var redone = Assert.Single(file.Load().Reminders);
        Assert.Equal(moved, redone.DueAt);
        Assert.Equal(new[] { earlier, row.DueAt }, RunTimes(file, row));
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
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, row);
        RecordRun(file, row, clock.Now.Plus(240));
        using var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var id = Assert.IsType<string>(store.Add(row));
        Assert.DoesNotContain(file.Load().Runs.Runs, run => run.Reminder == id);
        Assert.DoesNotContain(id, file.Load().Runs.Series.Keys);
        Assert.Equal(clock.Now.Plus(240), Assert.Single(RunTimes(file, row)));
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
    public async Task CleanUpKeepsOtherFilesAndTheRecordOutlivesTheOldMarkers()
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
        Assert.True(File.Exists(other) && !File.Exists(started),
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
    public void UndoAndRedoKeepAgentMarksOnTheFireThatReceivedThem()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { DueAt = clock.Now.Plus(120) };
        var file = Seed(folder, row);
        var moved = row.DueAt.Plus(60);
        var fakes = new ModelFakes();
        using var store = fakes.Store(file, clock, home: folder.Path);
        store.Start();
        Assert.Null(store.Save(row.Id, r => r with { DueAt = moved }));
        clock.Now = moved;
        store.Tick();
        Cli(file, folder, clock, "seen", row.Id, "--note", "Seen at the moved time");
        store.Tick();
        store.SetPreference(LaunchSettings.Key.AllowAutomaticRuns, true);
        store.Undo();
        var restored = Assert.Single(store.PanelDue);
        Assert.Equal(row.DueAt, restored.DueAt);
        Assert.Null(restored.SeenAt);
        Assert.Empty(fakes.Launches);
        store.Redo();
        var redone = store.Reminder(row.Id)!;
        Assert.Equal(moved, redone.DueAt);
        Assert.Equal(moved, redone.SeenAt);
        Assert.Equal("Seen at the moved time", redone.AgentNote);
        Assert.Empty(fakes.Launches);
    }

    [Theory]
    [InlineData(0, 1, null)]
    [InlineData(1, 0, "missed")]
    [InlineData(2, 0, "missed")]
    [InlineData(3, 0, "unknown")]
    public async Task RestartAtEachWriteAndHandoff(int point, int automatic, string? interrupted)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock) with { Push = true };
        var file = Seed(folder, row);
        var before = File.ReadAllBytes(file.Path!);
        if (point != 0)
        {
            byte[]? afterRuns = null;
            file.BeforeReplacingReminders = () => afterRuns = File.ReadAllBytes(file.RunRecordPath!);
            file.Mutate(data =>
            {
                data.Runs = data.Runs.Begin(row, RunRecord.Actor.App, RunRecord.Result.Waiting, clock.Now, out _);
                data.Reminders = [row with { HandledAt = clock.Now }];
            });
            file.BeforeReplacingReminders = null;
            if (point == 1)
            {
                // The record reached disk. The following reminders.json replacement did not.
                File.WriteAllBytes(file.Path!, before);
                Assert.Equal(afterRuns, File.ReadAllBytes(file.RunRecordPath!));
            }
            else if (point == 3)
                file.Mutate(data => data.Runs = data.Runs.End(Assert.Single(data.Runs.Runs).Id, RunRecord.Result.Started));
        }
        var fakes = new ModelFakes();
        using var after = fakes.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        after.PopupPrefs = after.PopupPrefs.Set(PopupPrefs.Kind.Due, agent: null, false);
        after.Start();
        await after.AutomaticDrain;
        Assert.Equal(automatic, fakes.Launches.Count);
        if (interrupted is { } result)
        {
            var recovered = file.Load().Runs;
            Assert.Contains(recovered.Runs, run => run.Result.Raw() == result);
            Assert.Equal(row.Id, Assert.Single(after.PanelDue).Id);
            Assert.True(after.Failures.ContainsKey(row.Id));
            if (point == 1) Assert.Contains(fakes.Announcements, text => text.Contains("List of Runs Was Lost", StringComparison.Ordinal));
            Assert.Null(await Assert.IsAssignableFrom<Task<string?>>(after.Run(row.Id)));
            Assert.False(after.ResultPending(row.Id));
        }
    }

    [Fact]
    public async Task RecoveryWaitsForABusyRecordAndThenShowsTheInterruption()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        file.Mutate(data => data.Runs = data.Runs.Begin(row, RunRecord.Actor.App, RunRecord.Result.Started, clock.Now, out _));
        var fakes = new ModelFakes();
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        using (Files.Lock(file.RunRecordPath!, TimeSpan.Zero))
        {
            store.Start();
            Assert.Empty(fakes.Launches);
            Assert.Equal(row.Id, Assert.Single(store.PanelDue).Id);
            Assert.DoesNotContain(row.Id, store.Failures.Keys);
        }
        store.Tick();
        await store.AutomaticDrain;
        Assert.Empty(fakes.Launches);
        Assert.Equal(RunRecord.Result.Unknown, Assert.Single(file.Load().Runs.Runs).Result);
        Assert.Contains("result was known", store.Failures[row.Id].Message);
    }

    [Fact]
    public async Task AFailedHandoffSaveLeavesTheExactEntryWaitingForTheNextTick()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var fakes = new ModelFakes();
        var prepared = new TaskCompletionSource();
        var handedOff = 0;
        fakes.Prepare = (_, _) => prepared.Task;
        fakes.OnLaunch = (_, request) =>
        {
            request.Confirm?.Invoke();
            handedOff++;
            return Task.FromResult<(string?, string)>((null, ""));
        };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var waiting = Assert.Single(file.Load().Runs.Runs);
        Assert.Equal(RunRecord.Result.Waiting, waiting.Result);
        using (Files.Lock(file.RunRecordPath!, TimeSpan.Zero))
        {
            prepared.SetResult();
            await store.AutomaticDrain;
            Assert.Equal(0, handedOff);
        }
        Assert.Equal(waiting, Assert.Single(file.Load().Runs.Runs));
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(1, handedOff);
        Assert.Equal(waiting with { Result = RunRecord.Result.Ran }, Assert.Single(file.Load().Runs.Runs));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiskFullAtHandoffOrResultRecoversOnTick(bool atResult)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var prepared = new TaskCompletionSource();
        var result = new TaskCompletionSource<(string?, string)>();
        var starts = 0;
        var fakes = new ModelFakes
        {
            Prepare = (_, _) => prepared.Task,
            OnLaunch = (_, request) =>
            {
                request.Confirm?.Invoke();
                starts++;
                return result.Task;
            },
        };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.PopupPrefs = store.PopupPrefs.Set(PopupPrefs.Kind.Due, agent: null, false);
        store.Start();
        var waiting = Assert.Single(file.Load().Runs.Runs);
        if (atResult) prepared.SetResult();
        file.BeforeWritingRunRecord = () => throw new IOException("Example disk full", unchecked((int)0x80070070));
        if (atResult) result.SetResult((null, ""));
        else prepared.SetResult();
        await store.AutomaticDrain;
        Assert.Null(file.Failure);
        Assert.Contains("Example disk full", file.Busy);
        Assert.Equal(row.Id, Assert.Single(store.PanelDue).Id);
        Assert.Equal(atResult, store.ResultPending(row.Id));
        Assert.Equal(atResult ? 1 : 0, starts);

        file.BeforeWritingRunRecord = null;
        result.TrySetResult((null, ""));
        store.Tick();
        await store.AutomaticDrain;
        store.Tick();
        Assert.Equal(1, starts);
        Assert.Equal(ReminderStatus.Done, store.Reminder(row.Id)!.Status);
        Assert.Equal(waiting with { Result = RunRecord.Result.Ran }, Assert.Single(file.Load().Runs.Runs));
        Assert.False(store.ResultPending(row.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedTurnGivesUpOnlyAfterThreeUnreadableSettingsTicks(bool brief)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Row(folder, clock);
        var file = Seed(folder, row);
        var prefs = Prefs.File(folder["settings.json"]);
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
        var prepared = new TaskCompletionSource();
        var fakes = new ModelFakes
        {
            Prepare = (_, _) => prepared.Task,
            OnLaunch = (_, request) =>
            {
                request.Confirm?.Invoke();
                return Task.FromResult<(string?, string)>((null, ""));
            },
        };
        using var store = fakes.Store(file, clock, prefs: prefs, home: folder.Path);
        store.Start();
        var waiting = Assert.Single(file.Load().Runs.Runs);
        using (brief ? Files.Lock(folder["settings.json"], TimeSpan.Zero) : null)
        {
            if (!brief) folder.Write("{", "settings.json");
            prepared.SetResult();
            await store.AutomaticDrain;
            for (var tick = 0; tick < (brief ? 1 : 2); tick++)
            {
                store.Tick();
                Assert.Equal(waiting, Assert.Single(file.Load().Runs.Runs));
                Assert.Empty(store.PanelDue);
            }
        }
        store.Tick();
        await store.AutomaticDrain;
        if (!brief)
        {
            Assert.Empty(file.Load().Runs.Runs);
            Assert.Equal(row.Id, Assert.Single(store.PanelDue).Id);
            Assert.Null(await Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id)));
            Assert.False(fakes.Launches.Last().Request.Automatic);
        }
        else Assert.Equal(waiting with { Result = RunRecord.Result.Ran }, Assert.Single(file.Load().Runs.Runs));
        Assert.Equal(ReminderStatus.Done, store.Reminder(row.Id)!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoringAChildAfterAnotherCopyPrunedItsLink(bool redo)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var parent = MinuteRepeat(folder, clock, 1);
        var file = Seed(folder, parent);
        using var store = new ModelFakes().Store(file, clock, home: folder.Path);
        store.Start();
        Assert.True(store.Close([parent.Id], ReminderStatus.Done));
        var child = Assert.Single(store.Reminders, r => r.Id != parent.Id);
        if (redo) store.Undo();
        else Assert.True(store.Delete([child.Id]));
        using (var second = new ModelFakes().Store(new(file.Path), clock, home: folder.Path)) second.Start();
        Assert.DoesNotContain(child.Id, file.Load().Runs.Series.Keys);
        if (redo) store.Redo();
        else store.Undo();
        Assert.NotNull(store.Reminder(child.Id));
        Assert.Equal(parent.Id, file.Load().Runs.Root(child.Id));
    }

    [Fact]
    public async Task NoOrderOfActionsRunsAPlannedTimeTwiceInALimitedSeries()
    {
        var seeds = int.TryParse(Environment.GetEnvironmentVariable("RUN_ONCE_SEEDS"), out var count) ? count : 80;
        var first = int.TryParse(Environment.GetEnvironmentVariable("RUN_ONCE_FIRST"), out var start) ? start : 0;
        for (var seed = first; seed < first + seeds; seed++)
        {
            using var folder = new TestFolder();
            var clock = new Clock();
            var random = new Random(seed);
            var minutes = seed % 2 == 0;
            var period = minutes ? 60 : 3600;
            long? limit = seed % 5 == 4 ? null : seed % 5 + 1;
            var row = Row(folder, clock) with
            {
                DueAt = clock.Now.Plus(period),
                Repeating = new(minutes ? new Repeat.Rule.Cron(new Cron("* * * * *")) : Repeat.Every("1h"), Left: limit - 1),
            };
            var file = Seed(folder, row);
            var fakes = new ModelFakes();
            var spent = new HashSet<DateTimeOffset>();
            var automatic = new HashSet<(DateTimeOffset, DateTimeOffset)>();
            var story = new List<string>();
            var active = new Dictionary<string, (Reminder Row, bool Automatic, TaskCompletionSource<(string?, string)> Answer)>();
            fakes.OnLaunch = (r, request) =>
            {
                request.Confirm?.Invoke();
                if (request.Automatic)
                    Assert.DoesNotContain((r.DueAt, r.FireAt), automatic);
                var answer = new TaskCompletionSource<(string?, string)>();
                active.Add(r.Id, (r, request.Automatic, answer));
                story.Add($"{(request.Automatic ? "automatic" : "click")} {r.DueAt:HH:mm:ss}/{r.FireAt:HH:mm:ss}");
                return answer.Task;
            };
            var model = fakes.Store(file, clock, prefs: On(), home: folder.Path);
            model.Start();
            string Story() => $"seed {seed}, --times {limit}, {string.Join(", ", story)}";
            void Keep(Reminder r, bool byItself)
            {
                spent.Add(r.DueAt);
                if (byItself) Assert.True(automatic.Add((r.DueAt, r.FireAt)), Story());
            }
            int SpentBefore(Reminder old, DateTimeOffset next) => spent.Concat(active.Values.Select(run => run.Row.DueAt))
                .Distinct().Count(time => time > old.DueAt && time < next &&
                    old.Repeating!.Latest(old.DueAt, time, TimeZoneInfo.Utc) == time);
            void CheckSuccessor(Reminder old, HashSet<string> before)
            {
                if (old.Repeating is not { } repeat) return;
                var next = repeat.Next(old.DueAt, clock.Now, TimeZoneInfo.Utc);
                var left = next is { } time ? repeat.Left - 1 - SpentBefore(old, time) : null;
                var added = model.Reminders.Where(r => !before.Contains(r.Id)).ToArray();
                if (next is null || left < 0) Assert.Empty(added);
                else
                {
                    var child = Assert.Single(added);
                    Assert.True(child.DueAt == next && child.Repeating == repeat with { Left = left }, Story());
                }
            }
            (DateTimeOffset Due, Repeat? Repeat) ExpectedAfterHandling(Reminder old)
            {
                var repeat = old.Repeating!;
                var due = old.DueAt;
                var left = repeat.Left;
                if (old.FireAt <= clock.Now && repeat.Latest(due, clock.Now, TimeZoneInfo.Utc) is { } latest && latest > old.FireAt)
                {
                    var passed = spent.Where(time => time > due && time < latest &&
                        repeat.Latest(due, time, TimeZoneInfo.Utc) == time).Order().ToArray();
                    if (spent.Contains(due)) left--;
                    if (!(left < 0))
                    {
                        due = left is { } remaining && remaining < passed.Length ? passed[remaining] : latest;
                        left -= passed.Length;
                    }
                }
                return (due, left < 0 ? null : repeat with { Left = left });
            }

            void CheckLiveRepeat(string id, (DateTimeOffset Due, Repeat? Repeat) expected)
            {
                var r = model.Reminder(id);
                Assert.True(r?.Status == ReminderStatus.Scheduled && (r.DueAt, r.Repeating) == expected, Story());
            }

            void CheckTick()
            {
                var expected = model.Reminders.Where(r => r.Status == ReminderStatus.Scheduled &&
                    !model.Launching.Contains(r.Id) && !model.WaitingForTurn(r) && r.Repeating is not null)
                    .ToDictionary(r => r.Id, ExpectedAfterHandling);
                model.Tick();
                foreach (var (id, expectation) in expected) CheckLiveRepeat(id, expectation);
            }

            try
            {
                clock.Now = row.DueAt;
                CheckTick();
                for (var step = 0; step < 24; step++)
                {
                    var action = random.Next(16);
                    story.Add(FormattableString.Invariant($"{step}/{action}"));
                    var next = model.Reminders.Where(r => r.Status == ReminderStatus.Scheduled).MaxBy(r => r.DueAt);
                    var before = model.Reminders.Select(r => r.Id).ToHashSet();
                    switch (action)
                    {
                        case 0 or 1 or 2:
                            clock.Now = clock.Now.Plus(period * random.Next(1, 4));
                            break;
                        case 3 or 4 or 5:
                            if (active.Values.LastOrDefault() is { Answer: not null } running)
                            {
                                active.Remove(running.Row.Id);
                                if (action != 5) Keep(running.Row, running.Automatic);
                                if (action == 5 && next is { Repeating: not null } && next.Id == running.Row.Id &&
                                    next.DueAt == running.Row.DueAt && next.FireAt == running.Row.FireAt && Store.SameAction(next, running.Row))
                                {
                                    var expected = ExpectedAfterHandling(next);
                                    var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                    void OnChange() => settled.TrySetResult();
                                    model.Changed += OnChange;
                                    try
                                    {
                                        running.Answer.SetResult(("Example start failure", ""));
                                        await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                                        CheckLiveRepeat(next.Id, expected);
                                    }
                                    finally { model.Changed -= OnChange; }
                                }
                                else running.Answer.SetResult((action == 5 ? "Example start failure" : null, ""));
                                if (action != 5 && next?.Id == running.Row.Id && model.Reminder(next.Id)?.ClosedBy == "launch")
                                    CheckSuccessor(next, before);
                            }
                            break;
                        case 6:
                            if (next is not null) _ = model.Run(next.Id);
                            else if (model.Reminders.LastOrDefault(r => r.CanRunFromHistory) is { } closed)
                                _ = model.Run(closed.Id, shown: closed, fromHistory: true);
                            break;
                        case 7:
                            if (next is not null && CLI.Run(["done", next.Id], new(file.Path), folder.Env(), clock.Now, calendar: TimeZoneInfo.Utc).Status == 0)
                            {
                                model.RefreshForNoticeAction();
                                CheckSuccessor(next, before);
                            }
                            break;
                        case 8: if (next is not null) model.Close([next.Id], ReminderStatus.Dismissed); break;
                        case 9:
                            if (model.Reminders.LastOrDefault(r => r.CanRunFromHistory) is { } closedRow) model.Reopen([closedRow.Id]);
                            break;
                        case 10:
                            if (next is not null && next.FireAt <= clock.Now) model.Snooze([next.Id], clock.Now.Plus(period + 1));
                            break;
                        case 11:
                            if (next?.Repeating is not null && next.FireAt > clock.Now)
                                model.Save(next.Id, r => r with { DueAt = r.DueAt.Plus(period), Prompt = $"Example {step}" });
                            break;
                        case 12: model.Undo(); break;
                        case 13: model.Redo(); break;
                        case 14:
                            foreach (var run in active.Values) Keep(run.Row, run.Automatic);
                            active.Clear();
                            model.Dispose();
                            model = fakes.Store(new(file.Path, lockWait: TimeSpan.Zero), clock, prefs: On(), home: folder.Path);
                            model.Start();
                            break;
                        case 15: if (next is not null) model.Delete([next.Id]); break;
                    }
                    CheckTick();
                }
            }
            finally { model.Dispose(); }
            await Task.Yield();
        }
    }

}
