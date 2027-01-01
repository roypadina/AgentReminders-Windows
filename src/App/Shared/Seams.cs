namespace AgentReminders.App;

/// <summary>The windows one can open. Showing one that is open brings it forward.</summary>
internal interface IMainWindows
{
    /// <summary>`select`: this reminder is chosen and in view.</summary>
    void ShowMain(string? select = null);
    /// <summary>A sheet on the main window, which comes up with it.</summary>
    void ShowEditor(EditorRequest request);
    void ShowSettings(SettingsPage page = SettingsPage.General);
    /// <summary>Before the program ends: places are saved, a question about unsaved changes is not asked.</summary>
    void CloseAll();
}

/// <summary>What the main window and Settings need from the running app. `AppHost` gives it; tests give a made-up one.</summary>
internal interface IHostActions
{
    void ShowWelcome();
    void ShowGuide();
    void ShowWhatsNew();
    void ShowAgentGuide();
    void ShowAbout();
    void ReportBug();
    void RequestFeature();
    void CheckForUpdates();
    void Quit();
    /// <summary>The kit's own rows for Settings › General: updates, and usage data. Null where the kit has nothing to show (tests).</summary>
    System.Windows.FrameworkElement? UpdateSettings();
    System.Windows.FrameworkElement? UsageSettings();
    /// <summary>The kit remembers the last folder used by the dialog.</summary>
    string? ChooseFolder(System.Windows.Window? owner = null) => null;
    bool StartsWithWindows { get; set; }
    /// <summary>Where `agent-reminders` is, and whether a new terminal finds it by its name.</summary>
    (string Path, bool OnPath) CommandLine { get; }
}

/// <summary>The two parts other folders bring. Until they do, nothing shows.</summary>
internal static class Parts
{
    internal static Func<Store, IHostActions, IMainWindows> Windows { get; set; } = (_, _) => new NoWindows();
    /// <summary>The store is made with its notifications, so they get it a moment later through `Attach`.</summary>
    internal static Func<IPopups> Popups { get; set; } = () => new NoPopups();

    private sealed class NoWindows : IMainWindows
    {
        public void ShowMain(string? select = null) { }
        public void ShowEditor(EditorRequest request) { }
        public void ShowSettings(SettingsPage page = SettingsPage.General) { }
        public void CloseAll() { }
    }

    private sealed class NoPopups : IPopups
    {
        public void Attach(Store store) { }
        public void Show(PopupView view) { }
        public void End(Guid id, EndedBy who, Why why) { }
        public void Sound() { }
        public void Announce(string text) { }
        public void CloseAll() { }
    }
}

/// <summary>The pop-up window: draws what AppModel decided and tells it about pointer, menu and clicks.</summary>
internal interface IPopups : INotifications
{
    void Attach(Store store);
    void CloseAll();
}
