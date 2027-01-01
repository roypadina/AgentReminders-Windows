namespace AgentReminders;

internal enum SettingsPage { General, PopUps, Sessions, Agents, Phone }
internal sealed record LauncherChoice(Launcher Launcher, string Title, bool Installed);
internal sealed record SessionSettings(ValueList<LauncherChoice> Choices, Launcher Selected, string LauncherCaption,
    bool ShowCustomCommand, string? CustomProblem, bool ShowFocus, string FocusCaption, ValueList<OpenFocus> FocusChoices,
    string CommandCaption, string CloseCaption, bool CanSetCommands);
internal sealed record PopupSetting(PopupCase Case, string Label, PopupStyle Style);
internal sealed record PopupVisibility(PopupPrefs.Kind Kind, string Label, bool All, bool? Claude, bool? Codex);
internal sealed record PhoneTestButton(string Label, bool Enabled, bool Busy, string? Result, bool? Succeeded);

internal static class SettingsPages
{
    internal static string Title(SettingsPage page) => page == SettingsPage.PopUps ? "Pop-ups" : page.ToString();

    internal static SessionSettings Sessions(Store store, string builtInClose)
    {
        var settings = store.Settings;
        var selected = settings.Launcher;
        var choices = Enum.GetValues<Launcher>().Select(l => new LauncherChoice(l, l.Title(), store.IsInstalled(l)))
            .Where(l => l.Installed || l.Launcher == selected || l.Launcher == Launcher.Custom).ToValueList();
        var caption = selected switch
        {
            Launcher.Custom => "Runs your custom command. {script} is the launch command and must be there; {cwd}, {title} and {prompt_file} are optional. Each is inserted already quoted.",
            Launcher.Vscode => "Opens the reminder's folder in VS Code, then the session in the Claude Code extension with the prompt filled in: press Enter to send it. Codex reminders can't open here, reminders set to run automatically wait for your click, and the Claude command below isn't used.",
            _ => "Resume opens the session in a new window even if it is open elsewhere.",
        };
        var focus = selected switch
        {
            Launcher.Custom => "A custom command opens as its line says.",
            Launcher.Vscode => "VS Code always comes to the front: the session waits for you to press Enter.",
            Launcher.WindowsTerminal => "Windows Terminal always comes to the front.",
            _ => $"Open Without Showing opens the window without bringing {selected.Title()} to the front. If {selected.Title()} is already in front, the new window still takes the keyboard.",
        };
        var problem = selected == Launcher.Custom && settings.CustomCommand.Length > 0 && !settings.CustomCommand.Contains("{script}", StringComparison.Ordinal)
            ? "The command needs {script}, the launch script it runs." : null;
        return new(choices, selected, caption, selected == Launcher.Custom, problem, OpenFocus.Supported(selected), focus,
            [OpenFocus.Show, OpenFocus.Keep], "A wrapper you start the agent with. Empty runs the agent itself.",
            $"Added to the prompt of a reminder set to close the session when done. It is an instruction: the agent stops, and you close the window. Empty uses: “{builtInClose}”",
            !store.Foreign);
    }

    internal static ValueList<PopupSetting> Popups(Store store) => Enum.GetValues<PopupCase>()
        .Select(c => new PopupSetting(c, c.Label(), c.Style(store.PopupStyleSettings))).ToValueList();

    internal static ValueList<PopupVisibility> Visibility(Store store)
    {
        var prefs = store.PopupPrefs;
        return Enum.GetValues<PopupPrefs.Kind>().Select(kind => new PopupVisibility(kind, PopupPrefs.Title(kind),
            prefs.All(kind), prefs.Override(kind, AgentKind.Claude), prefs.Override(kind, AgentKind.Codex))).ToValueList();
    }

    internal static bool CanRestorePopupStyles(Store store)
    {
        var settings = store.PopupStyleSettings;
        return Enum.GetValues<PopupCase>().Any(c => c.Style(settings) != c.Style(new Dictionary<PopupCase, PopupStyle>()));
    }

    internal static string GroupRowsTitle(GroupRows rows) => rows == GroupRows.Click ? "Click to expand" : "Always expanded";

    internal const string PopupCaption = "Capsule is one line that opens when you point at it; its pin keeps it open. Hairline is a full card. A reminder back from a snooze, or still due after 10 minutes, comes back; a Capsule then opens fully. After an automatic run, a pop-up says it ran; a failed one is a Hairline card.";
    internal const string GroupRowsCaption = "Two or more at once share one card, a row each. Click to expand opens one row at a time on a click, never on hover; one that came back or failed starts open.";
    internal const string PhoneCaption = "Only reminders set to send go to the phone. The phone gets the title, the kind of action, the folder's name and how late — never the prompt or the command.";
    internal const string AutomaticRunsCaption = "Reminders set to run automatically can start sessions or run commands without asking.";
}

internal sealed partial class Store
{
    internal Dictionary<PopupCase, PopupStyle> PopupStyleSettings => PopupStyles.Decode(Preference("alertStyles"));
    internal GroupRows GroupRows => RawValue.Parse<GroupRows>(Json.AsText(Preference("groupRows"))) ?? GroupRows.Click;

    internal bool RestorePopupStyles() => SetPreference("alertStyles", null);

    internal bool SetPopupStyle(PopupCase @case, PopupStyle style)
    {
        var styles = PopupStyleSettings;
        styles[@case] = style;
        return SetPreference("alertStyles", Json.Object(styles.Select(x => (x.Key.Raw(), (System.Text.Json.Nodes.JsonNode?)x.Value.Raw())).ToArray()));
    }
}


internal sealed class PhoneSettingsModel(Store store)
{
    private bool sending;
    private bool? sent;

    internal PhoneTestButton TestButton => new("Send Test Notification", store.Settings.PhoneReady && !sending && store.AppMode == Store.Mode.App,
        sending, sent is null ? null : sent.Value ? "Sent. Check your phone." : "Couldn't send. Check the server, topic and token, then try again.", sent);

    internal async Task<bool> SendTest()
    {
        if (!TestButton.Enabled) return false;
        sending = true;
        sent = null;
        store.NotifyChanged();
        try
        {
            sent = await store.SendTestPush();
            return sent.Value;
        }
        finally
        {
            sending = false;
            store.NotifyChanged();
        }
    }
}
