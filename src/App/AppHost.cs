using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using PadinaDesign;
using PadinaKit;

namespace AgentReminders.App;

/// <summary>The dispatcher owns the store, the tray and the windows for this copy.</summary>
internal sealed class AppHost(Application app, string first) : IHostActions, IWindows
{
    private const string DidShowWelcome = "didShowWelcome";
    private readonly List<string> early = [];
    private Store? store;
    private Popups? popups;
    private IMainWindows? windows;
    private StatusItem? tray;
    private KitParts? kit;
    private PDWindow? welcome, about, agentGuide;
    private bool ready, asking, testStartup, watchingPower, wasLocked;
    private int shownReveals;
    private Guid? shownEdit;
    private SignInStart? signIn;

    internal bool IsEnding { get; private set; }
    internal Action? Ending { get; set; }
    internal bool IsLocked => wasLocked;
    internal bool HasUnsavedEditor => windows?.HasUnsavedEditor == true;
    internal bool BusyForGuide => welcome?.IsVisible == true || tray?.IsOpen == true ||
        kit?.Cards.Entries().Count > 0 || app.Windows.OfType<Window>().Any(w => w.IsVisible && w.Owner is not null);
    internal bool BusyForCard => tray?.IsOpen == true || app.Windows.OfType<Window>().Any(w => w.IsVisible);

    internal async void Start()
    {
        try
        {
            AppLook.Start(app);
            popups = new Popups();
            var environment = Paths.Environment;
            var isOwnCopy = CleanUp.IsOwnCopy;
            store = Store.Create(environment, (file, mode, foreign) =>
            {
                var home = Paths.Home(environment);
                var runs = file.RunsDirectory ?? Path.Combine(AppHome.Folder, "runs");
                return new(file, mode, foreign, Prefs.File(), launcher: new AppLauncher(new TerminalLauncher(runs), runs, home),
                    commands: new CommandRunner(), phone: new AppPhone(home), secrets: SecretFiles.Default,
                    windows: this, notifications: new DesktopNotifications(popups, () => kit?.MakeWay()),
                    timers: new DispatcherTimers(), home: home, binary: UserPath.CommandPath);
            });
            if (Program.Outcome(first) is not null && store.ChangesOff)
                throw new IOException(store.FileProblem);

            popups.Attach(store);
            windows = new MainWindows(store, this);
            kit = new(app, this, store, isOwnCopy);
            tray = new(store, this, kit, popups);
            signIn = isOwnCopy ? CleanUp.SignIn() : null;

            SystemEvents.PowerModeChanged += OnPower;
            SystemEvents.TimeChanged += OnTimeChanged;
            SystemEvents.SessionSwitch += OnSession;
            watchingPower = true;
            app.SessionEnding += (_, _) => Stop();
            EventManager.RegisterClassHandler(typeof(PDWindow), FrameworkElement.LoadedEvent, new RoutedEventHandler(WindowLoaded));
            if (isOwnCopy) CleanUp.Try("could not add the command to PATH", () => UserPath.Register(AppHome.Folder));

            var ranBefore = !IsNew;
            if (!Program.IsSilent(first)) WelcomeOnce();
            await kit.Begin(Program.Outcome(first), ranBefore, Program.IsSilent(first));
            if (IsEnding) return;
            store.Start(); // starts the model's folder watch and the dispatcher timers
            ready = true;
            if (first == Program.InstallUpdate) await kit.InstallUpdate();
            else if (!Program.IsSilent(first) && !IsNew && welcome?.IsVisible != true && Program.Outcome(first)?.Failed != true)
                OpenMain();
            foreach (var message in early.ToArray()) Receive(message);
            early.Clear();
        }
        catch (Exception error)
        {
            try { Stop(); }
            finally
            {
                Program.StartupError(first, error);
                app.Shutdown(1);
            }
        }
    }

