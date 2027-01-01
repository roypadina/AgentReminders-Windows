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
    void ShowInFileExplorer(string path);
    void ShowOutput(string path);
    void Copy(string text);
}

internal sealed record LaunchRequest(LaunchSettings Settings, bool Automatic, string? Unavailable, string? NewSessionID);

internal interface ILauncher
{
    bool IsInstalled(Launcher launcher);
    // The adapter throws LaunchError for a preflight refusal. A failed start returns the display error.
    Task<(string? Error, string Note)> Launch(Reminder r, LaunchRequest request);
}

internal interface ICommandRunner
{
    Task<(int Status, bool TimedOut)> Run(string command, string cwd, string log);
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

internal sealed class NoApp : INotifications, IWindows, ILauncher, ICommandRunner, IPhone, ISecretStore, ITimers
{
    internal static readonly NoApp Shared = new();
    public void Show(PopupView view) { }
    public void End(Guid id, EndedBy who, Why why) { }
    public void Sound() { }
    public void Announce(string text) { }
    public void OpenMain() { }
    public void ShowInFileExplorer(string path) { }
    public void ShowOutput(string path) { }
    public void Copy(string text) { }
    public bool IsInstalled(Launcher launcher) => launcher == Launcher.Powershell;
    public Task<(string? Error, string Note)> Launch(Reminder r, LaunchRequest request) =>
        Task.FromResult<(string?, string)>(("The launcher is unavailable.", ""));
    public Task<(int Status, bool TimedOut)> Run(string command, string cwd, string log) =>
        Task.FromResult((-1, false));
    public Task<bool> Send(PhoneEvent message) => Task.FromResult(false);
    public string Get(string name) => "";
    public bool Set(string name, string value) => true;
    public void Tick(TimeSpan interval, Action? callback) { }
    public void Next(DateTimeOffset? at, Action? callback) { }
}
