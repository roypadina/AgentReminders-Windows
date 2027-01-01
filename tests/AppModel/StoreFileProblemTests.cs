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
    public void UndoAfterTheCommandChangedTheSameReminderKeepsTheNewRunState()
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
        var undone = Assert.Single(cli.Load().Reminders);
        Assert.Equal("Original", undone.Title);
        Assert.Equal(ran, undone.HandledAt);
        Assert.Equal(ran, undone.LastRunAt);
        Assert.Equal(9, undone.ExitStatus);
        Assert.Equal("agent-made-up", undone.AgentBy);
        store.Redo();
        var redone = Assert.Single(cli.Load().Reminders);
        Assert.Equal("Edited", redone.Title);
        Assert.Equal(9, redone.ExitStatus);
    }
}
