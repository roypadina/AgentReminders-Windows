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
        if (change is not ("unreadable" or "future")) return;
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
            using var data = Files.Lock(folder["settings.json"], TimeSpan.Zero);
            Assert.False(store.SetPreference("showCount", false));
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), elapsed.Elapsed.ToString());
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
            Repeating = new(Repeat.Every("1h"), Left: 1),
        };
        var queued = Session(3, started.DueAt) with { Action = ReminderAction.Command, Command = "test",
            Repeating = new(Repeat.Every("1h"), Left: 1) };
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
        var entry = Assert.Single(file.Load().Runs.Runs);
        Assert.Equal(RunRecord.Result.Started, entry.Result);
        using (Files.Lock(folder["reminders.lock"], TimeSpan.Zero))
        {
            release.SetResult((null, ""));
            await store.AutomaticDrain;
            Assert.NotNull(store.BusyWith);
            var stillStarted = RunRecord.FromJson(Json.Parse(File.ReadAllBytes(file.RunRecordPath!)));
            Assert.Equal(entry, Assert.Single(stillStarted.Runs));
            Assert.Null(store.Run(r.Id));
            Assert.Contains("result", store.Panels.View.Content?.Quote ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.False(store.Panels.View.Content?.Primary?.Enabled);
        }
        store.Tick();
        Assert.Equal(ReminderStatus.Done, file.Load().Reminders[0].Status);
        Assert.Single(fakes.Launches);
        Assert.Null(store.BusyWith);
        store.Tick();
        Assert.Equal(entry with { Result = RunRecord.Result.Ran }, Assert.Single(file.Load().Runs.Runs));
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

    private static Reminder Minutely(int id, DateTimeOffset due, TestFolder folder, int? left = null) =>
        Session(id, due) with { Action = ReminderAction.Command, Cwd = folder.Path, Command = "test",
            Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: left) };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ARunStartedEarlyThatCrossesItsTimeIsThatTimesRun(bool repeats, bool slept)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Minutely(1, clock.Now.Plus(10), folder, left: 0);
        if (!repeats) r = r with { Repeating = null };
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(int, bool)>();
        var began = new TaskCompletionSource();
        var calls = 0;
        fakes.OnCommand = async (_, _, log) =>
        {
            calls++;
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            File.WriteAllText(log, "output");
            began.SetResult();
            return await release.Task;
        };
        using var store = fakes.Store(Seed(folder["reminders.json"], r), clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = store.Run(r.Id)!;
        await began.Task.WaitAsync(TimeSpan.FromSeconds(3));
        clock.Now = r.DueAt.Plus(slept ? 1500 : 5);
        if (!slept) store.Tick();
        release.SetResult((23, false));
        await run;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal("output", File.ReadAllText(store.OutputLog(store.Reminder(r.Id)!)!));
        Assert.Equal(r.DueAt.Plus(-10), store.Reminder(r.Id)!.LastRunAt);
        Assert.True(store.File.Load().Runs.IsSpent(r));
        clock.Now = clock.Now.Plus(60);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(1, calls);
        Assert.Contains(r.Id, store.Failures);
    }

    [Fact]
    public async Task OutputOfARunThatCrossedItsTimeIsFoundAfterARestartAndTheNextTimeIsNotSkipped()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Minutely(1, clock.Now.Plus(10), folder);
        var fakes = new ModelFakes();
        fakes.OnCommand = (_, _, log) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(log)!);
            File.WriteAllText(log, "output");
            clock.Now = r.DueAt.Plus(49); // 08:00:59
            return Task.FromResult((0, false));
        };
        var file = Seed(folder["reminders.json"], r);
        using (var store = fakes.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            Assert.Null(await store.Run(r.Id)!);
        }
        using var reopened = new ModelFakes().Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        Assert.Equal("output", File.ReadAllText(reopened.OutputLog(reopened.Reminder(r.Id)!)!));
        Assert.Equal(r.DueAt.Plus(50), reopened.Reminders[1].DueAt);
    }

    [Fact]
    public async Task ADismissedRunThatCrossedItsTimeStillCountsAfterReopen()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Minutely(1, clock.Now.Plus(10), folder, left: 1); // --times 2
        var fakes = new ModelFakes();
        var began = new TaskCompletionSource();
        var release = new TaskCompletionSource<(int, bool)>();
        var calls = 0;
        fakes.OnCommand = (_, _, _) => { began.TrySetResult(); return ++calls == 1 ? release.Task : Task.FromResult((0, false)); };
        using var store = fakes.Store(Seed(folder["reminders.json"], r), clock, prefs: On(), home: folder.Path);
        store.Start();
        var run = store.Run(r.Id)!;
        await began.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        clock.Now = r.DueAt.Plus(5);
        release.SetResult((0, false));
        await run;
        for (var minute = 1; minute < 5; minute++)
        {
            clock.Now = r.DueAt.Plus(60 * minute);
            if (minute == 1) Assert.True(store.Reopen([r.Id]));
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task TwoInterruptedSeriesAreNamedInOneNote()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var file = Seed(folder["reminders.json"], Minutely(1, clock.Now, folder), Minutely(2, clock.Now, folder));
        using (var store = new ModelFakes { OnCommand = (_, _, _) => new TaskCompletionSource<(int, bool)>().Task }
                   .Store(file, clock, prefs: On(), home: folder.Path)) store.Start();
        clock.Now = clock.Now.Plus(60);
        var fakes = new ModelFakes { OnCommand = (_, _, _) => Task.FromResult((23, false)) };
        using var reopened = fakes.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        reopened.Start();
        await reopened.AutomaticDrain;
        Assert.Contains(fakes.Announcements, text => text.Contains("Test 1, Test 2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AResultWaitsForABusyRecordAndSettlesTheSameEntry()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now);
        var answer = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => answer.Task };
        var file = Seed(folder["reminders.json"], r);
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var started = Assert.Single(file.Load().Runs.Runs);
        Assert.Equal(RunRecord.Result.Started, started.Result);
        using (Files.Lock(file.RunRecordPath!, TimeSpan.Zero))
        {
            answer.SetResult((null, ""));
            await store.AutomaticDrain;
            Assert.True(store.ResultPending(r.Id));
            Assert.Equal(ReminderStatus.Scheduled, store.Reminder(r.Id)!.Status);
        }
        store.Tick();
        store.Tick();
        Assert.Equal(ReminderStatus.Done, store.Reminder(r.Id)!.Status);
        Assert.Equal(started with { Result = RunRecord.Result.Ran }, Assert.Single(file.Load().Runs.Runs));
        Assert.False(store.ResultPending(r.Id));
    }

    [Fact]
    public void AnExpiryWithUnreadableSettingsSendsNothingToThePhone()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now.Plus(60)) with { Auto = false, Push = true, LateRules = [new(60, LateRule.Kind.Expire)] };
        var file = Seed(null, r);
        var prefs = Prefs.File(folder["settings.json"]);
        prefs.Set(LaunchSettings.Key.NtfyTopic, "made-up");
        var fakes = new ModelFakes();
        using var store = fakes.Store(file, clock, prefs: prefs);
        store.Start();
        prefs.Set(LaunchSettings.Key.NtfyTopic, null);
        using var held = Files.Lock(folder["settings.json"], TimeSpan.Zero);
        clock.Now = r.DueAt.Plus(120);
        store.Tick();
        Assert.Equal(ReminderStatus.Expired, file.Load().Reminders[0].Status);
        Assert.Empty(fakes.Pushes);
    }

    [Fact]
    public async Task AClockSetBackDuringTheLastCheckKeepsTheRunForItsTime()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var noon = clock.Now;
        var first = Session(1, noon);
        var second = Session(2, noon);
        var file = Seed(null, first, second);
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(string?, string)>();
        var back = true;
        fakes.OnLaunch = (r, request) =>
        {
            if (r.Id == first.Id) return release.Task;
            if (back) { back = false; clock.Now = noon.Plus(-60); }
            request.Confirm?.Invoke();
            return Task.FromResult<(string?, string)>((null, ""));
        };
        using var store = fakes.Store(file, clock, prefs: On());
        store.Start();
        var waiting = Assert.Single(file.Load().Runs.Runs, run => run.Reminder == second.Id);
        Assert.Equal(RunRecord.Result.Waiting, waiting.Result);
        clock.Now = noon.Plus(15);
        release.SetResult((null, ""));
        await store.AutomaticDrain;
        Assert.Equal(waiting, Assert.Single(file.Load().Runs.Runs, run => run.Reminder == second.Id));
        store.Tick();
        await store.AutomaticDrain;
        Assert.Null(file.Load().Reminders[1].HandledAt);
        Assert.DoesNotContain(file.Load().Runs.Runs, run => run.Reminder == second.Id);
        clock.Now = noon;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(ReminderStatus.Done, file.Load().Reminders[1].Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStaleClickDiscardsAnOffTurnEvenWithoutStartingAnything(bool busy)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Session(1, clock.Now.Plus(-1));
        var next = Session(2, clock.Now);
        var file = Seed(folder["reminders.json"], first, next);
        var release = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => release.Task };
        using var store = fakes.Store(file, clock, prefs: On());
        store.Start();
        var shown = store.Reminder(next.Id)!;
        Assert.Equal(RunRecord.Result.Waiting, Assert.Single(file.Load().Runs.Runs, run => run.Reminder == next.Id).Result);
        Assert.True(store.Snooze([next.Id], clock.Now.Plus(300)));
        using (busy ? Files.Lock(folder["reminders.lock"], TimeSpan.Zero) : null)
            Assert.Null(store.Run(next.Id, shown: shown));
        if (busy) store.Tick();
        Assert.DoesNotContain(file.Load().Runs.Runs, run => run.Reminder == next.Id);
        release.SetResult((null, ""));
        await store.AutomaticDrain;
        Assert.Single(fakes.Launches);
    }

    [Fact]
    public async Task ADeferredRolledTurnReplacesTheOldWaitingEntry()
    {
        var clock = new Clock();
        var first = Session(1, clock.Now.Plus(-1));
        var next = Session(2, clock.Now) with { Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *"))) };
        var file = Seed(null, first, next);
        var release = new TaskCompletionSource<(string?, string)>();
        var defer = true;
        var fakes = new ModelFakes();
        fakes.OnLaunch = (r, request) =>
        {
            if (r.Id == first.Id) return release.Task;
            if (defer)
            {
                defer = false;
                // Only the final check sees the clock move back.
                clock.Now = r.DueAt.Plus(-1);
            }
            request.Confirm?.Invoke();
            return Task.FromResult<(string?, string)>((null, ""));
        };
        using var store = fakes.Store(file, clock, prefs: On());
        store.Start();
        var waiting = Assert.Single(file.Load().Runs.Runs, run => run.Reminder == next.Id);
        clock.Now = next.DueAt.Plus(125);
        release.SetResult((null, ""));
        await store.AutomaticDrain;
        var rolled = Assert.Single(file.Load().Runs.Runs, run => run.Reminder == next.Id);
        Assert.NotEqual(waiting.Id, rolled.Id);
        Assert.Equal(RunRecord.Result.Waiting, rolled.Result);
        Assert.Equal(next.DueAt.Plus(120), rolled.Due);
        clock.Now = next.DueAt.Plus(125);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(rolled with { Result = RunRecord.Result.Ran }, Assert.Single(file.Load().Runs.Runs, run => run.Reminder == next.Id));
    }

    [Theory]
    [InlineData(false, -10, -5, false)]
    [InlineData(false, -10, 5, true)]
    [InlineData(false, 0, -5, true)]
    [InlineData(true, 0, -5, true)]
    public async Task ACommandFailureOnlyStaysWhenItRanForItsFire(bool automatic, int begin, int end, bool spent)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = Session(1, clock.Now.Plus(-begin)) with { Action = ReminderAction.Command, Cwd = folder.Path, Command = "sample" };
        var file = Seed(null, row);
        var fakes = new ModelFakes
        {
            OnCommand = (_, _, _) =>
            {
                clock.Now = row.FireAt.Plus(end);
                throw new IOException("Example result unavailable");
            },
        };
        using var store = fakes.Store(file, clock, prefs: automatic ? On() : null, home: folder.Path);
        store.Start();
        if (automatic) await store.AutomaticDrain;
        else Assert.Contains("Example result unavailable", await Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id)));
        var entries = file.Load().Runs.Runs;
        if (spent) Assert.Equal(RunRecord.Result.Failed, Assert.Single(entries).Result);
        else Assert.Empty(entries);
    }

    [Fact]
    public async Task ALaunchInDoubtSettlesItsOwnEntryEvenAfterDeletion()
    {
        var clock = new Clock();
        var row = Session(1, clock.Now.Plus(60));
        var file = Seed(null, row);
        var release = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => release.Task, LaunchInDoubt = true };
        using var store = fakes.Store(file, clock);
        store.Start();
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        var started = Assert.Single(file.Load().Runs.Runs);
        Assert.Equal(RunRecord.Result.Started, started.Result);
        Assert.True(store.Delete([row.Id]));
        release.SetResult(("Example ambiguous answer", ""));
        Assert.Equal("Example ambiguous answer", await run);
        Assert.Equal(started with { Result = RunRecord.Result.Doubt }, Assert.Single(file.Load().Runs.Runs));
    }

    [Fact]
    public async Task PausedAlertsDoNotLetAnAutomaticRunExpire()
    {
        var clock = new Clock();
        var r = Session(1, clock.Now.Plus(60)) with { LateRules = [new(60, LateRule.Kind.Expire)] };
        var file = Seed(null, r);
        var fakes = new ModelFakes();
        using var store = fakes.Store(file, clock, prefs: On());
        store.Start();
        Assert.True(store.Pause(clock.Now.Plus(300)));
        foreach (var second in new[] { 60, 180 })
        {
            clock.Now = r.CreatedAt.Plus(3600 - 60 + second);
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Single(fakes.Launches);
        Assert.Equal(ReminderStatus.Done, file.Load().Reminders[0].Status);
    }

    [Fact]
    public async Task ARetryThatWorksUsesItsTimeOnce()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Minutely(1, clock.Now, folder, left: 1);
        var file = Seed(null, r);
        var fakes = new ModelFakes();
        var calls = 0;
        fakes.OnCommand = (_, _, _) => Task.FromResult((calls++ == 0 ? 23 : 0, false));
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        await store.AutomaticDrain;
        clock.Now = clock.Now.Plus(10);
        Assert.Null(await store.Run(r.Id)!);
        for (var minute = 1; minute < 4; minute++)
        {
            clock.Now = r.DueAt.Plus(60 * minute);
            store.Tick();
            await store.AutomaticDrain;
        }
        Assert.Equal(3, calls);
        Assert.All(file.Load().Reminders, x => Assert.Equal(ReminderStatus.Done, x.Status));
        Assert.Equal(2, file.Load().Reminders.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DoneDuringALaunchThatFailsStillBringsTheNextTime(bool edited)
    {
        var clock = new Clock();
        var r = Session(1, clock.Now) with { Repeating = new(Repeat.Every("1h")) };
        var file = Seed(null, r);
        var fakes = new ModelFakes();
        var release = new TaskCompletionSource<(string?, string)>();
        fakes.OnLaunch = (_, _) => release.Task;
        using var store = fakes.Store(file, clock, prefs: On());
        store.Start();
        if (edited) file.Mutate(data => data.Reminders = [data.Reminders[0] with { Prompt = "Changed" }]);
        store.Tick();
        Assert.True(store.Close([r.Id], ReminderStatus.Done));
        release.SetResult(("It did not start", ""));
        await store.AutomaticDrain;
        var saved = file.Load().Reminders;
        Assert.Equal([ReminderStatus.Done, ReminderStatus.Scheduled], saved.Select(x => x.Status));
        Assert.Null(saved[0].Repeating);
        Assert.Equal(r.DueAt.Plus(3600), saved[1].DueAt);
    }

    [Fact]
    public async Task AnInterruptedTimeIsNotRepeatedButItsSeriesGoesOn()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Minutely(1, clock.Now, folder);
        var file = Seed(folder["reminders.json"], r);
        var fakes = new ModelFakes { OnCommand = (_, _, _) => new TaskCompletionSource<(int, bool)>().Task };
        using (var store = fakes.Store(file, clock, prefs: On(), home: folder.Path))
        {
            store.Start();
            await WaitFor(() => file.Load().Runs.Runs.Any(run => run.Result == RunRecord.Result.Started));
        }
        var after = new ModelFakes();
        var calls = 0;
        after.OnCommand = (_, _, _) => { calls++; return Task.FromResult((23, false)); };
        using var reopened = after.Store(new(file.Path), clock, prefs: On(), home: folder.Path);
        clock.Now = clock.Now.Plus(20);
        reopened.Start();
        await reopened.AutomaticDrain;
        Assert.Equal(0, calls);
        Assert.Equal("Agent Reminders closed before the result was known", reopened.Failures[r.Id].Message);
        clock.Now = r.DueAt.Plus(60);
        reopened.Tick();
        await reopened.AutomaticDrain;
        reopened.Tick();
        await reopened.AutomaticDrain;
        Assert.Equal(1, calls);
        Assert.Equal(r.DueAt.Plus(60), reopened.Reminder(r.Id)!.DueAt);
        Assert.Equal("The command exited with status 23", reopened.Failures[r.Id].Message);
        Assert.DoesNotContain(file.Load().Runs.Runs, run => run.Result == RunRecord.Result.Waiting);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }

    [Fact]
    public void UnreadableSettingsDoNotShowWhatARuleExpires()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now.Plus(-3600)) with { LateRules = [new(60, LateRule.Kind.Expire)] };
        var file = Seed(null, r);
        var prefs = Prefs.File(folder["settings.json"]);
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
        var fakes = new ModelFakes();
        using var held = Files.Lock(folder["settings.json"], TimeSpan.Zero);
        using var store = fakes.Store(file, clock, prefs: prefs);
        store.Start();
        Assert.Equal(ReminderStatus.Expired, file.Load().Reminders[0].Status);
        Assert.True(store.Panels.IsEmpty);
        Assert.Equal(0, fakes.Sounds);
        Assert.Empty(fakes.Launches);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TurningOnAutomaticRunsNeverAllowsAnActionTheEditorDidNotShow(bool changed)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var r = Session(1, clock.Now.Plus(600)) with { Auto = false, Cwd = folder.Path };
        var file = Seed(null, r);
        using var store = new ModelFakes().Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        var editor = new EditorModel(store, new(r.Id));
        editor.Update(x => x with { Auto = true });
        file.Mutate(data => data.Reminders = [changed
            ? data.Reminders[0] with { Action = ReminderAction.Command, Command = "unseen", Cwd = folder.Path }
            : data.Reminders[0] with { Title = "Another title" }]);
        Assert.Equal(!changed, editor.Save());
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(!changed, saved.Auto);
        if (changed) Assert.Equal(EditorModel.ReloadMessage, editor.Refusal);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 23)]
    [InlineData(2, 0)]
    [InlineData(2, 23)]
    public async Task QueuedRepeatUsesTheLatestSlotOnce(int left, int exit)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Session(1, clock.Now.Plus(-1));
        var next = Session(2, clock.Now) with
        {
            Action = ReminderAction.Command, Cwd = folder.Path, Command = "test",
            Repeating = new(new Repeat.Rule.Cron(new Cron("* * * * *")), Left: left),
        };
        var file = Seed(folder["reminders.json"], first, next);
        var newest = next.DueAt.Plus(60);
        var attempts = new List<RunRecord.Run>();
        var logs = new List<string>();
        var release = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes
        {
            OnLaunch = (_, _) => release.Task,
            OnCommand = (_, _, log) =>
            {
                attempts.Add(Assert.Single(file.Load().Runs.Runs, run => run.Reminder == next.Id));
                folder.Folder("runs");
                logs.Add(log);
                File.WriteAllText(log, "Test output");
                return Task.FromResult((exit, false));
            }
        };
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.True(store.RunningAutomatically(next.Id));
        clock.Now = clock.Now.Plus(65);
        store.Tick();
        release.SetResult((null, ""));
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        store.Tick();
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        var ran = Assert.Single(file.Load().Reminders, r => r.Id == next.Id);
        Assert.Equal(newest, ran.DueAt);
        Assert.Equal(exit, ran.ExitStatus);
        var attempt = Assert.Single(attempts);
        Assert.Equal((newest, newest, RunRecord.Result.Started), (attempt.Due!.Value, attempt.Fire!.Value, attempt.Result));
        Assert.Equal(attempt with { Result = exit == 0 ? RunRecord.Result.Ran : RunRecord.Result.Failed },
            Assert.Single(file.Load().Runs.Runs, run => run.Reminder == next.Id));
        Assert.Equal(store.OutputLog(ran), Assert.Single(logs));
        Assert.Equal("Test output", File.ReadAllText(store.OutputLog(ran)!));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("snoozed")]
    [InlineData("moved")]
    public async Task RunNowExplainsAWaitingTurnAndRunsARescheduledFire(string change)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Session(1, clock.Now.Plus(-1));
        var next = Session(2, clock.Now) with { Cwd = folder.Path };
        var release = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes
        {
            OnLaunch = (r, _) => r.Id == first.Id ? release.Task : Task.FromResult<(string?, string)>((null, ""))
        };
        var file = Seed(null, first, next);
        using var store = fakes.Store(file, clock, prefs: On(), home: folder.Path);
        store.Start();
        Assert.True(store.RunningAutomatically(next.Id));
        if (change == "snoozed") Assert.True(store.Snooze([next.Id], clock.Now.Plus(300)));
        if (change == "moved") Assert.Null(store.Save(next.Id, r => r with { DueAt = clock.Now.Plus(300) }));
        var queued = Assert.Single(file.Load().Runs.Runs, run => run.Reminder == next.Id);
        Assert.Equal(RunRecord.Result.Waiting, queued.Result);
        var shown = store.Reminder(next.Id)!;
        var entry = Assert.Single(Menus.Reminder(store, shown), item => item.Kind == ActionKind.Run);
        var button = NotificationContent.RunButton(store, shown);
        Assert.Equal(change != "unchanged", entry.Enabled);
        Assert.Equal(change != "unchanged", button.Enabled);
        if (change == "unchanged") Assert.Contains("after the one before it", entry.Title);
        var run = store.Run(next.Id, shown: shown);
        var explained = fakes.Announcements.Any(a => a.Contains("It Runs by Itself", StringComparison.OrdinalIgnoreCase));
        release.SetResult((null, ""));
        if (run is not null) await run.WaitAsync(TimeSpan.FromSeconds(3));
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        if (change == "unchanged")
        {
            Assert.Null(run);
            Assert.Single(fakes.Launches, call => call.Reminder.Id == next.Id);
            Assert.True(explained);
            Assert.Equal(queued with { Result = RunRecord.Result.Ran }, Assert.Single(file.Load().Runs.Runs, run => run.Reminder == next.Id));
        }
        else
        {
            Assert.NotNull(run);
            var actual = Assert.Single(fakes.Launches, call => call.Reminder.Id == next.Id);
            Assert.False(actual.Request.Automatic);
            Assert.Equal(shown.FireAt, actual.Reminder.FireAt);
            var manual = Assert.Single(file.Load().Runs.Runs, run => run.Reminder == next.Id);
            Assert.NotEqual(queued.Id, manual.Id);
            Assert.Equal(RunRecord.Actor.User, manual.By);
            Assert.Equal(shown.FireAt, manual.Fire);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUndoneSnoozeRunsInItsTurnAndWaitsForAClickOnceTheTurnHasPassed(bool drained)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Session(1, clock.Now.Plus(-1));
        var next = Session(2, clock.Now);
        var release = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes
        {
            OnLaunch = (r, _) => r.Id == first.Id ? release.Task : Task.FromResult<(string?, string)>((null, ""))
        };
        using var store = fakes.Store(Seed(folder["reminders.json"], first, next), clock, prefs: On());
        store.Start();
        Assert.True(store.Snooze([next.Id], clock.Now.Plus(300)));
        if (drained)
        {
            release.SetResult((null, ""));
            await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        }
        store.Undo();
        Assert.Null(store.Reminder(next.Id)?.SnoozedUntil);
        if (!drained) release.SetResult((null, ""));
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(drained ? 0 : 1, fakes.Launches.Count(call => call.Reminder.Id == next.Id));
        Assert.Equal(drained, store.PanelDue.Any(r => r.Id == next.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartRecoversOnlyTheSameFireWithItsCurrentAutoFlag(bool snooze)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Session(1, clock.Now.Plus(-1));
        var row = Session(2, clock.Now);
        var file = Seed(folder["reminders.json"], first, row);
        var release = new TaskCompletionSource<(string?, string)>();
        using var before = new ModelFakes { OnLaunch = (_, _) => release.Task }.Store(file, clock, prefs: On());
        before.Start();
        Assert.True(before.RunningAutomatically(row.Id));
        if (snooze) Assert.True(before.Snooze([row.Id], clock.Now.Plus(60)));
        else file.Mutate(data => data.Reminders = [data.Reminders[0], data.Reminders[1] with { Auto = false }]);
        before.Dispose();

        var fakes = new ModelFakes();
        using var after = fakes.Store(new(file.Path), clock, prefs: On());
        if (snooze) clock.Now = clock.Now.Plus(60);
        after.Start();
        await after.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        if (snooze)
        {
            var actual = Assert.Single(fakes.Launches, call => call.Reminder.Id == row.Id);
            Assert.Equal(clock.Now, actual.Reminder.FireAt);
        }
        else
        {
            Assert.Empty(fakes.Launches);
            Assert.False(after.Failures[row.Id].Automatic);
        }
    }

    [Fact]
    public async Task IdleDailyMaintenancePrunesOldSessionFilesAsWellAsLogs()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var file = Seed(folder["reminders.json"]);
        var log = folder.Write("Old log", "runs", "abcd0001-101.log");
        var prompt = folder.Write("Old prompt", "runs", Guid.NewGuid().ToString("D") + ".prompt.md");
        var old = DateTime.UtcNow.AddDays(-9);
        File.SetLastWriteTimeUtc(log, old);
        File.SetLastWriteTimeUtc(prompt, old);
        using var store = new ModelFakes().Store(file, clock);
        store.Start();
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while ((File.Exists(log) || File.Exists(prompt)) && timeout.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Delay(10);
        Assert.False(File.Exists(log), "The idle maintenance pass must have run.");
        Assert.False(File.Exists(prompt), "The same maintenance pass must prune old session prompts.");
    }

    [Fact]
    public async Task UndoOfATitleEditDoesNotRearmAReleasedTurn()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var first = Session(1, clock.Now.Plus(-1));
        var next = Session(2, clock.Now) with { Cwd = folder.Path };
        var file = Seed(null, first, next);
        var prefs = On();
        var release = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => release.Task };
        using var store = fakes.Store(file, clock, prefs: prefs);
        store.Start();
        Assert.True(store.RunningAutomatically(next.Id));
        Assert.Null(store.Save(next.Id, r => r with { Title = "Edited" }));
        clock.Now = clock.Now.Plus(5);
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, false);
        release.SetResult((null, ""));
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(store.RunningAutomatically(next.Id));

        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
        store.Undo();
        store.Tick();
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        var saved = store.Reminder(next.Id);
        Assert.Equal(next.Title, saved?.Title);
        Assert.Equal(clock.Now, saved?.HandledAt);
        Assert.Single(fakes.Launches);
    }
}
