namespace AgentReminders.Tests;

// Homebrew, bundle layout and Sparkle defaults are macOS-specific. The Windows kit supplies install source and updater state.
public sealed class UsageKitTests
{
    [Fact]
    public void UpdateSettings()
    {
        Assert.Equal("none", UsageFacts.KitSettings("setup", null, null, false, false, updaterAvailable: false)["updateChecks"]);
        var defaults = UsageFacts.KitSettings("setup", null, null, false, false);
        Assert.Equal("unset", defaults["updateChecks"]);
        Assert.Equal("false", defaults["autoInstall"]);
        Assert.Equal("false", defaults["skippedVersion"]);
        Assert.Equal("rightAway", UsageFacts.KitSettings("setup", true, null, false, false)["updateChecks"]);
        Assert.Equal("weekly", UsageFacts.KitSettings("setup", true, "weekly", false, false)["updateChecks"]);
        Assert.Equal("never", UsageFacts.KitSettings("setup", true, "never", false, false)["updateChecks"]);
        var skipped = UsageFacts.KitSettings("setup", false, null, true, true);
        Assert.Equal("off", skipped["updateChecks"]);
        Assert.Equal("true", skipped["autoInstall"]);
        Assert.Equal("true", skipped["skippedVersion"]);
    }

    [Fact]
    public void LaunchCounts()
    {
        Assert.Equal(new ValueList<string>(["launches"]), UsageFacts.LaunchCounts(wasRunning: false));
        Assert.Equal(new ValueList<string>(["launches", "uncleanExits"]), UsageFacts.LaunchCounts(wasRunning: true));
    }

    [Fact]
    public void KitValuesFitTheRelay()
    {
        foreach (var v in UsageFacts.KitSettings("setup", true, "weekly", true, false).Values)
            Assert.Matches("^[A-Za-z0-9+.-]{1,16}$", v);
    }

    [Fact]
    public void UsageSettingsUseMacKeysAndNeverIncludeSettingsTextOrReminderData()
    {
        var prefs = Prefs.Memory((LaunchSettings.Key.ClaudeCommand, "fictional wrapper"), (LaunchSettings.Key.NtfyTopic, "example-only"),
            (LaunchSettings.Key.NtfyServer, "https://push.example"), ("showCount", false), ("defaultSnooze", "minutes10"),
            ("groupRows", "always"), ("mainFilter", "snoozed"), ("mainGroup", "folder"));
        using var store = Fixtures.SampleStore(new Clock(), prefs);
        store.PopupPrefs = store.PopupPrefs.Set(PopupPrefs.Kind.Due, AgentKind.Codex, false);
        store.SetPopupStyle(PopupCase.RanAutomatically, PopupStyle.Hairline);
        var settings = store.UsageSettings(launchAtLogin: true);
        Assert.Equal("true", settings["claudeCommand"]);
        Assert.Equal("true", settings["phonePush"]);
        Assert.Equal("true", settings["phoneSelfHosted"]);
        Assert.Equal("false", settings["showCount"]);
        Assert.Equal("minutes10", settings["defaultSnooze"]);
        Assert.Equal("always", settings["groupRows"]);
        Assert.Equal("snoozed", settings["mainFilter"]);
        Assert.Equal("folder", settings["mainGroup"]);
        Assert.Equal("true", settings["launchAtLogin"]);
        Assert.Equal("hairline", settings["styleRan"]);
        Assert.Equal("1-2", settings["popupOverrides"]);
        Assert.Equal("6-10", settings["scheduled"]);
        // The relay refuses a whole report for one key it does not know: add a new one there first.
        string[] known = ["autoFocus", "automaticRuns", "claudeCommand", "clickFocus", "closeInstruction", "codexCommand", "customCommand",
            "defaultSnooze", "groupRows", "launchAtLogin", "launcher", "mainFilter", "mainGroup", "phonePush", "phoneSelfHosted", "playSound",
            "popupDue", "popupMarks", "popupOverrides", "popupRan", "scheduled", "showCount", "styleDue", "styleRan", "styleReturned"];
        Assert.Equal(known, settings.Keys.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("fictional wrapper", settings.Values);
        Assert.DoesNotContain("example-only", settings.Values);
        Assert.DoesNotContain("https://push.example", settings.Values);
        Assert.All(settings.Values, value => Assert.Matches("^[A-Za-z0-9+.-]{1,16}$", value));
        Assert.Equal(new ValueList<string>(["Launcher: powershell", "Automatic runs: off", "Phone push: on"]), store.FeedbackDiagnostics());
    }
}
