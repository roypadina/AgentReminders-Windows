namespace AgentReminders.Tests;

internal sealed class ModelFakes : IAppLauncher, ICommandRunner, IPhone, IWindows, INotifications, ITimers, ISecretStore
{
    internal List<(Reminder Reminder, LaunchRequest Request)> Launches { get; } = [];
    internal List<PhoneEvent> Pushes { get; } = [];
    internal List<(Guid ID, EndedBy Who, Why Why)> Ends { get; } = [];
    internal List<string> Clipboard { get; } = [];
    internal List<string> Announcements { get; } = [];
    internal int Sounds { get; private set; }
    internal int SecretCalls { get; private set; }
    internal PopupView LastView { get; private set; } = PopupView.Empty;
    internal DateTimeOffset? NextAt { get; private set; }
    internal TimeSpan Interval { get; private set; }
    internal Action? NextFire { get; private set; }
    internal Action? OnTick { get; private set; }
    internal Func<Reminder, LaunchRequest, Task<(string? Error, string Note)>>? OnLaunch { get; set; }
    internal Func<Reminder, LaunchRequest, Task>? Prepare { get; set; }
    internal bool CommandStarts { get; set; } = true;
    internal bool LaunchInDoubt { get; set; }
    internal Func<string, string, string, Task<(int Status, bool TimedOut)>>? OnCommand { get; set; }
    internal HashSet<Launcher> Installed { get; } = [Launcher.Powershell];

    public bool IsInstalled(Launcher launcher) => Installed.Contains(launcher);
    public async Task<LaunchOutcome> Launch(Reminder r, LaunchRequest request)
    {
        if (Prepare is not null) await Prepare(r, request);
        Launches.Add((r, request));
        var handedOff = false;
        void HandOff()
        {
            if (handedOff) return;
            handedOff = true;
            request.HandOff?.Invoke();
        }
        var pending = OnLaunch?.Invoke(r, request with { Confirm = request.Confirm is null ? null : () =>
        {
            request.Confirm();
            HandOff();
        } });
        if (pending?.IsFaulted != true) HandOff();
        var (error, note) = pending is null ? (null, "") : await pending;
        return new(error, note, LaunchInDoubt);
    }
    public async Task<CommandResult> Run(string command, string cwd, string log, Action? started = null)
    {
        if (CommandStarts) started?.Invoke();
        var (status, timedOut) = OnCommand is null ? (0, false) : await OnCommand(command, cwd, log);
        return new(status, timedOut);
    }
    public Task<bool> Send(PhoneEvent message) { Pushes.Add(message); return Task.FromResult(true); }
    public void OpenMain() { }
    public void ShowOutput(string path) { }
    public Task<bool> Copy(string text) { Clipboard.Add(text); return Task.FromResult(true); }
    public void Show(PopupView view) => LastView = view;
    public void End(Guid id, EndedBy who, Why why) => Ends.Add((id, who, why));
    public void Sound() => Sounds++;
    public void Announce(string text) => Announcements.Add(text);
    public void Tick(TimeSpan interval, Action? callback) => (Interval, OnTick) = (interval, callback);
    public void Next(DateTimeOffset? at, Action? callback) => (NextAt, NextFire) = (at, callback);
    public string Get(string name) { SecretCalls++; return ""; }
    public bool Set(string name, string value) { SecretCalls++; return true; }

    internal Store Store(ReminderStore file, Clock clock, Store.Mode mode = AgentReminders.Store.Mode.App, Prefs? prefs = null,
        bool foreign = false, string? home = null) =>
        new(file, mode, foreign, prefs, clock, this, this, this, this, this, this, this, TimeZoneInfo.Utc, home);
}
