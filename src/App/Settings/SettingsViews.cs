using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using PadinaDesign;
using static AgentReminders.LaunchSettings.Key;
using static PadinaDesign.PD;

namespace AgentReminders.App;

internal sealed class SettingsViews
{
    private const string ShowCaption = "Turn a pop-up off for every agent, or set one agent's reminders apart (Same follows All agents). With the full pop-up off, a reminder still counts in the tray; one that failed or did not run by itself always shows. The small pop-up says an agent has a reminder it started, or finished it, with the agent's note, and goes after a few seconds; an open pop-up for that reminder does the same.";
    private const string NtfyCaption = "Only reminders set to Send to phone (by an agent or in the editor) go to the phone. They go when they come due or run late, with an automatic run's result, and when a late rule expires; nothing while alerts are paused. Your own server with an access token, or a topic on the public ntfy.sh; subscribe to the same topic in the ntfy phone app. Anyone who knows a public topic can read it, so pick a long random name. The phone gets the title, the kind of action, the folder's name and how late — never the prompt, the command, paths or session ids. The token and the fallback topic URL (used without the token when the server can't be reached) are encrypted for your Windows account.";
    private readonly Store store;
    private readonly IHostActions host;
    private readonly PhoneSettingsModel phone;
    private Action? refreshStartup, refreshAgents;
    private bool copiedSetup;

    internal PDSettings Root { get; }

    internal SettingsViews(Store store, IHostActions host, SettingsPage initial)
    {
        (this.store, this.host) = (store, host);
        phone = new(store);
        Root = new PDSettings([
            new("General", PDGlyph.Gear, General),
            new("Pop-ups", AppLook.Glyph("rectangle.stack"), Popups),
            new("Sessions", AppLook.Glyph("terminal"), Sessions),
            new("Agents", AppLook.Glyph("sparkles"), Agents),
            new("Phone", AppLook.Glyph("iphone"), Phone),
        ], SettingsPages.Title(initial));
    }

    internal void RefreshActivation()
    {
        if (Root.Open == "General") refreshStartup?.Invoke();
        if (Root.Open == "Agents") refreshAgents?.Invoke();
    }

    private PDPane General()
    {
        PDToggle? startup = null;
        startup = new PDToggle("Start with Windows", host.StartsWithWindows, value =>
        {
            host.StartsWithWindows = value;
            startup!.On = host.StartsWithWindows;
        });
        refreshStartup = () => startup.On = host.StartsWithWindows;
        return new PDPane(
            new PDGroup("", "Default snooze is what a click on Snooze does; its menu has the other times. Agent Reminders can alert you only while it is open.", null,
                startup,
                new PDToggle("Show the count when reminders are due", store.ShowCount, on => store.SetPreference("showCount", on)),
                new PDToggle("Play a sound when a reminder is due", store.PlaySound, on => store.SetPreference("playSound", on)),
                new PDPicker<Remind.Option>("Default snooze", Remind.Snooze.Select(option => (option, option.Title())), store.DefaultSnooze,
                    option => store.SetPreference("defaultSnooze", option.Raw()))),
            new PDGroup("Guide", new PDBlock(Button("Agent Reminders Guide", host.ShowGuide,
                "A short tour: reminders from agents, the panel, one-click resume, and setting up your agents"))),
            host.UpdateSettings(), host.UsageSettings(),
            new PDGroup("About", new PDBlock(new PDFlow(8, Button("About Agent Reminders…", host.ShowAbout,
                "Version, source code and credits"), Button("Support on Ko-fi ☕", OpenSupport, "Open ko-fi.com in the browser")))));
    }