    private void WindowLoaded(object sender, RoutedEventArgs e)
    {
        if (IsEnding || sender is not PDWindow window) return;
        BeforeWindow();
        window.Activated += (_, _) =>
        {
            if (ready && !IsEnding) store!.Tick();
        };
        if (LiveFocus.Descendants(window).OfType<PDSettings>().Any())
        {
            store!.Count(UsageCounter.SettingsOpened);
            window.IsVisibleChanged += (_, _) =>
            {
                if (window.IsVisible && !IsEnding) store!.Count(UsageCounter.SettingsOpened);
            };
        }
    }

    private bool IsNew => store is { AppMode: Store.Mode.App } && Json.AsFlag(store.Preference(DidShowWelcome)) is not true;

    private void WelcomeOnce()
    {
        if (!IsNew) return;
        store!.SetPreference(DidShowWelcome, true);
        ShowWelcome();
    }

    internal void Receive(string text)
    {
        if (IsEnding) return;
        if (text == Program.Quit) { End(); return; }
        if (text == Program.Background) return;
        if (!ready) { early.Add(text); return; }
        if (text == Program.InstallUpdate) { _ = kit!.InstallUpdate(); return; }
        if (Program.Outcome(text) is { } outcome)
        {
            _ = kit!.Updater.ApplyOutcome(outcome);
            return;
        }
        // Reopening the app from Start always provides a way in, even with the tray icon in overflow.
        OpenMain();
        WelcomeOnce();
        kit!.Guide.UserOpenedApp();
    }

    private void OnPower(object sender, PowerModeChangedEventArgs e) => Post(() =>
    {
        if (e.Mode == PowerModes.Suspend) { popups?.Sleep(true); tray?.ClosePanel(); kit?.MakeWay(); }
        if (e.Mode == PowerModes.Resume) { popups?.Sleep(false); store?.Wake(); }
    });

    private void OnTimeChanged(object? sender, EventArgs e) => Post(() => store?.Wake());

