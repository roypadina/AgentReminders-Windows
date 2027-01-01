namespace AgentReminders.Tests;

public sealed class AutomationPanelTests
{
    [Fact]
    public void ResolveAndNotes()
    {
        using var folder = new TestFolder();
        using var store = Fixtures.AutomationStore(new Clock(), file: folder["reminders.json"]);
        var failed = AlertItem.Due(store.Reminder("c0de0002")!);
        var command = store.Reminder("c0de0005")!;
        var ran = new AlertItem(ReminderNotices.Id(command), NoticeKind.Ran, command);
        Assert.Equal((PopupStyle.Hairline, true), NotificationPanels.Resolve(failed, store, new Dictionary<PopupCase, PopupStyle>()));
        Assert.Equal((PopupStyle.Capsule, false), NotificationPanels.Resolve(ran, store, new Dictionary<PopupCase, PopupStyle>()));
        Assert.Equal((PopupStyle.Hairline, false), NotificationPanels.Resolve(ran, store, new Dictionary<PopupCase, PopupStyle> { [PopupCase.RanAutomatically] = PopupStyle.Hairline }));
        Assert.Equal("Late by 2h 10m · rule: remind only", store.LateNote(store.Reminder("c0de0004")!));
        Assert.Null(store.LateNote(store.Reminder("c0de0003")!));
        Assert.Equal("New Claude session · ~/Code/app", Look.Context(store.Reminder("c0de0004")!.Effective, store.Home));
        using var off = Fixtures.AutomationStore(new Clock(), allowed: false);
        var stopped = AlertItem.Due(off.Reminder("c0de0003")!);
        Assert.Equal("Set to run automatically — automatic runs are off (Settings)", off.LateNote(stopped.Reminder!));
        Assert.Equal((PopupStyle.Capsule, true), NotificationPanels.Resolve(stopped, off, new Dictionary<PopupCase, PopupStyle>()));
        Assert.NotNull(store.OutputLog(command));
        Assert.Null(store.OutputLog(store.Reminder("c0de0001")!));
    }

