namespace AgentReminders.Tests;

public sealed class SettingsTests
{
    [Fact]
    public void SettingsSaveFailureMakesOneNoteAndPauseStillTakesEffect()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var path = folder["settings.json"];
        using var store = fakes.Store(new(null), clock, prefs: Prefs.File(path));
        store.Start();
        Directory.CreateDirectory(path);
        try
        {
            Assert.False(store.SetPreference("showCount", false));
            Assert.True(store.ShowCount);
            var note = Assert.IsType<AlertItem>(store.Panels.View.Item);
            Assert.Equal("Settings Could Not Be Saved", note.Title);
            Assert.Equal("settings.json", note.File);
            Assert.False(string.IsNullOrWhiteSpace(note.Text));
            var until = clock.Now.Plus(3600);
            Assert.False(store.Pause(until));
            Assert.Equal(until, store.PausedUntil);
            Assert.True(store.IsPaused);
            Assert.Equal(note.ID, store.Panels.View.Item?.ID);
            Assert.Single(fakes.Announcements, s => s.StartsWith("Settings Could Not Be Saved", StringComparison.Ordinal));
        }
        finally { Directory.Delete(path); }

        Assert.True(store.SetPreference("showCount", false));
        Assert.False(store.ShowCount);
        Assert.True(store.Pause(null));
        Assert.False(store.IsPaused);
    }

    [Fact]
    public async Task PhoneTestDropsOldAnswersAfterDestinationOrTokenChanges()
    {
        var clock = new Clock();
        var phone = new DelayedPhone();
        using var store = new Store(new(null), Store.Mode.App, false,
            Prefs.Memory((LaunchSettings.Key.NtfyTopic, "first")), clock, phone: phone);
        var model = new PhoneSettingsModel(store);
        var first = model.SendTest();
        Assert.True(store.SetPreference(LaunchSettings.Key.NtfyTopic, "second"));
        Assert.True(store.SetPreference(LaunchSettings.Key.NtfyTopic, "first"));
        Assert.False(model.TestButton.Busy);
        phone.Reply.SetResult(true);
        Assert.False(await first);
        Assert.Null(model.TestButton.Result);

        Assert.True(await model.SendTest());
        Assert.True(model.TestButton.Succeeded);
        Assert.True(store.SetPhoneSecret(Store.TokenKey, "new-sample-token"));
        Assert.Null(model.TestButton.Result);
    }

    private sealed class DelayedPhone : IPhone
    {
        internal TaskCompletionSource<bool> Reply { get; } = new();
        public Task<bool> Send(PhoneEvent _) => Reply.Task;
    }

    [Fact]
    public void DemoWithAnExplicitStoreLeavesExistingRemindersUntouched()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var path = folder["reminders.json"];
        var original = new Reminder("abcd0001", "Original", clock.Now, clock.Now, "user");
        var file = new ReminderStore(path);
        file.Mutate(data => data.Reminders = [original]);
        var bytes = folder.Text("reminders.json");
        using var demo = Store.Create(folder.Env((Store.DemoVariable, "1"), ("AGENT_REMINDERS_STORE", path)),
            (data, mode, foreign) => new ModelFakes().Store(data, clock, mode, foreign: foreign));
        Assert.Equal(Fixtures.Reminders(clock.Now, demo.Calendar), demo.Reminders);
        Assert.Equal(bytes, folder.Text("reminders.json"));
    }

    [Fact]
    public void LauncherChoicesShowInstalledAndKeepTheSelectedUnavailableLauncher()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        using var store = fakes.Store(new(null), clock, prefs: Prefs.Memory((LaunchSettings.Key.Launcher, "vscode")));
        var page = SettingsPages.Sessions(store, "Tell the user when done.");
        Assert.Equal(new[] { Launcher.Powershell, Launcher.Vscode, Launcher.Custom }, page.Choices.Select(l => l.Launcher));
        Assert.False(Assert.Single(page.Choices, x => x.Launcher == Launcher.Vscode).Installed);
        Assert.False(page.ShowFocus);
        Assert.Contains("press Enter", page.FocusCaption);
        Assert.Contains("Codex reminders can't open here", page.LauncherCaption);
        Assert.True(store.SetPreference(LaunchSettings.Key.Launcher, "powershell"));
        Assert.True(SettingsPages.Sessions(store, "").ShowFocus);
    }

    [Fact]
    public void DemoSwitchUsesFixturesAndDoesNotWriteRealPreferences()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var saved = Prefs.Memory(("showCount", true));
        using var store = Store.Create(new Dictionary<string, string> { [Store.DemoVariable] = "1" },
            (file, mode, foreign) => fakes.Store(file, clock, mode, saved, foreign));
        Assert.Equal(Store.Mode.Demo, store.AppMode);
        Assert.Null(store.File.Path);
        Assert.Equal(Fixtures.Reminders(store.Now, store.Calendar), store.Reminders);
        Assert.True(store.SetPreference("showCount", false));
        Assert.True(Json.AsFlag(saved.Get("showCount")));
        store.Start();
        Assert.Null(store.Run("1a2b3c4d"));
        Assert.Empty(fakes.Launches);
    }
}