    private void OnSession(object sender, SessionSwitchEventArgs e) => Post(() =>
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
        {
            wasLocked = e.Reason == SessionSwitchReason.SessionLock;
            popups?.SessionLocked(wasLocked);
            if (wasLocked) { tray?.ClosePanel(); kit?.MakeWay(); }
            else store?.Wake();
        }
    });

    private void Post(Action action) => app.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
    {
        if (!IsEnding) action();
    });

    internal void BeforeWindow()
    {
        tray?.ClosePanel();
        kit?.MakeWay();
    }

    public void Quit()
    {
        if (IsEnding || asking) return;
        if (store?.QuitWarning(HasUnsavedEditor) is { } warning)
        {
            BeforeWindow();
            asking = true;
            try { if (!QuitQuestion.Ask(app, warning)) return; }
            finally { asking = false; }
        }
        End();
    }

    /// <summary>Without a question: setup, an update, or the user's own yes.</summary>
    internal void End()
    {
        if (IsEnding) return;
        try { Stop(); }
        finally { app.Shutdown(); }
    }

    internal void Stop()
    {
        if (IsEnding) return;
        IsEnding = true;
        Ending?.Invoke();
        if (watchingPower)
        {
            SystemEvents.PowerModeChanged -= OnPower;
            SystemEvents.TimeChanged -= OnTimeChanged;
            SystemEvents.SessionSwitch -= OnSession;
        }
        // The model writes each change under its file lock. Dispose releases the watch and the timers.
        store?.Dispose();
        tray?.Dispose();
        popups?.CloseAll();
        kit?.Dispose();
        windows?.CloseAll();
    }

    public void OpenMain()
    {
        if (IsEnding || store is null || windows is null) return;
        BeforeWindow();
        if (store.Editing is { } edit && edit.ID != shownEdit)
        {
            shownEdit = edit.ID;
            windows.ShowEditor(edit);
        }
        else if (store.Reveals != shownReveals)
        {
            shownReveals = store.Reveals;
            windows.ShowMain(store.Revealed);
        }
        else windows.ShowMain();
    }

    internal void ShowHistory()
    {
        if (IsEnding) return;
        BeforeWindow();
        windows?.ShowHistory();
    }

    public NoticeLive UpdateHistory(NoticeEntry entry) => kit is { } parts ? NoticeUpdates.Live(entry, parts.Updater) : new();

    internal void ShowSettings(SettingsPage page = SettingsPage.General)
    {
        BeforeWindow();
        windows?.ShowSettings(page);
    }

    public void ShowWelcome()
    {
        BeforeWindow();
        var parts = kit!;
        if (welcome is null)
        {
            var window = WelcomeWindow.Create(() => StartsWithWindows, on => StartsWithWindows = on, parts.Usage, Support,
                () => ShowSettings(SettingsPage.Agents));
            welcome = window;
            window.Closed += (_, _) => welcome = null;
        }
        parts.Usage.AwaitingWelcome = true;
        welcome.Bring();
    }

    public void ShowAbout()
    {
        BeforeWindow();
        if (about is null)
        {
            about = new PDWindow("About Agent Reminders", AboutWindow.Content($"{kit!.App.Version} ({KitParts.Build})", CheckForUpdates,
                Support, ShowGuide, ReportBug, RequestFeature, kit.Updater), AboutWindow.Width);
            about.Closed += (_, _) => about = null;
        }
        about.Bring();
    }

    public void ShowAgentGuide()
    {
        BeforeWindow();
        if (agentGuide is null)
        {
            agentGuide = new PDWindow("Agent Reminders Agent Guide", AgentGuideWindow.Content(), 740, 570);
            agentGuide.Closed += (_, _) => agentGuide = null;
        }
        agentGuide.Bring();
    }

    public void ShowGuide() { BeforeWindow(); kit?.Guide.ShowTour(); }
    public bool HasWhatsNew => kit?.Guide.MenuEntries().Count > 1;
    public void ShowWhatsNew() { BeforeWindow(); kit?.Guide.ShowNews(); }
    public void CheckForUpdates() { if (kit is { } parts) StatusItem.UpdateCommand(parts.Updater, BeforeWindow).Run?.Invoke(); }
    public void ReportBug() { BeforeWindow(); kit?.Cards.Report.Show(FeedbackKind.Bug); }
    public void RequestFeature() { BeforeWindow(); kit?.Cards.Report.Show(FeedbackKind.Feature); }
    private void Support() { kit?.MakeWay(); kit?.Cards.OpenTip(); }

    public FrameworkElement? UpdateSettings() => kit is { } p ? PadinaKit.UpdateSettings.Group(p.Updater) : null;
    public FrameworkElement? UsageSettings() => kit is { } p ? PadinaKit.UsageSettings.Group(p.Usage, KitParts.UsageNever, Front) : null;

    private Window? Front => app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);

    private bool StartupState
    {
        get
        {
            var on = false;
            CleanUp.Try("could not read the startup entry", () => on = signIn?.State == SignInState.On);
            return on;
        }
    }

    public bool StartsWithWindows
    {
        get => signIn is null ? testStartup : StartupState;
        set
        {
            if (signIn is not { } start) { testStartup = value; return; }
            if (!CleanUp.Try("could not change the startup entry", value ? start.TurnOn : start.TurnOff)) return;
            if (value && start.State == SignInState.SwitchedOffInWindows && PDWindow.Ask(Front, "Windows keeps Agent Reminders off",
                "You switched Agent Reminders off in Windows' list of startup apps. Only you can switch it on again there.", "Open Windows Settings"))
                Open("ms-settings:startupapps");
        }
    }

    public (string Path, bool OnPath) CommandLine => (UserPath.CommandPath, UserPath.Found());

    public void ShowOutput(string path)
    {
        // A reminder file can name the output. Always open it as text.
        CleanUp.Try("could not open the command output", () =>
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
            start.ArgumentList.Add(path);
            using var process = Process.Start(start);
        });
    }

    public Task<bool> Copy(string text) => ReminderEditor.Copy(text);

    internal static void Open(string url) => CleanUp.Try("could not open the link", () =>
    {
        using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    });

    private sealed class DesktopNotifications(IPopups view, Action makeWay) : INotifications
    {
        public void Show(PopupView content)
        {
            if (content.Item is not null) makeWay();
            view.Show(content);
        }

        public void End(Guid id, EndedBy who, Why why) => view.End(id, who, why);
        public void Sound() => view.Sound();
        public void Announce(string text) => view.Announce(text);
    }
}