    [Fact]
    public async Task AutomaticRunsRunOneAtATime()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var all = Enumerable.Range(1, 4).Select(i => Automatic(i, clock.Now.Plus(i == 4 ? 60 : 0))).ToArray();
        file.Mutate(data => data.Reminders = all.ToValueList());
        var release = new TaskCompletionSource<(string? Error, string Note)>();
        fakes.OnLaunch = (_, _) => release.Task;
        using var store = fakes.Store(file, clock, prefs: AutoSettings());
        store.Start();
        Assert.Single(fakes.Launches);
        Assert.All(all.Take(3), r => Assert.True(store.RunningAutomatically(r.Id)));
        Assert.Equal("an automatic run is starting", store.BusyWith);
        Assert.Empty(store.PanelDue);
        clock.Now = clock.Now.Plus(60);
        store.Tick();
        Assert.True(store.RunningAutomatically(all[^1].Id));
        Assert.Single(fakes.Launches);
        release.SetResult((null, ""));
        await store.AutomaticDrain;
        Assert.Equal(all.Select(r => r.Id), fakes.Launches.Select(x => x.Reminder.Id));
        Assert.Null(store.BusyWith);
    }

    [Fact]
    public async Task WokenAfterANightWithSevenAutomaticReminders()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var cli = new ReminderStore(folder["reminders.json"]);
        var all = Enumerable.Range(1, 7).Select(i => Automatic(i, clock.Now.Plus(i * 3600))).ToArray();
        cli.Mutate(data => data.Reminders = all.Reverse().ToValueList());
        using var store = fakes.Store(new(cli.Path), clock, prefs: AutoSettings());
        fakes.OnLaunch = (r, _) =>
        {
            var committed = cli.Load().Reminders.First(x => x.Id == r.Id);
            Assert.Equal(clock.Now, committed.HandledAt);
            return Task.FromResult<(string?, string)>((null, ""));
        };
        store.Start();
        Assert.Equal(TimeSpan.FromSeconds(30), fakes.Interval);
        Assert.Equal(all[0].DueAt.Plus(0.5), fakes.NextAt);
        clock.Now = clock.Now.Plus(8 * 3600);
        store.Wake();
        await store.AutomaticDrain;
        Assert.Equal(all.Take(5).Select(r => r.Id), fakes.Launches.Select(l => l.Reminder.Id));
        Assert.Equal(all.Skip(5).Select(r => r.Id), store.PanelDue.Select(r => r.Id));
        Assert.All(store.PanelDue, r => Assert.Contains("too many were missed at once", store.LateNote(r)));
        Assert.All(cli.Load().Reminders, r => Assert.Equal(clock.Now, r.HandledAt));
        Assert.Equal(3, store.Panels.View.Rows.Count(row => row.Item.Kind == NoticeKind.Ran));
        Assert.Equal(NoticeKind.Reminder, store.Panels.View.Rows[0].Item.Kind);
    }

    [Fact]
    public async Task TheCommandClosesEditsOrMovesQueuedReminders()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var cli = new ReminderStore(folder["reminders.json"]);
        var all = Enumerable.Range(1, 6).Select(i => Automatic(i, i == 6 ? clock.Now.Plus(30) : clock.Now)).ToArray();
        cli.Mutate(data => data.Reminders = all.ToValueList());
        using var store = fakes.Store(new(cli.Path), clock, prefs: AutoSettings());
        var release = new TaskCompletionSource<(string? Error, string Note)>();
        fakes.OnLaunch = (_, _) => release.Task;
        store.Start();
        Assert.Equal(all[0].Id, Assert.Single(fakes.Launches).Reminder.Id);
        cli.Mutate(data => data.Reminders = data.Reminders.Select(r => r.Id switch
        {
            var id when id == all[1].Id => r.Closed(ReminderStatus.Done, "cli", clock.Now),
            var id when id == all[2].Id => r with { Notes = "Edited outside the tray" },
            var id when id == all[3].Id => r with { Auto = false },
            var id when id == all[4].Id => r with { DueAt = clock.Now.Plus(3600), HandledAt = null },
            _ => r,
        }).ToValueList());
        clock.Now = clock.Now.Plus(30);
        store.Tick();
        release.SetResult((null, ""));
        await store.AutomaticDrain;
        Assert.Equal(new[] { all[0].Id, all[2].Id, all[5].Id }, fakes.Launches.Select(l => l.Reminder.Id));
        Assert.Equal("Edited outside the tray", fakes.Launches[1].Reminder.Notes);
        Assert.Contains(all[3].Id, store.PanelDue.Select(r => r.Id));
        Assert.Contains(all[4].Id, store.Upcoming.Select(r => r.Id));
    }

    [Fact]
    public async Task TwoFiresOfARepeatHaveSeparateIdentities()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var r = Automatic(1, clock.Now) with { Repeating = new(Repeat.Every("1h"), Left: 1) };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, prefs: AutoSettings());
        store.Start();
        await store.AutomaticDrain;
        clock.Now = clock.Now.Plus(3600);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Equal(2, fakes.Launches.Count);
        Assert.Equal(2, fakes.Launches.Select(l => ReminderNotices.Id(l.Reminder)).Distinct().Count());
        Assert.Equal(2, store.Panels.View.Rows.Count(row => row.Item.Kind == NoticeKind.Ran));
        store.Tick();
        Assert.Equal(2, fakes.Launches.Count);
    }

    [Fact]
    public async Task PauseDefersAutomaticRunsAndDoesNotReplayMissedDueAlerts()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var due = clock.Now.Plus(60);
        var automatic = Automatic(1, due) with { Push = true };
        var manual = Automatic(2, due) with { Action = ReminderAction.Remind, Auto = false, Push = true };
        file.Mutate(data => data.Reminders = [automatic, manual]);
        using var store = fakes.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true), (LaunchSettings.Key.NtfyTopic, "made-up")));
        store.Start();
        store.Pause(clock.Now.Plus(120));
        clock.Now = due;
        store.Tick();
        await store.AutomaticDrain;
        Assert.Empty(fakes.Launches);
        Assert.NotNull(store.Reminder(manual.Id)!.HandledAt);
        Assert.True(store.Panels.IsEmpty);
        Assert.Empty(fakes.Pushes);
        Assert.Equal(2, TrayLook.For(store).Count);
        clock.Now = due.Plus(60);
        store.Wake();
        await store.AutomaticDrain;
        Assert.False(store.IsPaused);
        Assert.Equal(automatic.Id, Assert.Single(fakes.Launches).Reminder.Id);
        Assert.Equal(manual.Id, Assert.Single(store.PanelDue).Id);
        Assert.Equal(PhoneKind.Ran, Assert.Single(fakes.Pushes).Kind);
    }

    [Fact]
    public async Task ForeignDisablesAutomaticRunsAndErasesOwnCommands()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var r = Automatic(1, clock.Now);
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true),
            (LaunchSettings.Key.ClaudeCommand, "claude-wrapper"), (LaunchSettings.Key.CodexCommand, "codex-wrapper"),
            (LaunchSettings.Key.CustomCommand, "custom {script}")), foreign: true);
        store.Start();
        Assert.Empty(fakes.Launches);
        Assert.Contains("automatic runs are off", store.LateNote(store.Reminder(r.Id)!));
        Assert.Null(await store.Run(r.Id)!);
        var settings = Assert.Single(fakes.Launches).Request.Settings;
        Assert.False(settings.AllowAutomaticRuns);
        Assert.Empty(settings.ClaudeCommand);
        Assert.Empty(settings.CodexCommand);
        Assert.Empty(settings.CustomCommand);
    }

    [Fact]
    public async Task UnexpectedLauncherErrorAppearsAndTheQueueContinues()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var first = Automatic(1, clock.Now);
        var second = Automatic(2, clock.Now);
        file.Mutate(data => data.Reminders = [first, second]);
        fakes.OnLaunch = (r, _) =>
        {
            if (r.Id == first.Id) throw new ArgumentException("Invalid test launcher argument");
            return Task.FromResult<(string?, string)>((null, ""));
        };
        using var store = fakes.Store(file, clock, prefs: AutoSettings());
        store.Start();
        await store.AutomaticDrain;
        Assert.Equal(new[] { first.Id, second.Id }, fakes.Launches.Select(x => x.Reminder.Id));
        Assert.Equal("Invalid test launcher argument", store.Failures[first.Id].Message);
        Assert.True(store.Failures[first.Id].Automatic);
        var error = Assert.Single(store.Panels.View.Rows, row => row.Item.Reminder?.Id == first.Id);
        Assert.Equal("Automatic run failed", error.Content.State);
        Assert.Equal(ReminderStatus.Done, store.Reminder(second.Id)?.Status);
    }

    [Fact]
    public async Task AutomaticCommandUsesTheMacRunRecord()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var r = Automatic(1, clock.Now) with { Action = ReminderAction.Command, Cwd = folder.Path, Command = "Write-Output sample" };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, prefs: AutoSettings(), home: folder.Path);
        store.Start();
        await store.AutomaticDrain;
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(ReminderStatus.Done, saved.Status);
        Assert.Equal(0, saved.ExitStatus);
        Assert.Equal(clock.Now, saved.LastRunAt);
        Assert.Null(saved.AutomaticRunAt);
        Assert.Equal(NoticeKind.Ran, store.Panels.View.Item?.Kind);
    }

    private static Prefs AutoSettings() => Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true));
    private static Reminder Automatic(int id, DateTimeOffset due) =>
        new($"aa{id:x6}", $"Automatic check {id}", due, due.Plus(-86_400), "user") { Action = ReminderAction.New, Auto = true };
}
