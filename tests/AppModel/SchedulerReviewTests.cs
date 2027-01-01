namespace AgentReminders.Tests;

public sealed class SchedulerReviewTests
{
    private static Prefs On() => Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true));
    private static Reminder Session(int id, DateTimeOffset due) =>
        new($"abcd{id:x4}", $"Test {id}", due, due.Plus(-3600), "user")
        { Action = ReminderAction.New, Prompt = "Original prompt", Auto = true };

    private static ReminderStore Seed(string? path, params Reminder[] rows)
    {
        var file = new ReminderStore(path, lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = rows.ToValueList());
        return file;
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(0, 23)]
    public async Task RunningCronSavesOnceAndAdvancesFromCompletion(int left, int exit)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now) with { Action = ReminderAction.Command, Cwd = folder.Path, Command = "test",
            Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: left) };
        var file = Seed(null, r);
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(int, bool)>();
        var began = new TaskCompletionSource();
        var calls = 0;
        fakes.OnCommand = (_, _, _) => { calls++; began.TrySetResult(); return release.Task; };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        await began.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Now = clock.Now.Plus(125);
        store.Tick();
        release.SetResult((exit, false));
        await store.AutomaticDrain;
        Assert.Equal(1, calls);
        var recorded = file.Load().Reminders;
        Assert.Equal(r.DueAt, recorded[0].DueAt);
        Assert.Equal(exit, recorded[0].ExitStatus);
        Assert.Equal(exit == 0 ? clock.Now : null, recorded[0].ClosedAt);
        Assert.Equal(left + 1, recorded.Count);
        if (left > 0) Assert.Equal(r.DueAt.Plus(180), recorded[1].DueAt);
    }

    [Fact]
    public async Task ARepeatingCommandThatKeepsFailingStaysOneReminder()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now) with { Action = ReminderAction.Command, Cwd = folder.Path, Command = "test",
            Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *"))) };
        var file = Seed(null, r);
        var fakes = new ModelFakes();
        var calls = 0;
        fakes.OnCommand = (_, _, _) => { calls++; return Task.FromResult((23, false)); };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        await store.AutomaticDrain;
        for (var minute = 1; minute < 4; minute++)
        {
            Assert.Equal(minute, calls);
            var only = Assert.Single(file.Load().Reminders);
            Assert.Equal(r.DueAt.Plus(60 * (minute - 1)), only.DueAt);
            Assert.Equal("The command exited with status 23", store.Failures[r.Id].Message);
            clock.Now = clock.Now.Plus(60);
            store.Tick();
            await store.AutomaticDrain;
        }
    }

    [Fact]
    public async Task AFailedRunCountsAsOneOfItsTimesOnce()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now) with { Action = ReminderAction.Command, Cwd = folder.Path, Command = "test",
            Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 1) };
        var file = Seed(null, r);
        var fakes = new ModelFakes();
        var calls = 0;
        fakes.OnCommand = (_, _, _) => { calls++; return Task.FromResult((23, false)); };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        await store.AutomaticDrain;
        await store.Run(r.Id)!; // the same time again, by a click
        for (var minute = 0; minute < 3; minute++)
        {
            clock.Now = clock.Now.Plus(60);
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Equal(3, calls);
        Assert.Equal(ReminderStatus.Scheduled, Assert.Single(file.Load().Reminders).Status);
        Assert.Equal("The command exited with status 23", store.Failures[r.Id].Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimerReadsSavedPermissionBeforeHandling(bool unreadable)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now.Plus(60));
        var file = Seed(null, r);
        var prefs = Prefs.File(folder["settings.json"]);
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
        var fakes = new ModelFakes();
        using var store = fakes.Store(file, clock, prefs: prefs);
        store.Start();
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, false);
        using (var held = unreadable ? Files.Lock(folder["settings.json"], TimeSpan.Zero) : null)
        {
            clock.Now = r.DueAt;
            fakes.NextFire!();
            await store.AutomaticDrain;
            Assert.Empty(fakes.Launches);
            Assert.Equal(unreadable, file.Load().Reminders[0].HandledAt is null);
        }
        if (!unreadable) return;
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Single(fakes.Launches);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("unreadable")]
    [InlineData("future")]
    [InlineData("expire")]
    [InlineData("remind")]
    [InlineData("pause")]
    public async Task QueuedRunRechecksTheCurrentDecision(string change)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Session(1, clock.Now.Plus(-120));
        var next = Session(2, clock.Now.Plus(-120));
        var file = Seed(null, first, next);
        var prefs = Prefs.File(folder["settings.json"]);
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(string?, string)>();
        fakes.OnLaunch = (_, _) => release.Task;
        using var store = fakes.Store(file, clock, prefs: prefs);
        store.Start();
        Assert.Equal(first.Id, Assert.Single(fakes.Launches).Reminder.Id);
        IDisposable? held = null;
        switch (change)
        {
            case "off": prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, false); break;
            case "unreadable": held = Files.Lock(folder["settings.json"], TimeSpan.Zero); break;
            case "future": clock.Now = clock.Now.Plus(-3600); break;
            case "expire":
            case "remind":
                var rule = new LateRule(60, change == "expire" ? LateRule.Kind.Expire : LateRule.Kind.Remind);
                file.Mutate(data => data.Reminders = [data.Reminders[0], data.Reminders[1] with { LateRules = [rule] }]);
                break;
            case "pause": store.Pause(clock.Now.Plus(60)); break;
        }
        using (held)
        {
            release.SetResult((null, ""));
            await store.AutomaticDrain;
            Assert.Single(fakes.Launches);
            var current = file.Load().Reminders[1];
            Assert.Equal(change == "expire" ? ReminderStatus.Expired : ReminderStatus.Scheduled, current.Status);
            if (change == "unreadable") Assert.Equal(next with { HandledAt = clock.Now }, current);
        }
        if (change is not ("unreadable" or "future" or "pause")) return;
        clock.Now = change == "future" ? next.DueAt : clock.Now.Plus(60);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(2, fakes.Launches.Count);
    }

    [Fact]
    public void WakeRefreshesTheSystemCalendarAndKeepsAnInjectedCalendar()
    {
        var clock = new Clock();
        using var system = new Store(new(null), Store.Mode.App, false, clock: clock);
        var old = system.Calendar;
        var custom = TimeZoneInfo.CreateCustomTimeZone("test-zone", TimeSpan.FromHours(3), "Test zone", "Test zone");
        using var injected = new Store(new(null), Store.Mode.App, false, clock: clock, calendar: custom);
        system.Wake();
        injected.Wake();
        Assert.NotSame(old, system.Calendar);
        Assert.Equal(TimeZoneInfo.Local.Id, system.Calendar.Id);
        Assert.Same(custom, injected.Calendar);
    }

    [Fact]
    public void TickAndSettingsClickHaveBoundedLockWaits()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var file = Seed(folder["reminders.json"], Session(1, clock.Now));
        var fakes = new ModelFakes();
        using var store = Store.Create(new Dictionary<string, string> { ["AGENT_REMINDERS_STORE"] = file.Path! },
            (data, mode, foreign) => fakes.Store(data, clock, mode, Prefs.File(folder["settings.json"]), foreign));
        using (Files.Lock(folder["reminders.lock"], TimeSpan.Zero))
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            store.Tick();
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), elapsed.Elapsed.ToString());
        }
        using (Files.Lock(folder["settings.lock"], TimeSpan.Zero))
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(store.SetPreference("showCount", false));
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3), elapsed.Elapsed.ToString());
        }
    }

    [Fact]
    public async Task RestartShowsInterruptedClaimsAndLeavesClickOnlyHandlingAlone()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var click = Session(1, clock.Now);
        var started = Session(2, clock.Now.Plus(60)) with
        {
            Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 1),
        };
        var queued = Session(3, started.DueAt) with { Action = ReminderAction.Command, Command = "test",
            Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: 1) };
        var file = Seed(folder["reminders.json"], click, started, queued);
        var prefs = Prefs.Memory();
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(string?, string)>();
        fakes.OnLaunch = (_, _) => release.Task;
        using var store = fakes.Store(file, clock, prefs: prefs);
        store.Start();
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
        clock.Now = started.DueAt;
        store.Tick();
        var sent = Assert.Single(fakes.Launches);
        Assert.Equal(started.Id, sent.Reminder.Id);
        Assert.NotNull(sent.Request.RunID);
        Assert.True(Files.Claim(AgentRun.StartedPath(folder["runs"], sent.Request.RunID)));
        store.Dispose();

        clock.Now = clock.Now.Plus(125);
        var after = new ModelFakes();
        using var reopened = after.Store(new(file.Path), clock, prefs: prefs);
        reopened.Start();
        await reopened.AutomaticDrain;
        Assert.Empty(after.Launches);
        Assert.DoesNotContain(click.Id, reopened.Failures);
        Assert.Equal(queued.DueAt, reopened.Reminder(queued.Id)?.DueAt);
        foreach (var r in new[] { started, queued })
        {
            Assert.Equal(r == started ? "Agent Reminders closed before the result was known" :
                "Agent Reminders closed before this could run", reopened.Failures[r.Id].Message);
            var card = Assert.Single(reopened.Panels.View.Rows, row => row.Item.Reminder?.Id == r.Id).Content;
            Assert.Equal(Tone.Fix, card.Tone);
            Assert.Equal(r.Action == ReminderAction.Command ? "Run Again" : "Try Again", card.Primary?.Label);
        }
        Assert.True(reopened.Snooze([started.Id], clock.Now.Plus(60)));
        clock.Now = clock.Now.Plus(125);
        reopened.Tick();
        await reopened.AutomaticDrain;
        Assert.Empty(after.Launches);
        Assert.Contains(started.Id, reopened.Failures);
        Assert.Null(await Assert.IsAssignableFrom<Task<string?>>(reopened.Run(started.Id)));
        Assert.Equal(started.DueAt, Assert.Single(after.Launches).Reminder.DueAt);
        Assert.Equal(ReminderStatus.Done, reopened.Reminder(started.Id)?.Status);
    }

    [Fact]
    public async Task CompletedResultWaitsForNextTickWithoutAllowingAnotherRun()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now);
        var file = Seed(folder["reminders.json"], r);
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(string?, string)>();
        fakes.OnLaunch = (_, _) => release.Task;
        using var store = fakes.Store(file, clock, prefs: On());
        store.Start();
        using (Files.Lock(folder["reminders.lock"], TimeSpan.Zero))
        {
            release.SetResult((null, ""));
            await store.AutomaticDrain;
            Assert.NotNull(store.BusyWith);
            Assert.Null(store.Run(r.Id));
            Assert.Contains("result", store.Panels.View.Content?.Quote ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.False(store.Panels.View.Content?.Primary?.Enabled);
        }
        store.Tick();
        Assert.Equal(ReminderStatus.Done, file.Load().Reminders[0].Status);
        Assert.Single(fakes.Launches);
        Assert.Null(store.BusyWith);
    }

    [Theory]
    [InlineData("action")]
    [InlineData("prompt")]
    [InlineData("command")]
    [InlineData("folder")]
    [InlineData("session")]
    [InlineData("agent")]
    [InlineData("due")]
    public async Task ResultLeavesEditedActionScheduledAndReportsTheEarlierRun(string field)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now) with { Cwd = folder.Path, Action = ReminderAction.Resume, SessionID = Fixtures.SessionA };
        var file = Seed(null, r);
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(string?, string)>();
        fakes.OnLaunch = (_, _) => release.Task;
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var other = folder.Folder("other");
        var changed = file.Load().Reminders[0].Edited(x => field switch
        {
            "action" => x with { Action = ReminderAction.New },
            "prompt" => x with { Prompt = "Replacement prompt" },
            "command" => x with { Command = "Replacement command" },
            "folder" => x with { Cwd = other },
            "session" => x with { SessionID = "other-session" },
            "agent" => x with { Agent = AgentKind.Codex },
            _ => x with { DueAt = x.DueAt.Plus(60) },
        }, clock.Now, folder.Path);
        file.Mutate(data => data.Reminders = [changed]);
        release.SetResult((null, ""));
        await store.AutomaticDrain;
        Assert.Equal(changed, Assert.Single(file.Load().Reminders));
        Assert.Contains(fakes.Announcements, message => message.Contains("Earlier run", StringComparison.Ordinal));
        Assert.Single(fakes.Launches);
    }

    [Fact]
    public async Task SeenDuringLaunchSurvivesTheResult()
    {
        var clock = new Clock();
        var r = Session(1, clock.Now);
        var file = Seed(null, r);
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(string?, string)>();
        fakes.OnLaunch = (_, _) => release.Task;
        using var store = fakes.Store(file, clock, prefs: On());
        store.Start();
        file.Mutate(data => data.Reminders = [data.Reminders[0].MarkedSeen("test-agent", "working", clock.Now)]);
        release.SetResult((null, ""));
        await store.AutomaticDrain;
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(Reminder.Phase.Seen, saved.AgentPhase);
        Assert.Equal("working", saved.AgentNote);
    }

    [Fact]
    public async Task ManualSessionIsBusyUntilItsResultIsSaved()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now) with { Auto = false };
        var file = Seed(folder["reminders.json"], r);
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(string?, string)>();
        fakes.OnLaunch = (_, _) => release.Task;
        using var store = fakes.Store(file, clock);
        store.Start();
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(r.Id));
        Assert.NotNull(store.BusyWith);
        using (Files.Lock(folder["reminders.lock"], TimeSpan.Zero))
        {
            release.SetResult((null, ""));
            await run;
            Assert.NotNull(store.BusyWith);
        }
        store.Tick();
        Assert.Null(store.BusyWith);
        Assert.Equal(ReminderStatus.Done, store.Reminder(r.Id)?.Status);
    }
}
