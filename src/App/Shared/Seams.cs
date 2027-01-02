namespace AgentReminders.App;

/// <summary>The windows one can open. Showing one that is open brings it forward.</summary>
internal interface IMainWindows
{
    /// <summary>`select`: this reminder is chosen and in view.</summary>
    void ShowMain(string? select = null);
    void ShowHistory() => ShowMain();
    /// <summary>A sheet on the main window, which comes up with it.</summary>
    void ShowEditor(EditorRequest request);
    void ShowSettings(SettingsPage page = SettingsPage.General);
    /// <summary>An open reminder editor has input that an update must preserve.</summary>
    bool HasUnsavedEditor { get; }
    /// <summary>Before the program ends: places are saved, a question about unsaved changes is not asked.</summary>
    void CloseAll();
}

/// <summary>What the main window and Settings need from the running app. `AppHost` gives it; tests give a made-up one.</summary>
internal interface IHostActions
{
    PadinaKit.NoticeLive UpdateHistory(PadinaKit.NoticeEntry entry) => new();
    void ShowWelcome();
    void ShowGuide();
    bool HasWhatsNew => false;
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
    bool StartsWithWindows { get; set; }
    /// <summary>Where `agent-reminders` is, and whether a new terminal finds it by its name.</summary>
    (string Path, bool OnPath) CommandLine { get; }
}

/// <summary>The pop-up window: draws what AppModel decided and tells it about pointer, menu and clicks.</summary>
internal interface IPopups : INotifications
{
    void Attach(Store store);
    void CloseAll();
}
