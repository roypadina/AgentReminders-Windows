namespace AgentReminders.Tests;

public sealed class StoreFileProblemTests
{
    [Fact]
    public void AFileProblemRefusesEveryChange()
    {
        using var folder = new TestFolder();
        const string newer = """{"version":2,"reminders":[]}""";
        var file = new ReminderStore(folder.Write(newer, "reminders.json"));
        var clock = new Clock();
        using var store = new Store(file, Store.Mode.Fixture, foreign: false, clock: clock);
        Assert.NotNull(store.FileProblem);
        var r = new Reminder("aaaa0001", "x", clock.Now.Plus(3600), clock.Now, "user");
        Assert.Null(store.Add(r with { Id = "" }));
        store.Change("Edit", list => list.Add(r));
        Assert.Empty(store.Reminders);
        Assert.Equal(store.FileProblem, store.Save(r));
        Assert.False(store.UndoManager.CanUndo);
        Assert.Equal(newer, folder.Text("reminders.json"));
    }

    [Fact]
    public void LockHeldKeepsTheLastListAndRetriesTheFire()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(folder["reminders.json"], lockWait: TimeSpan.Zero);
        var r = new Reminder("aaaa0001", "Automatic check", clock.Now.Plus(60), clock.Now, "user") { Action = ReminderAction.New, Auto = true };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)));
        store.Start();
        clock.Now = clock.Now.Plus(60);
        using (Files.Lock(folder["reminders.lock"], TimeSpan.Zero))
        {
            for (var i = 1; i <= 3; i++)
            {
                store.Tick();
                Assert.Empty(fakes.Launches);
                Assert.Null(store.Reminder(r.Id)!.HandledAt);
                Assert.Equal(i == 3, store.FileProblem is not null);
                Assert.False(store.ChangesOff);
            }
        }
        store.Tick();
        Assert.NotNull(store.Reminder(r.Id)!.HandledAt);
        Assert.Null(store.FileProblem);
        Assert.Single(fakes.Launches);
    }

    [Fact]
    public void SaveFailsNoLaunchStartsAndTheNextTickRetries()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(folder["reminders.json"], lockWait: TimeSpan.Zero);
        var r = new Reminder("aaaa0001", "Automatic check", clock.Now.Plus(60), clock.Now, "user") { Action = ReminderAction.New, Auto = true };
        file.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true)));
        store.Start();
        clock.Now = clock.Now.Plus(60);
        void VerifyMisses()
        {
            for (var i = 1; i <= 3; i++)
            {
                store.Tick();
                Assert.Empty(fakes.Launches);
                Assert.Null(store.Reminder(r.Id)!.HandledAt);
                Assert.Equal(i == 3, store.FileProblem is not null);
                Assert.False(store.ChangesOff);
            }
        }
        if (OperatingSystem.IsWindows())
        {
            // Readers can still open the data, but the temporary file can't replace it.
            using var keep = new FileStream(file.Path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            VerifyMisses();
        }
        else
        {
            var permissions = File.GetUnixFileMode(folder.Path);
            File.SetUnixFileMode(folder.Path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try { VerifyMisses(); }
            finally { File.SetUnixFileMode(folder.Path, permissions); }
        }
        store.Tick();
        Assert.Single(fakes.Launches);
        Assert.NotNull(store.Reminder(r.Id)!.HandledAt);
        Assert.Null(store.FileProblem);
    }

    [Fact]
    public void UndoAfterTheCommandWroteRunStateDropsTheStaleEdit()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var path = folder["reminders.json"];
        var r = new Reminder("aaaa0001", "Original", clock.Now.Plus(3600), clock.Now, "user");
        var cli = new ReminderStore(path);
        cli.Mutate(data => data.Reminders = [r]);
        using var store = fakes.Store(new(path), clock, Store.Mode.Fixture);
        Assert.Null(store.Save(r with { Title = "Edited" }));
        var ran = clock.Now.Plus(30);
        cli.Mutate(data => data.Reminders = [data.Reminders[0] with { HandledAt = ran, LastRunAt = ran, ExitStatus = 9, SeenAt = ran, AgentBy = "agent-made-up" }]);
        store.Undo();
        var kept = Assert.Single(cli.Load().Reminders);
        Assert.Equal("Edited", kept.Title);
        Assert.Equal(ran, kept.HandledAt);
        Assert.Equal(ran, kept.LastRunAt);
        Assert.Equal(9, kept.ExitStatus);
        Assert.Equal(ran, kept.SeenAt);
        Assert.Equal("agent-made-up", kept.AgentBy);
        Assert.False(store.UndoManager.CanRedo);
        Assert.Contains("changed elsewhere", store.UndoRefusal);
        Assert.Null(store.UndoLine);
    }

    [Fact]
    public void UndoPreservesHandlingAndAgentMark()
    {
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now, clock.Now, "user") with { Action = ReminderAction.Remind, Auto = false };
        var file = new ReminderStore(null, lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [row]);
        using var store = new ModelFakes().Store(file, clock, Store.Mode.Fixture);
        Assert.Null(store.Save(row.Id, r => r with { Title = "Edited" }));
        file.Mutate(data => data.Reminders = [data.Reminders[0] with { HandledAt = clock.Now, SeenAt = clock.Now, AgentBy = "agent" }]);
        store.Undo();
        var saved = Assert.Single(file.Load().Reminders);
        Assert.Equal(row.Title, saved.Title);
        Assert.Equal(clock.Now, saved.HandledAt);
        Assert.Equal(clock.Now, saved.SeenAt);
        Assert.Equal("agent", saved.AgentBy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BusyUndoAndRedoKeepTheStepAndTellTheUser(bool redo)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now.Plus(60), clock.Now, "user") with { Action = ReminderAction.Remind, Auto = false };
        var file = new ReminderStore(folder["reminders.json"], lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [row]);
        var fakes = new ModelFakes();
        using var store = fakes.Store(file, clock);
        store.Start();
        Assert.Null(store.Save(row.Id, r => r with { Title = "Edited" }));
        if (redo) store.Undo();
        using (Files.Lock(folder["reminders.lock"], TimeSpan.Zero))
        {
            if (redo) store.Redo(); else store.Undo();
            Assert.True(redo ? store.UndoManager.CanRedo : store.UndoManager.CanUndo);
            Assert.Equal(redo ? row.Title : "Edited", store.Reminder(row.Id)?.Title);
            Assert.Single(fakes.Announcements, a => a.Contains("busy", StringComparison.OrdinalIgnoreCase));
        }
        if (redo) store.Redo(); else store.Undo();
        Assert.Equal(redo ? "Edited" : row.Title, store.Reminder(row.Id)?.Title);
        Assert.Contains(fakes.Announcements, a => a.Contains("busy", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Done")]
    [InlineData("Dismiss")]
    [InlineData("Snooze")]
    public async Task BusyClickExplainsRefusalWithoutCountingOrSaving(string action)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now, clock.Now, "user") with { Auto = false };
        var fakes = new ModelFakes();
        var file = new ReminderStore(folder["reminders.json"], lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [row]);
        using var store = fakes.Store(file, clock);
        var counts = new List<string>();
        store.UsageCounted += counts.Add;
        store.Start();
        using (Files.Lock(folder["reminders.lock"], TimeSpan.Zero))
        {
            var entry = new MenuEntry(action, Enum.Parse<ActionKind>(action));
            Assert.False(await store.Panels.InvokeTray(store.Reminder(row.Id)!, entry));
            Assert.Null(store.UndoLine);
            Assert.Empty(counts);
            Assert.Equal(ReminderStatus.Scheduled, store.Reminder(row.Id)?.Status);
            Assert.Null(store.Reminder(row.Id)?.SnoozedUntil);
            Assert.Single(fakes.Announcements, a => a.Contains("busy", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void ASharingLockOnTheDataFileUsesTheUiWaitBudget()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now.Plus(60), clock.Now, "user");
        var file = new ReminderStore(folder["reminders.json"], lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [row]);
        using var store = Store.Create(new Dictionary<string, string> { ["AGENT_REMINDERS_STORE"] = file.Path! },
            (data, mode, foreign) => new ModelFakes().Store(data, clock, mode, foreign: foreign));
        using var held = Files.Lock(file.Path!, TimeSpan.Zero);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        store.Tick();
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), $"Tick waited {elapsed.Elapsed.TotalMilliseconds:F0} ms");
    }

    [Fact]
    public void ASharingLockOnReplacementUsesTheUiWaitBudget()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows can refuse to replace an open file.");
        using var folder = new TestFolder();
        var clock = new Clock();
        var path = folder["reminders.json"];
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now.Plus(60), clock.Now, "user");
        new ReminderStore(path).Mutate(data => data.Reminders = [row]);
        using var store = Store.Create(new Dictionary<string, string> { ["AGENT_REMINDERS_STORE"] = path },
            (data, mode, foreign) => new ModelFakes().Store(data, clock, mode, foreign: foreign));
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(store.Close([row.Id], ReminderStatus.Done));
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), $"Close waited {elapsed.Elapsed.TotalMilliseconds:F0} ms");
            Assert.Equal(ReminderStatus.Scheduled, store.Reminder(row.Id)?.Status);
        }
        Assert.True(store.Close([row.Id], ReminderStatus.Done));
    }
}
