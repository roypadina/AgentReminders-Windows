using PadinaKit;

namespace AgentReminders.Tests;

public sealed class HistoryReviewTests
{
    private static Reminder Reminder(TestFolder folder, Clock clock, bool repeating = false) =>
        new("abcd1234", "Check the example", clock.Now.Plus(-60), clock.Now.Plus(-120), "user")
        {
            Action = ReminderAction.New, Auto = true, Cwd = folder.Path, Prompt = "Original example",
            Repeating = repeating ? new(new Repeat.Rule.Every(1, Repeat.Unit.D), Left: 1) : null,
        };

    private static void Cli(TestFolder folder, Clock clock, ReminderStore file, params string[] args)
    {
        var result = CLI.Run(args, new(file.Path), folder.Env(), clock.Now, calendar: TimeZoneInfo.Utc);
        Assert.True(result.Status == 0, result.Error);
    }

    [Fact]
    public async Task CliReopenDoesNotRunTheUnsnoozedTimeAfterAHistorySuccess()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) =>
        {
            request.Confirm?.Invoke();
            return request.Automatic ? Task.FromResult<(string?, string)>((null, "")) : gate.Task;
        } };
        var file = new ReminderStore(folder["reminders.json"]);
        using var store = fake.Store(file, clock, home: folder.Path);
        var r = Reminder(folder, clock);
        store.Change(null, rows => rows.Add(r));
        store.Start();
        Assert.True(store.Snooze([r.Id], clock.Now.Plus(120)));
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        Assert.True(store.SetPreference(LaunchSettings.Key.AllowAutomaticRuns, true));
        var running = store.Run(r.Id, shown: store.Reminder(r.Id), fromHistory: true);
        Assert.NotNull(running);
        Cli(folder, clock, file, "reopen", r.Id);
        gate.SetResult((null, ""));
        await running;
        await store.AutomaticDrain;
        Assert.Single(fake.Launches);
        var current = store.Reminder(r.Id)!;
        Assert.Equal(ReminderStatus.Scheduled, current.Status);
        Assert.Null(current.SnoozedUntil);
        Assert.True(file.Load().Runs.Blocks(current));
    }

    [Fact]
    public async Task UndoOfDismissalLeavesAnExpiredSnoozeForAClickAfterFailure()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) =>
        {
            request.Confirm?.Invoke();
            return request.Automatic ? Task.FromResult<(string?, string)>((null, "")) : gate.Task;
        } };
        using var store = fake.Store(new(folder["reminders.json"]), clock, home: folder.Path);
        var r = Reminder(folder, clock);
        store.Change(null, rows => rows.Add(r));
        store.Start();
        var until = clock.Now.Plus(120);
        Assert.True(store.Snooze([r.Id], until));
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        Assert.True(store.SetPreference(LaunchSettings.Key.AllowAutomaticRuns, true));
        var running = store.Run(r.Id, shown: store.Reminder(r.Id), fromHistory: true);
        Assert.NotNull(running);
        clock.Now = until.Plus(20);
        store.Undo();
        gate.SetResult(("Launch failed", ""));
        Assert.Equal("Launch failed", await running);
        await store.AutomaticDrain;
        Assert.Single(fake.Launches);
        var current = store.Reminder(r.Id)!;
        Assert.Equal(ReminderStatus.Scheduled, current.Status);
        Assert.Equal(until, current.SnoozedUntil);
        Assert.Empty(store.File.Load().Runs.Runs);
        Assert.True(current.HandledAt >= until);
    }

    [Fact]
    public async Task AppReopenWhileRunningCountsTheOriginalTimeBeforeRolling()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) =>
        {
            request.Confirm?.Invoke();
            return gate.Task;
        } };
        using var store = fake.Store(new(folder["reminders.json"]), clock, home: folder.Path);
        var r = Reminder(folder, clock, repeating: true);
        store.Change(null, rows => rows.Add(r));
        store.Start();
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        clock.Now = clock.Now.Plus(86_400);
        Assert.True(store.SetPreference(LaunchSettings.Key.AllowAutomaticRuns, true));
        var closed = store.Reminder(r.Id)!;
        var running = store.Run(r.Id, shown: closed, fromHistory: true);
        Assert.NotNull(running);
        Assert.True(store.ReopenShown([closed]));
        gate.SetResult((null, ""));
        await running;
        await store.AutomaticDrain;
        var second = Assert.Single(store.Reminders);
        Assert.Equal(r.DueAt.Plus(86_400), second.DueAt);
        Assert.Equal(0, second.Repeating?.Left);
        Assert.NotNull(store.Run(second.Id, shown: second));
        clock.Now = clock.Now.Plus(86_400);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(2, fake.Launches.Count);
    }

    [Fact]
    public async Task AFailedHistoryRunDoesNotSpendTheTimeReservedByAConcurrentEdit()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        var file = new ReminderStore(folder["reminders.json"]);
        using var store = fake.Store(file, clock, home: folder.Path);
        var r = Reminder(folder, clock, repeating: true) with { DueAt = clock.Now.Plus(60) };
        store.Change(null, rows => rows.Add(r));
        store.Start();
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        var running = store.Run(r.Id, shown: store.Reminder(r.Id), fromHistory: true);
        Assert.NotNull(running);
        Cli(folder, clock, file, "reopen", r.Id);
        Cli(folder, clock, file, "edit", r.Id, "--in", "10m");
        var moved = Assert.Single(file.Load().Reminders);
        Assert.True(file.Load().Runs.IsSpent(r));
        gate.SetResult(("Launch failed", ""));
        Assert.Equal("Launch failed", await running);
        var current = Assert.Single(file.Load().Reminders);
        Assert.Equal(moved.DueAt, current.DueAt);
        Assert.False(file.Load().Runs.IsSpent(r));
        Assert.Equal(1, current.Repeating?.Left);
    }

    [Fact]
    public async Task AFailedHistoryRunWaitsForAClickWhenAnEditedSeriesRollsOntoThatTime()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) =>
        {
            request.Confirm?.Invoke();
            return request.Automatic ? Task.FromResult<(string?, string)>((null, "")) : gate.Task;
        } };
        var file = new ReminderStore(folder["reminders.json"]);
        using var store = fake.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)), home: folder.Path);
        var r = Reminder(folder, clock) with
        {
            DueAt = clock.Now.Plus(7200), Repeating = new(new Repeat.Rule.Every(1, Repeat.Unit.H), Left: 1),
        };
        store.Change(null, rows => rows.Add(r));
        store.Start();
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        var running = store.Run(r.Id, shown: store.Reminder(r.Id), fromHistory: true);
        Assert.NotNull(running);
        Cli(folder, clock, file, "reopen", r.Id);
        Cli(folder, clock, file, "edit", r.Id, "--in", "1h");
        clock.Now = r.DueAt.Plus(10);
        gate.SetResult(("Launch failed", ""));
        Assert.Equal("Launch failed", await running);
        await store.AutomaticDrain;
        Assert.Single(fake.Launches);
        var current = Assert.Single(store.Reminders);
        Assert.Equal(r.DueAt, current.DueAt);
        Assert.True(current.HandledAt >= current.FireAt);
        Assert.Empty(store.File.Load().Runs.Runs);
        Assert.Equal(1, current.Repeating?.Left);
    }

    [Fact]
    public async Task MovingAPreviouslyRunClosedSlotKeepsTheEditedSchedulesBudget()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        var file = new ReminderStore(folder["reminders.json"]);
        using var store = fake.Store(file, clock, home: folder.Path);
        var r = Reminder(folder, clock, repeating: true);
        r = r with { HandledAt = r.DueAt };
        file.Mutate(data => data.Runs = data.Runs.Begin(r, RunRecord.Actor.User, RunRecord.Result.Ran, clock.Now, out _));
        store.Change(null, rows => rows.Add(r));
        store.Start();
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        var running = store.Run(r.Id, shown: store.Reminder(r.Id), fromHistory: true);
        Assert.NotNull(running);
        Cli(folder, clock, file, "reopen", r.Id);
        Cli(folder, clock, file, "edit", r.Id, "--in", "10m");
        gate.SetResult((null, ""));
        Assert.Null(await running);
        var current = Assert.Single(file.Load().Reminders);
        Assert.Equal(clock.Now.Plus(600), current.DueAt);
        Assert.Equal(1, current.Repeating?.Left);
        Assert.True(file.Load().Runs.IsSpent(r));
    }

    [Fact]
    public async Task ClosedFailureDoesNotFollowAReplacementActionAtTheSameTime()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fake = new ModelFakes { OnLaunch = (_, _) => Task.FromResult<(string?, string)>(("Launcher failed", "")) };
        var file = new ReminderStore(folder["reminders.json"]);
        using var store = fake.Store(file, clock, home: folder.Path);
        var r = Reminder(folder, clock);
        store.Change(null, rows => rows.Add(r));
        store.Start();
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        Assert.Equal("Launcher failed", await store.Run(r.Id, shown: store.Reminder(r.Id), fromHistory: true)!);
        Assert.Contains(r.Id, store.Failures.Keys);
        Cli(folder, clock, file, "reopen", r.Id);
        Cli(folder, clock, file, "edit", r.Id, "--title", "Replacement title", "--prompt", "Replacement example");
        Cli(folder, clock, file, "dismiss", r.Id);
        Assert.True(store.RefreshForNoticeAction());
        Assert.Equal(r.DueAt, store.Reminder(r.Id)!.DueAt);
        Assert.DoesNotContain(r.Id, store.Failures.Keys);
    }

    [Fact]
    public async Task LateAutomaticLaunchCannotRecreateTheHistoryOfACliRemoval()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, request) => { request.Confirm?.Invoke(); return gate.Task; } };
        var file = new ReminderStore(folder["reminders.json"]);
        using var store = fake.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)), home: folder.Path);
        var r = Reminder(folder, clock);
        store.Change(null, rows => rows.Add(r));
        store.Start();
        Assert.Single(fake.Launches);
        Cli(folder, clock, file, "rm", r.Id);
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        await store.CountHistory(7, clock.Now);
        Assert.Empty(file.Load().Reminders);
        Assert.Empty((await store.History.Load()).Entries);
    }

    [Fact]
    public async Task QuitLetsAHistoryWriteCompleteAfterTheOldHundredMillisecondBudget()
    {
        var clock = new Clock();
        using var store = new ModelFakes().Store(new(null), clock);
        var r = new Reminder("abcd1234", "Example", clock.Now, clock.Now, "user");
        store.Start();
        await store.CountHistory(7, clock.Now);
        store.History.PresentNow(ReminderNotices.Entry(r), at: clock.Now);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var edit = Task.Run(() => store.History.Remove(_ =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(3));
            return false;
        }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var releaseSoon = Task.Run(async () => { await Task.Delay(225); release.Set(); });
        store.Dispose();
        var flushed = store.History.Flush(TimeSpan.Zero);
        await releaseSoon;
        await edit;
        Assert.True(flushed);
    }
}
