namespace AgentReminders;

// IClock and ISecretStore are shared with Core.
internal interface INotifications
{
    void Show(PopupView view);
    void End(Guid id, EndedBy who, Why why);
    void Sound();
    void Announce(string text);
}

internal interface IWindows
{
    void OpenMain();
    void ShowOutput(string path);
    Task<bool> Copy(string text);
}

internal sealed record LaunchRequest(LaunchSettings Settings, bool Automatic, string? Unavailable, string? NewSessionID,
    string? RunID = null, Action? Confirm = null);

/// <summary>Starts a reminder's session. Core's `ILauncher` opens the terminal for a finished plan; <see cref="AppLauncher"/> joins the two.</summary>
internal interface IAppLauncher
{
    bool IsInstalled(Launcher launcher);
    // The adapter throws LaunchError for a preflight refusal. A failed start returns the display error.
    Task<(string? Error, string Note)> Launch(Reminder r, LaunchRequest request);
}

internal enum PhoneKind { Due, Ran, Failed, Expired, Test }
internal sealed record PhoneEvent(PhoneKind Kind, Guid ID, Reminder? Reminder, LaunchSettings Settings, string Token, string FallbackURL)
{
    public override string ToString() => Kind.ToString();
}

internal interface IPhone
{
    Task<bool> Send(PhoneEvent message);
}

// Callbacks run on the Store's synchronization context. Replacing Next cancels the previous fire.
internal interface ITimers
{
    void Tick(TimeSpan interval, Action? callback);
    void Next(DateTimeOffset? at, Action? callback);
}

internal sealed class NoApp : INotifications, IWindows, IAppLauncher, ICommandRunner, IPhone, ISecretStore, ITimers
{
    internal static readonly NoApp Shared = new();
    public void Show(PopupView view) { }
    public void End(Guid id, EndedBy who, Why why) { }
    public void Sound() { }
    public void Announce(string text) { }
    public void OpenMain() { }
    public void ShowOutput(string path) { }
    public Task<bool> Copy(string text) => Task.FromResult(false);
    public bool IsInstalled(Launcher launcher) => launcher == Launcher.Powershell;
    public Task<(string? Error, string Note)> Launch(Reminder r, LaunchRequest request) =>
        Task.FromResult<(string?, string)>(("The launcher is unavailable.", ""));
    public Task<CommandResult> Run(string command, string cwd, string log, Action? started = null) => Task.FromResult(new CommandResult(-1, false));
    public Task<bool> Send(PhoneEvent message) => Task.FromResult(false);
    public string Get(string name) => "";
    public bool Set(string name, string value) => true;
    public void Tick(TimeSpan interval, Action? callback) { }
    public void Next(DateTimeOffset? at, Action? callback) { }
}
