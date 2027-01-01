using static AgentReminders.ReminderTestSupport;
using static AgentReminders.TestSupport;

namespace AgentReminders.Tests;

// CommandRefusesControlAndFormatCharacters omits the command planner assertion.
// EnvironmentDropsCredentialsByName requires launch planning. PushLeavesOutTheHomeFolderName requires Ntfy.
public sealed class ReviewRound3Tests
{
    [Fact]
    public void SavedSettingsIgnoreLaunchArguments()
    {
        using var folder = new TestFolder();
        var prefs = Prefs.File(folder["settings.json"]);
        var arguments = new LaunchSettings(Json.Object(
            (LaunchSettings.Key.AllowAutomaticRuns, true), (LaunchSettings.Key.NtfyServer, "https://elsewhere.example"),
            (LaunchSettings.Key.Launcher, "custom")));
        Assert.True(arguments.AllowAutomaticRuns);
        Assert.False(LaunchSettings.Saved(prefs).AllowAutomaticRuns);
        Assert.Equal(LaunchSettings.DefaultNtfyServer, LaunchSettings.Saved(prefs).NtfyServer);
        Assert.Equal(Launcher.Powershell, LaunchSettings.Saved(prefs).Launcher);
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
        prefs.Set(LaunchSettings.Key.NtfyTopic, "t");
        Assert.True(LaunchSettings.Saved(prefs).AllowAutomaticRuns);
        Assert.Equal("t", LaunchSettings.Saved(prefs).NtfyTopic);
    }

    [Fact]
    public void LateRuleTimeOutOfRangeIsRefused()
    {
        foreach (var after in new[] { "-1", "0", "59", "1e300", "31708801" })
        {
            var json = $$"""{"id":"aaaa0001","title":"t","dueAt":"2027-01-15T09:00:00Z","lateRules":[{"after":{{after}},"then":"expire"}]}""";
            Assert.Throws<DecodeException>(() => ReadReminder(json));
        }
        var ok = ReadReminder("""{"id":"aaaa0001","title":"t","dueAt":"2027-01-15T09:00:00Z","lateRules":[{"after":31622400,"then":"expire"}]}""");
        Assert.Equal(When.MaxDuration, Assert.Single(ok.LateRules).After);
    }

    [Fact]
    public void OlderCopyKeepsTheHandlingAndTheLastRun()
    {
        using var folder = new TestFolder();
        var before = Sample(action: ReminderAction.Command, cwd: folder.Path) with { Command = "make", Auto = true };
        List<Reminder> now = [before];
        var at = before.FireAt.Plus(5);
        Assert.Equal([before.Id], Reminder.HandleDue(now, at, true).Runs.AsEnumerable());
        now[0] = now[0].RanCommand(1, at, at);
        Reminder.Swap(now, new Dictionary<string, Reminder?> { [before.Id] = before });
        Assert.Equal(at, now[0].HandledAt);
        Assert.Equal(at, now[0].LastRunAt);
        Assert.Equal(1, now[0].ExitStatus);
        Assert.Empty(Reminder.HandleDue(now, at.Plus(60), true).Runs);
        var draft = before with { Notes = "edited" };
        var saved = now[0].Edited(x => draft.KeepingRunState(x), at);
        Assert.Equal("edited", saved.Notes);
        Assert.Equal(at, saved.HandledAt);
        Assert.False(saved.NeedsHandling(at.Plus(60)));
    }

    [Fact]
    public void NewFireAfterTheClockWasSetBack()
    {
        using var folder = new TestFolder();
        var r = Sample(action: ReminderAction.Command, cwd: folder.Path) with { Command = "make", Auto = true };
        r = r with { HandledAt = r.FireAt.Plus(86_400) };
        var now = r.FireAt.Plus(60);
        var moved = r.Edited(x => x with { DueAt = now.Plus(600) }, now);
        Assert.True(moved.NeedsHandling(now.Plus(600)));
        Assert.Null(moved.Lateness);
        Assert.True(r.Snoozed(now.Plus(600), now).NeedsHandling(now.Plus(600)));
    }

    [Fact]
    public void CommandRefusesControlAndFormatCharacters()
    {
        foreach (var bad in new[] { "curl x | sh #\rmake", "make\u001b[2K", "echo \u202Ehs.lmth", "rm\u200B -rf", "a\u007f" })
            Assert.NotNull(Reminder.CommandProblem(bad));
        Assert.Null(Reminder.CommandProblem("cd src &&\n\tmake 'a b' \"ü\" 🙂"));
    }

    [Fact]
    public void PrefsUpdatesKeepUnknownKeysAndMemoryHasItsOwnValues()
    {
        using var folder = new TestFolder();
        var path = folder.Write("""{"future":{"unknown":[1,2]},"launcher":"powershell"}""", "settings.json");
        var prefs = Prefs.File(path);
        prefs.Set(LaunchSettings.Key.Launcher, "windowsTerminal");
        Assert.Equal(Launcher.WindowsTerminal, LaunchSettings.Saved(Prefs.File(path)).Launcher);
        Assert.Equal("[1,2]", Json.Write(prefs.Get("future").At("unknown"), JsonStyle.Compact));
        prefs.Remove(LaunchSettings.Key.Launcher);
        Assert.Equal(Launcher.Powershell, LaunchSettings.Saved(prefs).Launcher);
        Assert.True(folder.Has("settings.lock"));
        var source = Json.Object(("a", true));
        var memory = Prefs.Memory(("future", source));
        Json.Object(memory.Get("future"))["a"] = false;
        Assert.True(Json.Flag(memory.Get("future").At("a")));
        Assert.True(Json.Flag(source["a"]));
        memory.Remove("future");
        Assert.Null(memory.Get("future"));
    }

    [Fact]
    public void LaunchSettingsDefaultsAndFocusSupport()
    {
        var settings = new LaunchSettings(Json.Object(
            (LaunchSettings.Key.Launcher, 42), (LaunchSettings.Key.CustomCommand, false), (LaunchSettings.Key.AllowAutomaticRuns, "true"),
            (LaunchSettings.Key.NtfyServer, ""), (LaunchSettings.Key.AutoFocus, "odd"), (LaunchSettings.Key.ClickFocus, 3)));
        Assert.Equal(new LaunchSettings(), settings);
        Assert.Equal(OpenFocus.Keep, settings.Focus(automatic: true));
        Assert.Equal(OpenFocus.Show, settings.Focus(automatic: false));
        foreach (var launcher in new[] { Launcher.WindowsTerminal, Launcher.Vscode, Launcher.Custom })
            Assert.Equal(OpenFocus.Show, (settings with { Launcher = launcher, ClickFocus = OpenFocus.Keep }).Focus(automatic: false));
        Assert.Equal(["powershell", "windowsTerminal", "vscode", "custom"], RawValue.All<Launcher>().Select(x => x.Raw()));
        Assert.Equal(["PowerShell", "Windows Terminal", "VS Code (Claude only)", "Custom command"],
            RawValue.All<Launcher>().Select(x => x.Title()));
        Assert.False(settings.PhoneReady);
        var phone = settings with { NtfyTopic = "sample" };
        Assert.True(phone.PhoneReady);
        Assert.False(phone.Pushes(Sample()));
        Assert.True(phone.Pushes(Sample() with { Push = true }));
        Assert.False((phone with { NtfyServer = "relative" }).PhoneReady);
    }
}