    private static void OpenSupport()
    {
        try { Process.Start(new ProcessStartInfo("https://ko-fi.com/roypadina") { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { }
    }

    private PDPane Popups()
    {
        var restore = Button("Restore Defaults", () =>
        {
            if (store.RestorePopupStyles()) RefreshPage();
        }, "Back to the style each case starts with");
        restore.IsEnabled = SettingsPages.CanRestorePopupStyles(store);
        var styles = SettingsPages.Popups(store).Select(setting =>
        {
            var selector = Choice(setting.Label, Enum.GetValues<PopupStyle>().Select(style => style.ToString()).ToArray(),
                (int)setting.Style, value =>
                {
                    store.SetPopupStyle(setting.Case, (PopupStyle)value);
                    restore.IsEnabled = SettingsPages.CanRestorePopupStyles(store);
                });
            var preview = Button("Preview", () => store.Panels.ShowPreview(setting.Case),
                "Show a made-up reminder in this style; its buttons only close it").Named($"Preview — {setting.Label}");
            return (UIElement)new PDLine(setting.Label, control: new PDFlow(8, selector, preview));
        }).Append(new PDBlock(restore)).ToArray();
        var pane = new PDPane(
            new PDGroup("Show", ShowCaption, null, new PDBlock(ShowGrid())),
            new PDGroup("Pop-ups", SettingsPages.PopupCaption, null, styles),
            new PDGroup("", SettingsPages.GroupRowsCaption, null, new PDPicker<GroupRows>("Reminders in a group",
                Enum.GetValues<GroupRows>().Select(value => (value, SettingsPages.GroupRowsTitle(value))), store.GroupRows,
                value => store.SetPreference("groupRows", value.Raw()))));
        pane.Unloaded += (_, _) => store.Panels.ClosePreview();
        return pane;
    }

    private Grid ShowGrid()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new());
        for (var i = 0; i < 3; i++) grid.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Put(Text("All agents", PDFont.Meta), 0, 1);
        Put(Text("Claude", PDFont.Meta), 0, 2);
        Put(Text("Codex", PDFont.Meta), 0, 3);

        foreach (var setting in SettingsPages.Visibility(store))
        {
            var row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Put(Text(setting.Label, PDFont.Body, wrap: true), row, 0);
            var all = new CheckBox { IsChecked = setting.All, VerticalAlignment = VerticalAlignment.Center }.Named($"{setting.Label}, All agents");
            all.SetResourceReference(FrameworkElement.StyleProperty, "PD.Switch");
            all.Click += (_, _) => Set(null, all.IsChecked);
            Put(all, row, 1);
            AddAgent(AgentKind.Claude, setting.Claude, 2);
            AddAgent(AgentKind.Codex, setting.Codex, 3);

            void Set(AgentKind? agent, bool? value) => store.PopupPrefs = store.PopupPrefs.Set(setting.Kind, agent, value);
            void AddAgent(AgentKind agent, bool? value, int col) => Put(
                Choice($"{setting.Label}, {agent.Title()}", ["Same", "On", "Off"], value is null ? 0 : value.Value ? 1 : 2,
                    index => Set(agent, index == 0 ? null : index == 1)), row, col);
        }
        return grid;

        void Put(FrameworkElement element, int row, int column)
        {
            element.Margin = new Thickness(column == 0 ? 0 : 8, 4, 0, 4);
            element.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }
    }

    private PDPane Sessions()
    {
        var prefs = store.Settings;
        var data = SettingsPages.Sessions(store, LaunchPlanner.BuiltInClose(prefs.Launcher));
        var picker = new PDPicker<Launcher>("Open sessions in", data.Choices.Select(choice => (choice.Launcher, choice.Title)), data.Selected,
            value => { if (store.SetPreference(LaunchSettings.Key.Launcher, value.Raw())) RefreshPage(); }, data.LauncherCaption);
        PDField? custom = null;
        if (data.ShowCustomCommand)
        {
            custom = TextSetting("Custom command", prefs.CustomCommand, CustomCommand, @"wezterm start -- {script}", mono: true,
                saved: line => line.Problem = SettingsPages.Sessions(store, LaunchPlanner.BuiltInClose(prefs.Launcher)).CustomProblem ?? "");
            custom.Problem = data.CustomProblem ?? "";
            custom.IsEnabled = data.CanSetCommands;
        }
        var claude = TextSetting("Claude command", prefs.ClaudeCommand, ClaudeCommand, "claude", mono: true);
        var codex = TextSetting("Codex command", prefs.CodexCommand, CodexCommand, "codex", mono: true);
        claude.IsEnabled = codex.IsEnabled = data.CanSetCommands;

        var done = new PDEditor("When done", prefs.CloseInstruction, _ => { }, height: 76, code: false, hint: "Built-in text") { IsEnabled = data.CanSetCommands };
        var lastClose = prefs.CloseInstruction;
        done.Unloaded += (_, _) => SaveClose();
        done.LostKeyboardFocus += (_, _) => SaveClose();

        return new PDPane(
            new PDGroup("", picker, custom, data.ShowFocus ? null
                : new PDBlock(Text(data.FocusCaption, PDFont.Meta, PDColor.SecondaryInk, wrap: true))),
            data.ShowFocus ? new PDGroup("Showing the session", data.FocusCaption, null,
                new PDPicker<OpenFocus>("When you click", data.FocusChoices.Select(value => (value, value.Title())), prefs.ClickFocus,
                    value => store.SetPreference(ClickFocus, value.Raw())),
                new PDPicker<OpenFocus>("Automatic runs", data.FocusChoices.Select(value => (value, value.Title())), prefs.AutoFocus,
                    value => store.SetPreference(AutoFocus, value.Raw()))) : null,
            new PDGroup("", data.CommandCaption, null, claude, codex),
            new PDGroup("", data.CloseCaption, null, new PDBlock(V(6, Text("When done", PDFont.Body), done))));

        void SaveClose()
        {
            if (data.CanSetCommands && done.Text != lastClose && store.SetPreference(CloseInstruction, done.Text)) lastClose = done.Text;
        }
    }

    private PDPane Phone()
    {
        var settings = store.Settings;
        var status = Text("", PDFont.Caption, wrap: true);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var test = Button("Send Test Notification", async () => await phone.SendTest(), "Send one test push to this topic");
        var resultIcon = new Border { Visibility = Visibility.Collapsed };
        var result = new PDBlock(new PDFlow(8, test, Fill(status, left: resultIcon)));
        result.Loaded += (_, _) => { store.Changed += Update; Update(); };
        result.Unloaded += (_, _) => store.Changed -= Update;
        Update();
        return new PDPane(new PDGroup("ntfy", NtfyCaption, null,
            TextSetting("Server", settings.NtfyServer, NtfyServer, LaunchSettings.DefaultNtfyServer),
            TextSetting("Topic", settings.NtfyTopic, NtfyTopic, "Empty = nothing goes to the phone"),
            Secret("Access token (optional)", Store.TokenKey, () => store.NtfyToken.Length > 0),
            Secret("Fallback topic URL (optional)", Store.FallbackKey, () => store.NtfyFallbackURL.Length > 0, "https://ntfy.sh/…"),
            result));

        void Update()
        {
            var state = phone.TestButton;
            test.IsEnabled = state.Enabled;
            var words = state.Busy ? "Sending…" : state.Result ?? "";
            resultIcon.Visibility = state.Succeeded.HasValue ? Visibility.Visible : Visibility.Collapsed;
            if (state.Succeeded is { } sent)
                resultIcon.Child = Icon(sent ? PDGlyph.Check : PDGlyph.Warning, 14,
                    PDColor.RoleInk(sent ? PDRole.Ready : PDRole.Fix)).Margin(0, 0, 6);
            if (status.Text != words)
            {
                status.Text = words;
                if (words.Length > 0) MainView.Announce(status, words);
            }
        }
    }

    private PDSecret Secret(string title, string key, Func<bool> hasValue, string hint = "")
    {
        PDSecret? secret = null;
        var committing = false;
        PDButton? clear = null;
        clear = Button("Clear", () => Save(""), $"Clear {title}");
        clear.IsEnabled = hasValue();
        secret = new PDSecret(title, _ => { }, hasValue() ? "Saved" : hint, width: 175, button: clear);
        secret.Box.LostKeyboardFocus += (_, _) => Commit();
        secret.Unloaded += (_, _) => Commit();
        return secret;

        void Commit()
        {
            if (!committing && secret!.Box.Password is { Length: > 0 } changed) Save(changed);
        }

        void Save(string value)
        {
            if (committing) return;
            committing = true;
            try
            {
                if (!store.SetPhoneSecret(key, value))
                {
                    secret!.Problem = "Couldn’t save this setting.";
                    return;
                }
                secret!.Problem = "";
                secret.Box.Clear();
                clear!.IsEnabled = hasValue();
                PDHint.SetText(secret.Box, clear.IsEnabled ? "Saved" : hint);
            }
            finally { committing = false; }
        }
    }

    private PDPane Agents()
    {
        var statusGroup = new PDGroup("", "The skill is a file in your Claude Code skills folder; the note is a marked block in Codex's AGENTS.md. Remove takes out exactly what Install added.", null);
        var setupError = "";
        var setup = Button(copiedSetup ? "Copied" : "Copy Setup Prompt", () => { }, "Copy the text to paste into an agent");
        setup.Click += (_, _) =>
        {
            if (!ReminderEditor.Copy(AgentSetup.Prompt, setup)) return;
            copiedSetup = true;
            setup.Label("Copied");
        };
        var automaticRuns = ReminderEditor.Toggle("Allow automatic runs", "bolt.fill", store.AllowsAutomaticRuns,
            on => store.SetPreference(AllowAutomaticRuns, on));
        automaticRuns.IsEnabled = !store.Foreign;
        refreshAgents = ReadStatus;
        ReadStatus();
        return new PDPane(statusGroup,
            new PDGroup("", "Agents add reminders with the `agent-reminders` command.", null,
                new PDBlock(new PDFlow(8, setup, Button("Show Agent Guide", host.ShowAgentGuide, "What agents read about agent-reminders")))),
            new PDGroup("Automatic runs", "A reminder set to run automatically resumes its session, starts one or runs its shell command by itself when it is due, and shows that it ran. Off: it waits for your click, like every other reminder. Agents can set reminders to run automatically, but no agent-reminders command turns this on.", null,
                automaticRuns));

        void ReadStatus()
        {
            var (path, onPath) = host.CommandLine;
            var canInstall = store.AppMode == Store.Mode.App && !store.Foreign;
            var env = canInstall ? Paths.Environment : null;
            var claude = env is null ? null : AgentSetup.ClaudeConfig(env);
            var codex = env is null ? null : AgentSetup.CodexHome(env);
            statusGroup.Set(
                new PDLine("agent-reminders command", control: onPath ? new PDPill("On PATH", PDGlyph.Check, PDRole.Done)
                    : new PDFlow(6, Text("Not on PATH: use the full path", PDFont.Meta, PDColor.SecondaryInk, wrap: true),
                        Button("Copy", () => ReminderEditor.Copy(path, statusGroup), "Copy the full path"))),
                SetupLine("Claude Code skill", claude is not null && AgentSetup.IsClaudeInstalled(claude), canInstall,
                    () => AgentSetup.InstallClaude(claude!), () => AgentSetup.UninstallClaude(claude!)),
                SetupLine("Codex AGENTS.md note", codex is not null && AgentSetup.IsCodexInstalled(codex), canInstall,
                    () => AgentSetup.InstallCodex(codex!), () => AgentSetup.UninstallCodex(codex!)),
                setupError.Length == 0 ? null : new PDBanner(setupError));
        }

        PDLine SetupLine(string title, bool installed, bool enabled, Action install, Action remove)
        {
            var button = Button(installed ? "Remove" : "Install", () =>
            {
                var focus = LiveFocus.Capture(statusGroup);
                try { (installed ? remove : install)(); setupError = ""; }
                catch (Exception error) when (error is AgentSetup.SetupError or IOException or UnauthorizedAccessException or ArgumentException)
                { setupError = error.Message; }
                ReadStatus();
                if (setupError.Length > 0) MainView.Announce(statusGroup, setupError);
                focus?.Restore(statusGroup);
            }, installed ? "Take out what Install added" : "Add it for this agent");
            button.IsEnabled = enabled;
            AutomationProperties.SetAutomationId(button, title);
            AutomationProperties.SetName(button, $"{(installed ? "Remove" : "Install")} {title}");
            return new PDLine(title, control: new PDFlow(8,
                new PDPill(installed ? "Installed" : "Not installed", installed ? PDGlyph.Check : "\uEA3A", installed ? PDRole.Done : PDRole.Quiet),
                button));
        }
    }

    private PDField TextSetting(string title, string value, string key, string hint = "", string caption = "", bool mono = false,
        Action<PDField>? saved = null)
    {
        PDField? field = null;
        PDLater? later = null;
        later = new(TimeSpan.FromMilliseconds(400), Save);
        field = new PDField(title, value, _ => later.Start(), hint, caption, width: 235, mono: mono);
        field.Box.LostKeyboardFocus += (_, _) => Save();
        field.Unloaded += (_, _) => Save();
        return field;

        void Save()
        {
            later?.Stop();
            if (field is null || !field.IsEnabled || field.Box.Text == value) return;
            if (store.SetPreference(key, field.Box.Text))
            {
                value = field.Box.Text;
                field.Problem = "";
                saved?.Invoke(field);
            }
            else field.Problem = "Couldn’t save this setting.";
        }
    }

    private void RefreshPage()
    {
        var page = Root.Open;
        var focus = LiveFocus.Capture(Root);
        Root.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (Root.Open != page || !Root.IsLoaded) return;
            Root.Refresh();
            focus?.Restore(Root);
        });
    }

    private static ComboBox Choice(string title, string[] choices, int selected, Action<int> choose)
    {
        var box = new ComboBox { ItemsSource = choices, SelectedIndex = selected, MinWidth = 63 }.Named(title);
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) choose(box.SelectedIndex); };
        box.PreviewMouseWheel += (_, e) =>
        {
            if (box.IsDropDownOpen || ParentPane(box) is not { } scroll) return;
            e.Handled = true;
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset - e.Delta / 3.0);
        };
        return box;
    }

    private static PDPane? ParentPane(DependencyObject element)
    {
        for (var parent = System.Windows.Media.VisualTreeHelper.GetParent(element); parent is not null;
            parent = System.Windows.Media.VisualTreeHelper.GetParent(parent))
            if (parent is PDPane pane) return pane;
        return null;
    }

    private static PDButton Button(string title, Action action, string tip) =>
        new(title, action, tip, small: true) { HorizontalAlignment = HorizontalAlignment.Left };
}
