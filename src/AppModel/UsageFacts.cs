namespace AgentReminders;

internal static class UsageFacts
{
    internal static string Bucket(int count) => count switch
    {
        <= 0 => "0", <= 2 => "1-2", <= 5 => "3-5", <= 10 => "6-10", _ => "11+",
    };

    internal static string Flag(bool on) => on ? "true" : "false";
    internal static ValueList<string> LaunchCounts(bool wasRunning) => wasRunning ? ["launches", "uncleanExits"] : ["launches"];

    // These values are the Windows kit's inputs, independently of the update window and install paths.
    internal static Dictionary<string, string> KitSettings(string installSource, bool? dailyChecks, string? cadence, bool autoInstall,
        bool skippedVersion, bool updaterAvailable = true)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["installSource"] = installSource };
        values["updateChecks"] = !updaterAvailable ? "none" : dailyChecks switch
        {
            false => "off",
            null => "unset",
            _ => cadence is "rightAway" or "weekly" or "never" ? cadence : autoInstall ? "never" : "rightAway",
        };
        if (updaterAvailable)
        {
            values["autoInstall"] = Flag(autoInstall);
            values["skippedVersion"] = Flag(skippedVersion);
        }
        return values;
    }
}

internal sealed partial class Store
{
    // The app supplies the kit's sink. Fixture and demo calls never report or store counters.
    internal event Action<string>? UsageCounted;
    internal event Action? UsageTick;
    internal event Action? ManualAction;
    internal event Action? LaunchFailed;

    internal void Count(string name)
    {
        if (AppMode == Mode.App) UsageCounted?.Invoke(name);
    }

    internal void CountLaunch(bool wasRunning)
    {
        foreach (var key in UsageFacts.LaunchCounts(wasRunning)) Count(key);
    }

    internal int RemindersActedOn => Math.Max(0, Json.AsInt(Preference("remindersActedOn")) ?? 0);

    private void CountActed(bool automatic)
    {
        if (AppMode != Mode.App) return;
        // A settings file problem must not interrupt the automatic queue after a run has already started.
        TrySetPreference("remindersActedOn", Math.Min((long)int.MaxValue, RemindersActedOn + 1L));
        if (!automatic) ManualAction?.Invoke();
    }

    internal Dictionary<string, string> UsageSettings(bool launchAtLogin = false)
    {
        var s = Settings;
        var styles = PopupStyleSettings;
        var popup = PopupPrefs;
        return new(StringComparer.Ordinal)
        {
            ["launcher"] = s.Launcher.Raw(),
            ["customCommand"] = UsageFacts.Flag(s.CustomCommand.Length > 0),
            ["claudeCommand"] = UsageFacts.Flag(s.ClaudeCommand.Length > 0),
            ["codexCommand"] = UsageFacts.Flag(s.CodexCommand.Length > 0),
            ["closeInstruction"] = UsageFacts.Flag(s.CloseInstruction.Length > 0),
            ["automaticRuns"] = UsageFacts.Flag(s.AllowAutomaticRuns),
            ["autoFocus"] = s.AutoFocus.Raw(),
            ["clickFocus"] = s.ClickFocus.Raw(),
            ["phonePush"] = UsageFacts.Flag(s.PhoneReady),
            ["phoneSelfHosted"] = UsageFacts.Flag(s.PhoneReady && s.NtfyServer != LaunchSettings.DefaultNtfyServer),
            ["defaultSnooze"] = DefaultSnooze.Raw(),
            ["playSound"] = UsageFacts.Flag(PlaySound),
            ["showCount"] = UsageFacts.Flag(ShowCount),
            ["styleDue"] = PopupCase.Due.Style(styles).Raw(),
            ["styleReturned"] = PopupCase.Returned.Style(styles).Raw(),
            ["styleRan"] = PopupCase.RanAutomatically.Style(styles).Raw(),
            ["groupRows"] = GroupRows.Raw(),
            ["scheduled"] = UsageFacts.Bucket(Reminders.Count(r => r.Status == ReminderStatus.Scheduled)),
            ["launchAtLogin"] = UsageFacts.Flag(launchAtLogin),
            ["popupDue"] = UsageFacts.Flag(popup.All(PopupPrefs.Kind.Due)),
            ["popupRan"] = UsageFacts.Flag(popup.All(PopupPrefs.Kind.Ran)),
            ["popupMarks"] = UsageFacts.Flag(popup.All(PopupPrefs.Kind.Marks)),
            ["popupOverrides"] = UsageFacts.Bucket(popup.Values.Keys.Count(key => key.Contains('.'))),
            ["mainFilter"] = RawValue.Parse<MainFilter>(Json.AsText(Preference("mainFilter")))?.Raw() ?? "default",
            ["mainGroup"] = RawValue.Parse<MainGroup>(Json.AsText(Preference("mainGroup")))?.Raw() ?? "default",
        };
    }

    internal ValueList<string> FeedbackDiagnostics()
    {
        var s = Settings;
        return [$"Launcher: {s.Launcher.Raw()}", $"Automatic runs: {(s.AllowAutomaticRuns ? "on" : "off")}",
            $"Phone push: {(s.PhoneReady ? "on" : "off")}"];
    }
}
