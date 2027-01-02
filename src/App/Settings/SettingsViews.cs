using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using PadinaDesign;
using PadinaKit;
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
    private string shownPreferences;
    private bool copiedSetup;

    internal PDSettings Root { get; }

    internal SettingsViews(Store store, IHostActions host, SettingsPage initial)
    {
        (this.store, this.host) = (store, host);
        phone = new(store);
        shownPreferences = store.SettingsSnapshot;
        Root = new PDSettings([
            new("General", PDGlyph.Gear, General),
            new("Pop-ups", AppLook.Glyph("rectangle.stack"), Popups),
            new("Sessions", AppLook.Glyph("terminal"), Sessions),
            new("Agents", AppLook.Glyph("sparkles"), Agents),
            new("Phone", AppLook.Glyph("iphone"), Phone),
        ], SettingsPages.Title(initial), opened: _ => shownPreferences = store.SettingsSnapshot);
    }

    internal void RefreshActivation()
    {
        store.ReloadSettings();
        if (shownPreferences != store.SettingsSnapshot)
        {
            shownPreferences = store.SettingsSnapshot;
            Root.Refresh();
        }
        if (Root.Open == "General") refreshStartup?.Invoke();
        if (Root.Open == "Agents") refreshAgents?.Invoke();
    }

    private PDPane General()
    {
        var startup = ToggleSetting("Start with Windows", () => host.StartsWithWindows, value =>
        {
            host.StartsWithWindows = value;
            return host.StartsWithWindows == value;
        });
        refreshStartup = () => startup.On = host.StartsWithWindows;
        return new PDPane(
            new PDGroup("", "Default snooze is what a click on Snooze does; its menu has the other times. Agent Reminders can alert you only while it is open.", null,
                startup,
                ToggleSetting("Show the count when reminders are due", () => store.ShowCount, on => store.SetPreference("showCount", on)),
                ToggleSetting("Play a sound when a reminder is due", () => store.PlaySound, on => store.SetPreference("playSound", on)),
                PickerSetting("Default snooze", Remind.Snooze.Select(option => (option, option.Title())), () => store.DefaultSnooze,
                    option => store.SetPreference("defaultSnooze", option.Raw()))),
            HistoryGroup(new NoticeDaysSetting(store.HistoryDays, store.CountHistory, (days, at) =>
                Root.Dispatcher.InvokeAsync(() => store.SetHistoryDays(days, at)).Task.Unwrap())),
            new PDGroup("Guide", new PDBlock(Button("Agent Reminders Guide", host.ShowGuide,
                "A short tour: reminders from agents, the panel, one-click resume, and setting up your agents"))),
            host.UpdateSettings(), host.UsageSettings(),
            new PDGroup("About", new PDBlock(new PDFlow(8, Button("About Agent Reminders…", host.ShowAbout,
                "Version, source code and credits"), Button("Support on Ko-fi ☕", OpenSupport, "Open ko-fi.com in the browser")))));
    }

    internal static PDGroup HistoryGroup(NoticeDaysSetting setting) =>
        new("Notification History", "Kept on this PC and never sent anywhere.", null, setting);

    private static void OpenSupport()
    {
        try { Process.Start(new ProcessStartInfo("https://ko-fi.com/roypadina") { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { }
    }

    private PDPane Popups()
    {
        var restoreProblem = Text("", PDFont.Caption, PDColor.RoleInk(PDRole.Fix), wrap: true);
        var restore = Button("Restore Defaults", () =>
        {
            if (SaveSetting(store.RestorePopupStyles, () => { }, words => ShowProblem(restoreProblem, words))) RefreshPage();
        }, "Back to the style each case starts with");
        ShowProblem(restoreProblem, "");
        restore.IsEnabled = SettingsPages.CanRestorePopupStyles(store);
        var styles = SettingsPages.Popups(store).Select(setting =>
        {
            PDLine? line = null;
            var selector = ChoiceSetting(setting.Label, Enum.GetNames<PopupStyle>(),
                () => (int)setting.Case.Style(store.PopupStyleSettings), value => store.SetPopupStyle(setting.Case, (PopupStyle)value),
                words => line!.Problem = words, () => restore.IsEnabled = SettingsPages.CanRestorePopupStyles(store));
            var preview = Button("Preview", () => store.Panels.ShowPreview(setting.Case),
                "Show a made-up reminder in this style; its buttons only close it").Named($"Preview — {setting.Label}");
            return (UIElement)(line = new PDLine(setting.Label, control: new PDFlow(8, selector, preview)));
        }).Append(new PDBlock(V(4, restore, restoreProblem))).ToArray();
        var pane = new PDPane(
            new PDGroup("Show", ShowCaption, null, new PDBlock(ShowGrid())),
            new PDGroup("Pop-ups", SettingsPages.PopupCaption, null, styles),
            new PDGroup("", SettingsPages.GroupRowsCaption, null, PickerSetting("Reminders in a group",
                Enum.GetValues<GroupRows>().Select(value => (value, SettingsPages.GroupRowsTitle(value))), () => store.GroupRows,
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
            var problem = Text("", PDFont.Caption, PDColor.RoleInk(PDRole.Fix), wrap: true);
            all.SetResourceReference(FrameworkElement.StyleProperty, "PD.Switch");
            all.Click += (_, _) => SaveSetting(() => Set(null, all.IsChecked), () => all.IsChecked = store.PopupPrefs.All(setting.Kind),
                words => ShowProblem(problem, words));
            Put(all, row, 1);
            AddAgent(AgentKind.Claude, 2);
            AddAgent(AgentKind.Codex, 3);
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            Put(problem, row + 1, 0);
            Grid.SetColumnSpan(problem, 4);
            ShowProblem(problem, "");

            bool Set(AgentKind? agent, bool? value) =>
                store.SetPreference("popupShow", store.PopupPrefs.Set(setting.Kind, agent, value).ToJson());

            void AddAgent(AgentKind agent, int col) => Put(
                ChoiceSetting($"{setting.Label}, {agent.Title()}", ["Same", "On", "Off"],
                    () => Index(store.PopupPrefs.Override(setting.Kind, agent)), index => Set(agent, index == 0 ? null : index == 1),
                    words => ShowProblem(problem, words)), row, col);

            static int Index(bool? value) => value is null ? 0 : value.Value ? 1 : 2;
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
        var picker = PickerSetting("Open sessions in", data.Choices.Select(choice => (choice.Launcher, choice.Title)), () => store.Settings.Launcher,
            value => store.SetPreference(LaunchSettings.Key.Launcher, value.Raw()), data.LauncherCaption, RefreshPage);
        PDField? custom = null;
        if (data.ShowCustomCommand)
        {
            custom = TextSetting("Custom command", () => store.Settings.CustomCommand, CustomCommand, @"wezterm start -- {script}", mono: true,
                saved: line => line.Problem = SettingsPages.Sessions(store, LaunchPlanner.BuiltInClose(prefs.Launcher)).CustomProblem ?? "");
            custom.Problem = data.CustomProblem ?? "";
            custom.IsEnabled = data.CanSetCommands;
        }
        var claude = TextSetting("Claude command", () => store.Settings.ClaudeCommand, ClaudeCommand, "claude", mono: true);
        var codex = TextSetting("Codex command", () => store.Settings.CodexCommand, CodexCommand, "codex", mono: true);
        claude.IsEnabled = codex.IsEnabled = data.CanSetCommands;

        var done = new PDEditor("When done", prefs.CloseInstruction, _ => { }, height: 76, code: false, hint: "Built-in text") { IsEnabled = data.CanSetCommands };
        var lastClose = prefs.CloseInstruction;
        done.Unloaded += (_, _) => SaveClose();
        done.LostKeyboardFocus += (_, _) => SaveClose();

        return new PDPane(
            new PDGroup("", picker, custom, data.ShowFocus ? null
                : new PDBlock(Text(data.FocusCaption, PDFont.Meta, PDColor.SecondaryInk, wrap: true))),
            data.ShowFocus ? new PDGroup("Showing the session", data.FocusCaption, null,
                PickerSetting("When you click", data.FocusChoices.Select(value => (value, value.Title())), () => store.Settings.ClickFocus,
                    value => store.SetPreference(ClickFocus, value.Raw())),
                PickerSetting("Automatic runs", data.FocusChoices.Select(value => (value, value.Title())), () => store.Settings.AutoFocus,
                    value => store.SetPreference(AutoFocus, value.Raw()))) : null,
            new PDGroup("", data.CommandCaption, null, claude, codex),
            new PDGroup("", data.CloseCaption, null, new PDBlock(V(6, Text("When done", PDFont.Body), done))));

        void SaveClose()
        {
            if (!data.CanSetCommands || done.Text == lastClose) return;
            SaveSetting(() => store.SetPreference(CloseInstruction, done.Text), () => done.Text = store.Settings.CloseInstruction,
                words => done.Problem = words);
            lastClose = done.Text;
        }
    }

    private PDPane Phone()
    {
        var status = Text("", PDFont.Caption, wrap: true);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        PDField server = null!, topic = null!;
        PDSecret token = null!, fallback = null!;
        Action updateToken = null!, updateFallback = null!;
        var test = Button("Send Test Notification", async () => await phone.SendTest(), "Send one test push to this topic");
        var resultIcon = new Border { Visibility = Visibility.Collapsed };
        var result = new PDBlock(new PDFlow(8, test, Fill(status, left: resultIcon)));
        result.Loaded += (_, _) => { store.Changed += Update; Update(); };
        result.Unloaded += (_, _) => store.Changed -= Update;
        server = TextSetting("Server", () => store.Settings.NtfyServer, NtfyServer, LaunchSettings.DefaultNtfyServer, edited: Edited);
        topic = TextSetting("Topic", () => store.Settings.NtfyTopic, NtfyTopic, "Empty = nothing goes to the phone", edited: Edited);
        token = Secret("Access token (optional)", Store.TokenKey, Edited, out updateToken);
        fallback = Secret("Fallback topic URL (optional)", Store.FallbackKey, Edited, out updateFallback, "https://ntfy.sh/…");
        Update();
        return new PDPane(new PDGroup("ntfy", NtfyCaption, null, server, topic, token, fallback, result));

        void Edited()
        {
            phone.Invalidate();
            Update();
        }

        void Update()
        {
            var state = phone.TestButton;
            test.IsEnabled = state.Enabled && server.Box.Text == store.Settings.NtfyServer && topic.Box.Text == store.Settings.NtfyTopic &&
                token.Box.Password.Length == 0 && fallback.Box.Password.Length == 0;
            updateToken();
            updateFallback();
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

    private PDSecret Secret(string title, string key, Action edited, out Action refresh, string hint = "")
    {
        PDSecret secret = null!;
        var committing = false;
        string? serverAtInput = null;
        var clear = Button("Clear", () => Save(""), $"Clear {title}");
        var saveProblem = "";
        secret = new PDSecret(title, value =>
        {
            if (committing) return;
            serverAtInput = value.Length == 0 ? null : serverAtInput ?? store.Settings.NtfyServer;
            edited();
        }, hint, width: 175, button: clear);
        secret.Box.LostKeyboardFocus += (_, _) => Commit();
        secret.Unloaded += (_, _) => Commit();
        refresh = Update;
        return secret;

        void Update()
        {
            var server = store.PhoneSecretServer(key);
            var different = server is not null && server != store.Settings.NtfyServer;
            clear.IsEnabled = server is not null && !different;
            PDHint.SetText(secret.Box, clear.IsEnabled ? "Saved" : hint);
            var credential = key == Store.TokenKey ? "a token" : "a fallback URL";
            var serverNote = different ? $"Saved for {server}. Enter {credential} for this one." : "";
            secret.Problem = string.Join(" ", new[] { saveProblem, serverNote }.Where(words => words.Length > 0));
        }

        void Commit()
        {
            if (!committing && secret.Box.Password is { Length: > 0 } changed) Save(changed);
        }

        void Save(string value)
        {
            if (committing) return;
            committing = true;
            try
            {
                SaveSetting(() => (value.Length == 0 || serverAtInput == store.Settings.NtfyServer) &&
                    store.SetPhoneSecret(key, value), () => secret.Box.Clear(), words => saveProblem = words);
                secret.Box.Clear();
                serverAtInput = null;
            }
            finally { committing = false; }
            edited();
        }
    }

    private PDPane Agents()
    {
        var statusGroup = new PDGroup("", "The skill is a file in your Claude Code skills folder; the note is a marked block in Codex's AGENTS.md. Remove takes out exactly what Install added.", null);
        var setupError = "";
        var setup = Button(copiedSetup ? "Copied" : "Copy Setup Prompt", () => { }, "Copy the text to paste into an agent");
        var clipboardStatus = Text("", PDFont.Caption, PDColor.RoleInk(PDRole.Fix), wrap: true);
        ShowProblem(clipboardStatus, "");
        setup.Click += async (_, _) =>
        {
            copiedSetup = await Copy(AgentSetup.Prompt, setup);
            setup.Label(copiedSetup ? "Copied" : "Copy Setup Prompt");
        };
        var automaticRuns = ToggleSetting("Allow automatic runs", () => store.AllowsAutomaticRuns,
            on => store.SetPreference(AllowAutomaticRuns, on));
        automaticRuns.IsEnabled = !store.Foreign;
        refreshAgents = ReadStatus;
        ReadStatus();
        return new PDPane(statusGroup,
            new PDGroup("", "Agents add reminders with the `agent-reminders` command.", null,
                new PDBlock(V(4, new PDFlow(8, setup, Button("Show Agent Guide", host.ShowAgentGuide, "What agents read about agent-reminders")), clipboardStatus))),
            new PDGroup("Automatic runs", "A reminder set to run automatically resumes its session, starts one or runs its shell command by itself when it is due, and shows that it ran. Off: it waits for your click, like every other reminder. Agents can set reminders to run automatically, but no agent-reminders command turns this on.", null,
                automaticRuns));

        async Task<bool> Copy(string words, FrameworkElement control)
        {
            var copied = await ReminderEditor.Copy(words);
            ShowProblem(clipboardStatus, copied ? "" : Store.ClipboardBusy);
            if (copied) MainView.Announce(control, "Copied");
            return copied;
        }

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
                        Button("Copy", async () => await Copy(path, statusGroup), "Copy the full path"))),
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

    internal static PDToggle ToggleSetting(string title, Func<bool> read, Func<bool, bool> write)
    {
        PDToggle toggle = null!;
        toggle = new(title, read(), value =>
            SaveSetting(() => write(value), () => toggle.On = read(), words => toggle.Problem = words));
        return toggle;
    }

    private static PDPicker<T> PickerSetting<T>(string title, IEnumerable<(T Value, string Words)> choices,
        Func<T> read, Func<T, bool> write, string caption = "", Action? saved = null)
    {
        PDPicker<T> picker = null!;
        var restoring = false;
        picker = new(title, choices, read(), value =>
        {
            if (restoring) return;
            if (SaveSetting(() => write(value), () =>
            {
                restoring = true;
                var current = read();
                picker.Box.SelectedItem = picker.Box.Items.OfType<ComboBoxItem>().FirstOrDefault(
                    item => item.Tag is T tagged && EqualityComparer<T>.Default.Equals(tagged, current));
                restoring = false;
            }, words => picker.Problem = words))
                saved?.Invoke();
        }, caption);
        return picker;
    }

    private PDField TextSetting(string title, Func<string> read, string key, string hint = "", string caption = "", bool mono = false,
        Action<PDField>? saved = null, Action? edited = null)
    {
        var shown = read();
        PDField field = null!;
        var restoring = false;
        PDLater later = null!;
        later = new(TimeSpan.FromMilliseconds(400), Save);
        field = new PDField(title, shown, _ =>
        {
            if (restoring) return;
            edited?.Invoke();
            later.Start();
        }, hint, caption, width: 235, mono: mono);
        field.Box.LostKeyboardFocus += (_, _) => Save();
        field.Unloaded += (_, _) => Save();
        return field;

        void Save()
        {
            later.Stop();
            if (!field.IsEnabled || field.Box.Text == shown) return;
            var ok = SaveSetting(() => store.SetPreference(key, field.Box.Text), () =>
            {
                restoring = true;
                field.Box.Text = read();
                restoring = false;
            }, words => field.Problem = words);
            if (ok && field.Box.Text != read())
            {
                restoring = true;
                field.Box.Text = read();
                restoring = false;
            }
            shown = field.Box.Text;
            if (ok) saved?.Invoke(field);
            edited?.Invoke();
        }
    }

    private static bool SaveSetting(Func<bool> save, Action restore, Action<string> problem)
    {
        var saved = save();
        if (!saved) restore();
        problem(saved ? "" : "Couldn’t save this setting.");
        return saved;
    }

    private static void ShowProblem(TextBlock line, string words)
    {
        line.Text = words;
        line.Visibility = words.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (words.Length > 0) MainView.Announce(line, words);
    }

    private void RefreshPage()
    {
        var page = Root.Open;
        var focus = LiveFocus.Capture(Root);
        Root.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (Root.Open != page || !Root.IsLoaded) return;
            Root.Refresh();
            shownPreferences = store.SettingsSnapshot;
            focus?.Restore(Root);
        });
    }

    private static ComboBox ChoiceSetting(string title, string[] choices, Func<int> read, Func<int, bool> write,
        Action<string> problem, Action? saved = null)
    {
        var box = new ComboBox { ItemsSource = choices, SelectedIndex = read(), MinWidth = 63 }.Named(title);
        var restoring = false;
        box.SelectionChanged += (_, _) =>
        {
            if (restoring || box.SelectedIndex < 0) return;
            if (SaveSetting(() => write(box.SelectedIndex), () =>
            {
                restoring = true;
                box.SelectedIndex = read();
                restoring = false;
            }, problem))
                saved?.Invoke();
        };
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
