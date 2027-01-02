using PadinaKit;

namespace AgentReminders.Tests;

public sealed class NotificationHistoryTests
{
    private static Reminder Due(Clock clock, string id = "abcd1234") =>
        new(id, "Check the staging build", clock.Now.Plus(-60), clock.Now.Plus(-120), "user");

    [Fact]
    public async Task CliAndAppShareTheMovedSidecarWithoutRepeatingTheMark()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var file = new ReminderStore(folder["moved", "custom.json"]);
        var reminder = Due(clock);
        using var store = new ModelFakes().Store(file, clock);
        Assert.True(store.Change(null, rows => rows.Add(reminder)));
        store.Start();
        store.Panels.Shown([ReminderNotices.Id(reminder)]);
        await store.CountHistory(7, clock.Now);
        Assert.True(store.History.Flush());

        var cli = new ReminderStore(file.Path);
        Assert.Equal(0, CLI.Run(["seen", reminder.Id, "--by", "example-agent", "--note", "private_agent_note_marker"],
            cli, folder.Env(("CODEX_THREAD_ID", "example-agent")), clock.Now).Status);
        store.Tick();
        var entry = Assert.Single((await store.History.Load()).Entries);
        Assert.Equal(new[] { NoticeWhat.Shown, NoticeWhat.AgentMark }, entry.Steps.Select(s => s.What));
        Assert.Equal("Codex", entry.Steps[^1].Name);
        Assert.DoesNotContain("private_agent_note_marker", folder.Text("moved", "notices.jsonl"));
        Assert.Equal(0, CLI.Run(["rm", reminder.Id], cli, folder.Env(), clock.Now).Status);
        store.Tick();
        Assert.Empty((await store.History.Load()).Entries);
    }

    [Fact]
    public async Task DeleteUndoRedoMovesAllOccurrencesAndPruneKeepsHistory()
    {
        var clock = new Clock();
        using var store = new ModelFakes().Store(new(null), clock, prefs: Prefs.Memory(("historyDays", 365)));
        var reminder = Due(clock);
        var earlier = reminder with { DueAt = reminder.DueAt.Plus(-3600) };
        var old = Due(clock, "7890abcd") with
        {
            Status = ReminderStatus.Done, ClosedAt = clock.Now.Plus(-31 * 86_400), ClosedBy = "user"
        };
        Assert.True(store.Change(null, rows => rows.AddRange([reminder, old])));
        foreach (var r in new[] { reminder, earlier, old })
            store.History.PresentNow(ReminderNotices.Entry(r), at: r.DueAt);
        store.Tick();
        Assert.Null(store.Reminder(old.Id));
        Assert.True(store.Delete([reminder.Id]));
        Assert.Equal(old.Id, Assert.Single(await Entries()).Refs["reminder"]);

        store.Undo();
        Assert.NotNull(store.Reminder(reminder.Id));
        var restored = (await Entries()).Where(e => e.Refs["reminder"] == reminder.Id).ToArray();
        Assert.Equal(2, restored.Length);
        Assert.All(restored, e => Assert.Equal(new string?[] { null, "undone" }, e.Steps.Select(s => s.Code)));

        store.Redo();
        Assert.Null(store.Reminder(reminder.Id));
        Assert.Equal(old.Id, Assert.Single(await Entries()).Refs["reminder"]);
        store.Undo();
        Assert.Equal(3, (await Entries()).Count);

        async Task<IReadOnlyList<NoticeEntry>> Entries()
        {
            await store.CountHistory(7, clock.Now);
            return (await store.History.Load()).Entries;
        }
    }

    [Fact]
    public async Task GroupPreviewAndWindowsHoldKeepOneEntryUntilItReallyReturns()
    {
        var clock = new Clock();
        using var store = new ModelFakes().Store(new(null), clock);
        var first = Due(clock);
        var second = Due(clock, "7890abcd");
        var a = ReminderNotices.Id(first);
        var b = ReminderNotices.Id(second);
        Assert.True(store.Change(null, rows => rows.Add(first)));
        store.Start();
        store.Panels.Shown([a]);
        Assert.True(store.Change(null, rows => rows.Add(second)));
        store.Panels.Shown([a], [b]);
        store.Panels.ShowPreview(PopupCase.Due);
        store.Panels.HiddenForHistory();
        store.Panels.ClosePreview();
        store.Panels.Shown([a, b]);
        Assert.All((await Entries()).Values, e => Assert.Single(e.Steps));

        store.Panels.HeldByWindows(store.Panels.View, "locked");
        Assert.All((await Entries()).Values, e => Assert.Single(e.Steps));
        store.Panels.Shown([a, b]);
        Assert.All((await Entries()).Values, e =>
            Assert.Equal(new[] { NoticeWhat.Shown, NoticeWhat.ShownAgain }, e.Steps.Select(s => s.What)));

        Assert.True(store.Snooze([first.Id], clock.Now.Plus(60)));
        clock.Now = clock.Now.Plus(70);
        store.Tick();
        store.Panels.Shown([a, b]);
        Assert.Equal(new[] { NoticeWhat.Shown, NoticeWhat.ShownAgain, NoticeWhat.Snoozed, NoticeWhat.ShownAgain },
            (await Entries())[a].Steps.Select(s => s.What));

        async Task<Dictionary<Guid, NoticeEntry>> Entries()
        {
            await store.CountHistory(7, clock.Now);
            return (await store.History.Load()).Entries.ToDictionary(e => e.Id);
        }
    }

    [Fact]
    public async Task StartupTrimsAndInterruptsOnceWhileKeepingAnExistingHold()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var file = new ReminderStore(folder["reminders.json"]);
        var shown = Due(clock);
        var held = Due(clock, "abc12345");
        var old = Due(clock, "abc12346") with { DueAt = clock.Now.Plus(-8 * 86_400) };
        var history = new NoticeHistory(folder["notices.jsonl"]);
        history.PresentNow(ReminderNotices.Entry(shown), at: shown.DueAt);
        history.PresentNow(ReminderNotices.Entry(old), at: old.DueAt);
        history.BeginNow(ReminderNotices.Entry(held) with
        {
            Steps = [new(clock.Now, NoticeWhat.NotShown, NoticeWho.App, "paused")],
        });
        file.Mutate(r => r.Reminders = [held]);
        var prefs = Prefs.Memory(("pausedUntil", clock.Now.Plus(600).Since2001()));
        for (var launch = 0; launch < 2; launch++)
        {
            using var store = new ModelFakes().Store(file, clock, prefs: prefs);
            store.Start();
            await store.CountHistory(7, clock.Now);
            var entries = (await store.History.Load()).Entries;
            Assert.Equal(2, entries.Count);
            Assert.Equal("quit", entries.Single(e => e.Id == ReminderNotices.Id(shown)).Steps[^1].Code);
            Assert.Equal(2, entries.Single(e => e.Id == ReminderNotices.Id(shown)).Steps.Count);
            Assert.Single(entries.Single(e => e.Id == ReminderNotices.Id(held)).Steps);
        }
    }

    [Fact]
    public async Task AShownReminderThatLosesItsWindowGetsTheObservedReasonIfItCannotReturn()
    {
        var clock = new Clock();
        using var store = new ModelFakes().Store(new(null), clock);
        var due = Due(clock) with { Repeating = new(new Repeat.Rule.Every(1, Repeat.Unit.D)) };
        store.Change(null, rows => rows.Add(due));
        store.Start();
        store.Panels.Shown([ReminderNotices.Id(due)]);
        store.Panels.HeldByWindows(store.Panels.View, "noDisplay");
        clock.Now = clock.Now.Plus(86_400 + 10);
        store.Tick();
        await store.CountHistory(7, clock.Now);
        var old = Assert.Single((await store.History.Load()).Entries);
        Assert.Equal(NoticeWhat.TimedOut, old.Steps[^1].What);
        Assert.Equal("noDisplay", old.Steps[^1].Code);
        Assert.Equal(NoticeOutcomeKind.Missed, old.Outcome(false).Kind);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task AClosedRunClaimsItsTimeAndFinishesOnceInPlace(bool expired, bool command)
    {
        var state = expired ? ReminderStatus.Expired : ReminderStatus.Dismissed;
        using var folder = new TestFolder();
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var ready = new TaskCompletionSource();
        var fake = new ModelFakes
        {
            OnLaunch = (_, _) => { ready.TrySetResult(); return gate.Task; },
            OnCommand = async (_, _, _) => { ready.TrySetResult(); await gate.Task; return (0, false); },
        };
        var file = new ReminderStore(folder["reminders.json"]);
        using var store = fake.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)), home: folder.Path);
        var r = Due(clock) with
        {
            Action = command ? ReminderAction.Command : ReminderAction.New, Command = command ? "echo example" : "",
            Cwd = folder.Path, Status = state, ClosedAt = clock.Now, ClosedBy = state == ReminderStatus.Expired ? "rule" : "user",
            Auto = true, Repeating = state == ReminderStatus.Expired ? null : new Repeat(new Repeat.Rule.Every(1, Repeat.Unit.D), Left: 2),
        };
        Assert.True(store.Change(null, rows => rows.Add(r)));
        store.Start();
        store.History.PresentNow(ReminderNotices.Entry(r), at: r.DueAt);
        var current = store.Reminder(r.Id)!;
        var run = store.Run(r.Id, shown: current, fromHistory: true);
        Assert.NotNull(run);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(file.Load().Runs.IsSpent(current));
        Assert.Null(store.Run(r.Id, shown: current, fromHistory: true));
        Assert.Equal(state, file.Load().Reminders.Single().Status);
        gate.SetResult((null, ""));
        Assert.Null(await run);
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(ReminderStatus.Done, saved.Status);
        Assert.Equal("launch", saved.ClosedBy);
        Assert.Null(saved.Repeating);
        Assert.Null(saved.AutomaticRunAt);
        var settled = Assert.Single(store.File.Load().Runs.Runs);
        Assert.Equal(current.FireAt, settled.Fire);
        Assert.Equal(current.DueAt, settled.Due);
        Assert.Null(store.Run(r.Id, shown: current, fromHistory: true));
        await store.CountHistory(7, clock.Now);
        Assert.Single(Assert.Single((await store.History.Load()).Entries).Steps, s => s.What == NoticeWhat.RunStarted);
    }

    [Fact]
    public async Task AnOldRunCannotCloseThePopupOrSnoozeOfANewerFire()
    {
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(new(null), clock);
        var moved = Due(clock) with { Action = ReminderAction.New, Status = ReminderStatus.Dismissed };
        Assert.True(store.Change(null, rows => rows.Add(moved)));
        store.Start();
        var launch = store.Run(moved.Id, shown: moved, fromHistory: true);
        Assert.NotNull(launch);
        var snooze = clock.Now.Plus(90);
        Assert.True(store.ReopenShown([moved]));
        Assert.True(store.Snooze([moved.Id], snooze));
        gate.SetResult((null, ""));
        Assert.Null(await launch);
        Assert.Equal(snooze, store.Reminder(moved.Id)!.SnoozedUntil);
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder(moved.Id)!.Status);
        clock.Now = snooze.Plus(2);
        store.Tick();
        Assert.Contains(store.PanelDue, r => r.Id == moved.Id);
    }

    [Fact]
    public async Task ALateHistoryResultBelongsToTheOldEntryAndLeavesTheNewPopupOpen()
    {
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(new(null), clock);
        var old = Due(clock) with { Action = ReminderAction.New };
        Assert.True(store.Change(null, rows => rows.Add(old)));
        store.Start();
        var oldId = ReminderNotices.Id(old);
        store.Panels.Shown([oldId]);
        var launch = store.Run(old.Id, shown: store.Reminder(old.Id), fromHistory: true);
        Assert.NotNull(launch);
        Assert.True(store.Change(null, rows => rows[0] = rows[0] with { DueAt = clock.Now.Plus(1), HandledAt = null }));
        clock.Now = clock.Now.Plus(2);
        store.Tick();
        var newer = store.Reminder(old.Id)!;
        var newerId = ReminderNotices.Id(newer);
        store.Panels.Shown([newerId]);
        Assert.Equal(newerId, store.Panels.View.Item?.ID);

        gate.SetResult((null, ""));
        Assert.Null(await launch);
        Assert.Equal(newerId, store.Panels.View.Item?.ID);
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder(old.Id)!.Status);
        Assert.DoesNotContain(fake.Ends, e => e.ID == newerId);
        await store.CountHistory(7, clock.Now);
        var entries = (await store.History.Load()).Entries.ToDictionary(e => e.Id);
        Assert.Equal(NoticeWhat.RunStarted, entries[oldId].Steps[^1].What);
        Assert.Single(entries[newerId].Steps);
    }

    [Fact]
    public async Task HistoryDoesNotTakeAnAutomaticRunThatIsWaitingForItsTurn()
    {
        var clock = new Clock();
        var gate = new TaskCompletionSource<(string?, string)>();
        var fake = new ModelFakes { OnLaunch = (_, _) => gate.Task };
        using var store = fake.Store(new(null), clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)));
        var first = Due(clock) with { Action = ReminderAction.New, Auto = true };
        var second = first with { Id = "7890abcd", DueAt = first.DueAt.Plus(5) };
        Assert.True(store.Change(null, rows => rows.AddRange([first, second])));
        store.Start();
        Assert.True(store.RunningAutomatically(second.Id));
        Assert.Null(store.Run(second.Id, shown: store.Reminder(second.Id), fromHistory: true));
        Assert.Single(fake.Launches);
        gate.SetResult((null, ""));
        await store.AutomaticDrain;
        Assert.Equal(2, fake.Launches.Count);
        Assert.All(fake.Launches, call => Assert.True(call.Request.Automatic));
    }

    [Fact]
    public async Task RecordsOnlyAllowedSourceFieldsAndNoUsageKey()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        using var store = new ModelFakes().Store(new(folder["reminders.json"]), clock,
            prefs: Prefs.Memory((LaunchSettings.Key.NtfyTopic, "marker_topic"), ("historyDays", 18)));
        var r = Due(clock) with
        {
            Title = "marker_title", SessionName = "marker_human_name", Action = ReminderAction.Resume, Agent = AgentKind.Codex,
            Notes = "marker_notes", Prompt = "marker_prompt", Command = "marker_command", Cwd = "marker_folder",
            SessionID = "marker_session_id", AgentNote = "marker_agent_note", ConfigDir = "marker_config",
            Subject = "marker_subject", OriginCwd = "marker_origin_folder", OriginSessionID = "marker_origin_id",
        };
        store.PresentNotice(r, "due");
        store.Notice(r, NoticeWhat.RunFailed, NoticeWho.App, "folder");
        await store.CountHistory(7, clock.Now);
        Assert.True(store.History.Flush());
        var file = folder.Text("notices.jsonl");
        Assert.Contains("marker_title", file);
        Assert.Contains("marker_human_name", file);
        Assert.Contains("Resume Codex", file);
        var usage = string.Join(" ", store.UsageSettings().Select(pair => $"{pair.Key}={pair.Value}"));
        Assert.DoesNotContain("historyDays", usage);
        foreach (var marker in new[] { "notes", "prompt", "command", "folder", "session_id", "agent_note", "config", "subject", "origin_folder", "origin_id", "topic", "error" })
        {
            Assert.DoesNotContain("marker_" + marker, file);
            Assert.DoesNotContain("marker_" + marker, usage);
            if (folder.Has("agent-reminders.log"))
                Assert.DoesNotContain("marker_" + marker, folder.Text("agent-reminders.log"));
        }
    }
}
