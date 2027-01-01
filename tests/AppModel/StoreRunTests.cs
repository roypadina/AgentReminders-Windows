namespace AgentReminders.Tests;

public sealed class StoreRunTests
{
    [Fact]
    public void RunNowOnANotDueReminderReportsItsFailure()
    {
        using var store = Fixtures.SampleStore(new Clock());
        Assert.NotEqual(ReminderState.Due, store.Reminder("7a3c9eb2")!.State(store.Now));
        Assert.Null(store.Run("7a3c9eb2"));
        Assert.Equal("The demo never starts a session.", store.Failures["7a3c9eb2"].Message);
        Assert.Null(store.Run("8b4daf03"));
        Assert.DoesNotContain("8b4daf03", store.Failures);
    }

    [Fact]
    public async Task ARunThatEndsAfterItsCardWasDismissed()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var r = new Reminder("abcd0001", "Staging check", clock.Now, clock.Now, "user")
        {
            Action = ReminderAction.New, Push = true,
        };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.NtfyTopic, "made-up")));
        var release = new TaskCompletionSource<(string? Error, string Note)>();
        fakes.OnLaunch = (_, _) => release.Task;
        store.Start();
        var notice = Assert.IsType<AlertItem>(store.Panels.View.Item);
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(r.Id));
        Assert.Null(store.Run(r.Id));
        Assert.Single(fakes.Launches);
        Assert.True(store.Close([r.Id], ReminderStatus.Dismissed));
        release.SetResult(("Launcher failed", ""));
        Assert.Equal("Launcher failed", await run);
        Assert.Equal(ReminderStatus.Dismissed, store.Reminder(r.Id)!.Status);
        Assert.DoesNotContain(r.Id, store.Failures);
        Assert.True(store.Panels.IsEmpty);
        Assert.Equal((notice.ID, EndedBy.You, Why.Dismissed), Assert.Single(fakes.Ends));
    }

    [Fact]
    public async Task StartNewSessionUsesTheOriginalPromptAndKeepsTheSavedTarget()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var r = new Reminder("abcf0001", "Review", clock.Now, clock.Now, "user")
        {
            Action = ReminderAction.Resume, SessionID = Fixtures.SessionA, Prompt = "Read the report.", Cwd = "~/project",
        };
        var file = new ReminderStore(null);
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, home: "fake-home");
        fakes.OnLaunch = (_, _) => throw LaunchError.FolderGone("~/project");
        Assert.Equal("The folder is gone: ~/project", await store.Run(r.Id)!);
        Assert.True(store.Failures[r.Id].Error!.OffersNewSession);
        fakes.OnLaunch = null;
        Assert.Null(await store.Run(r.Id, startNew: true)!);
        var sent = fakes.Launches[^1];
        Assert.Equal(ReminderAction.New, sent.Reminder.Action);
        Assert.Equal("fake-home", sent.Reminder.Cwd);
        Assert.Equal(r.Prompt, sent.Reminder.Prompt);
        Assert.Contains("home folder", sent.Request.Unavailable);
        Assert.Equal(sent.Request.NewSessionID, store.Reminder(r.Id)!.LaunchedSessionID);
        Assert.Equal(r.SessionID, store.Reminder(r.Id)!.SessionID);
        Assert.Equal(r.Cwd, store.Reminder(r.Id)!.Cwd);
    }

    [Fact]
    public async Task AClickOnAnUnhandledFireCommitsHandlingBeforeItLaunches()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var cli = new ReminderStore(folder["reminders.json"]);
        var r = new Reminder("abcd0003", "Staging check", clock.Now, clock.Now, "user") { Action = ReminderAction.New };
        cli.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(new(cli.Path), clock);
        fakes.OnLaunch = (_, _) =>
        {
            Assert.Equal(clock.Now, Assert.Single(cli.Load().Reminders).HandledAt);
            return Task.FromResult<(string?, string)>((null, ""));
        };
        Assert.Null(await store.Run(r.Id)!);
        Assert.Single(fakes.Launches);
    }

    [Fact]
    public async Task EmptyCommandFolderFailsInsteadOfUsingHome()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var r = new Reminder("abfd0001", "Local command", clock.Now, clock.Now, "user")
        {
            Action = ReminderAction.Command, Command = "Write-Output sample",
        };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, home: folder.Path);
        fakes.OnCommand = (_, _, _) => throw new InvalidOperationException("Unexpected command start");
        Assert.Equal("Working directory is not an existing folder: ", await store.Run(r.Id)!);
        Assert.Null(store.Reminder(r.Id)?.LastRunAt);
    }

    [Fact]
    public async Task CommandRecordsItsStatusAndUpdaterBusyWords()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(folder["reminders.json"]);
        var r = new Reminder("abcd0002", "Local command", clock.Now, clock.Now, "user")
        {
            Action = ReminderAction.Command, Cwd = folder.Path, Command = "Write-Output sample",
        };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, home: folder.Path);
        var release = new TaskCompletionSource<(int Status, bool TimedOut)>();
        fakes.OnCommand = (command, cwd, log) =>
        {
            Assert.Equal(r.Command, command);
            Assert.Equal(folder.Path, cwd);
            Assert.StartsWith(folder["runs"], log);
            return release.Task;
        };
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(r.Id));
        Assert.Equal("a command is running", store.BusyWith);
        Assert.Null(store.Run(r.Id));
        release.SetResult((23, false));
        Assert.Equal("The command exited with status 23", await run);
        Assert.Equal(23L, store.Reminder(r.Id)!.ExitStatus);
        Assert.Equal(clock.Now, store.Reminder(r.Id)!.LastRunAt);
        Assert.Null(store.BusyWith);
    }

    [Fact]
    public async Task EditedRunDoesNotShowANoteDuringPause()
    {
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now, clock.Now, "user")
        { Action = ReminderAction.New, Auto = true, Prompt = "Original prompt" };
        var file = new ReminderStore(null, lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [row]);
        var release = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => release.Task };
        using var store = fakes.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)));
        store.Start();
        store.Pause(clock.Now.Plus(300));
        file.Mutate(data => data.Reminders = [data.Reminders[0] with { Prompt = "Edited" }]);
        release.SetResult((null, ""));
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(store.IsPaused);
        Assert.DoesNotContain(fakes.Announcements, a => a.Contains("Earlier run finished", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(store.Panels.View.Rows, r => r.Item.Title == "Earlier run finished");
        Assert.NotEqual("Earlier run finished", store.Panels.View.Item?.Title);
    }

    [Fact]
    public async Task DisposalDuringPreparationRefusesTheCommandRunner()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now.Plus(60), clock.Now, "user") with { Action = ReminderAction.Command, Cwd = folder.Path, Command = "test" };
        var file = new ReminderStore(null, lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [row]);
        var calls = 0;
        var fakes = new ModelFakes { OnCommand = (_, _, _) => { calls++; return Task.FromResult((0, false)); } };
        using var store = fakes.Store(file, clock, home: folder.Path);
        store.Start();
        store.Changed += OnChanged;
        var run = Assert.IsAssignableFrom<Task<string?>>(store.Run(row.Id));
        await run.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, calls);
        Assert.Null(Assert.Single(file.Load().Reminders).LastRunAt);

        void OnChanged()
        {
            if (!store.Launching.Contains(row.Id)) return;
            store.Changed -= OnChanged;
            store.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedChangedCommandStillReportsLostOutput(bool paused)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now, clock.Now, "user") with { Action = ReminderAction.Command, Cwd = folder.Path, Command = "test", Auto = true };
        var file = new ReminderStore(null, lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [row]);
        var fakes = new ModelFakes();
        var command = new OutputWarningRunner();
        using var store = new Store(file, Store.Mode.App, false, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)), clock: clock,
            commands: command, notifications: fakes, home: folder.Path);
        store.Start();
        await command.Began.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (paused) store.Pause(clock.Now.Plus(300));
        file.Mutate(data => data.Reminders = [data.Reminders[0] with { Command = "replacement" }]);
        command.Release.SetResult(new(23, false, "Made-up output write failure"));
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        bool Told() => fakes.Announcements.Any(a => a.StartsWith("Earlier run finished", StringComparison.Ordinal) &&
            a.Contains("Made-up output write failure", StringComparison.Ordinal));
        Assert.Equal(!paused, Told());
        store.Pause(null);
        Assert.True(Told());
    }

    private sealed class OutputWarningRunner : ICommandRunner
    {
        internal readonly TaskCompletionSource Began = new();
        internal readonly TaskCompletionSource<CommandResult> Release = new();

        public Task<CommandResult> Run(string command, string cwd, string log, Action? started = null)
        {
            Began.SetResult();
            return Release.Task;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlierRunNewsUsesTheReminderCategoryAndYieldsToRecovery(bool recovered)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Example", clock.Now, clock.Now, "user")
            { Action = ReminderAction.New, Prompt = "Read the note.", Cwd = folder.Path, Auto = true };
        var file = new ReminderStore(folder["reminders.json"]);
        file.Mutate(data => data.Reminders = [row]);
        var release = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => release.Task };
        using var store = fakes.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)));
        store.Start();
        Assert.Single(fakes.Launches);
        if (recovered)
        {
            folder.Write("{broken", "reminders.json");
            store.Tick();
            Assert.Equal("Reminders File Was Unreadable", store.Panels.View.Item?.Title);
        }
        file.Mutate(data => data.Reminders = [row with { Prompt = "Updated prompt" }]);
        release.SetResult((null, ""));
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));

        var view = store.Panels.View;
        var card = view.Item?.Kind == NoticeKind.Note ? view.Content!
            : Assert.Single(view.Rows, r => r.Item.Kind == NoticeKind.Note).Content;
        if (recovered)
        {
            Assert.Equal("File problem", card.State);
            Assert.Equal(Tone.Fix, card.Tone);
            Assert.Equal("Reminders File Was Unreadable", card.Headline ?? card.Title);
            Assert.DoesNotContain(fakes.Announcements, words => words.StartsWith("Earlier run finished", StringComparison.Ordinal));
        }
        else
        {
            Assert.Equal("Reminder", card.State);
            Assert.Equal(Tone.News, card.Tone);
            Assert.Null(card.Place);
        }
    }
}
