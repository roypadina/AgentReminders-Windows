using System.Text.Json.Nodes;

namespace AgentReminders;

internal enum AgentKind { Claude, Codex }
internal enum Launcher { Powershell, WindowsTerminal, Vscode, Custom }
internal enum OpenFocus { Show, Keep }

internal static class LauncherTitles
{
    internal static string Title(this AgentKind agent) => agent == AgentKind.Claude ? "Claude" : "Codex";

    internal static string Title(this Launcher launcher) => launcher switch
    {
        Launcher.Powershell => "PowerShell",
        Launcher.WindowsTerminal => "Windows Terminal",
        Launcher.Vscode => "VS Code (Claude only)",
        _ => "Custom command",
    };

    internal static string Title(this OpenFocus focus) => focus == OpenFocus.Show ? "Open & Show" : "Open Without Showing";
    extension(OpenFocus)
    {
        internal static bool Supported(Launcher launcher) => launcher == Launcher.Powershell;
    }
}

/// <summary>Settings › Sessions: one launcher for every reminder. Read the saved file, never launch arguments.</summary>
internal sealed record LaunchSettings
{
    internal static class Key
    {
        internal const string Launcher = "launcher", CustomCommand = "customCommand", ClaudeCommand = "claudeCommand",
            CodexCommand = "codexCommand", CloseInstruction = "closeInstruction", AllowAutomaticRuns = "allowAutomaticRuns",
            NtfyServer = "ntfyServer", NtfyTopic = "ntfyTopic", AutoFocus = "autoFocus", ClickFocus = "clickFocus";
    }

    internal Launcher Launcher { get; init; } = Launcher.Powershell;
    /// <summary>Custom only. Must contain {script}.</summary>
    internal string CustomCommand { get; init; } = "";
    internal string ClaudeCommand { get; init; } = "";
    internal string CodexCommand { get; init; } = "";
    internal string CloseInstruction { get; init; } = "";
    internal bool AllowAutomaticRuns { get; init; }
    internal OpenFocus AutoFocus { get; init; } = OpenFocus.Keep;
    internal OpenFocus ClickFocus { get; init; } = OpenFocus.Show;
    internal const string DefaultNtfyServer = "https://ntfy.sh";
    internal string NtfyServer { get; init; } = DefaultNtfyServer;
    internal string NtfyTopic { get; init; } = "";

    internal bool PhoneReady => Text.TrimSpaces(NtfyTopic).Length != 0 &&
        Uri.TryCreate(NtfyServer, UriKind.Absolute, out var url) && url.Host.Length != 0;
    internal bool Pushes(Reminder r) => PhoneReady && r.Push == true;
    internal OpenFocus Focus(bool automatic) => OpenFocus.Supported(Launcher) ? (automatic ? AutoFocus : ClickFocus) : OpenFocus.Show;

    internal LaunchSettings() { }

    /// <summary>Missing or odd saved values take their defaults.</summary>
    internal LaunchSettings(JsonObject saved)
    {
        Launcher = RawValue.Parse<Launcher>(Json.AsText(saved[Key.Launcher])) ?? Launcher.Powershell;
        CustomCommand = Json.AsText(saved[Key.CustomCommand]) ?? "";
        ClaudeCommand = Json.AsText(saved[Key.ClaudeCommand]) ?? "";
        CodexCommand = Json.AsText(saved[Key.CodexCommand]) ?? "";
        CloseInstruction = Json.AsText(saved[Key.CloseInstruction]) ?? "";
        AllowAutomaticRuns = Json.AsFlag(saved[Key.AllowAutomaticRuns]) ?? false;
        AutoFocus = RawValue.Parse<OpenFocus>(Json.AsText(saved[Key.AutoFocus])) ?? OpenFocus.Keep;
        ClickFocus = RawValue.Parse<OpenFocus>(Json.AsText(saved[Key.ClickFocus])) ?? OpenFocus.Show;
        NtfyServer = Json.AsText(saved[Key.NtfyServer]) is { Length: > 0 } server ? server : DefaultNtfyServer;
        NtfyTopic = Json.AsText(saved[Key.NtfyTopic]) ?? "";
    }

    internal static LaunchSettings Saved(Prefs? prefs = null) => new((prefs ?? Prefs.File()).Snapshot());
    /// <summary>A missing settings file takes the defaults. A malformed file has no usable snapshot.</summary>
    internal static LaunchSettings? CliSnapshot(string? path = null)
    {
        path ??= Prefs.DefaultPath;
        AppHome.Guard(path);
        if (Files.Read(path) is not { } data) return new();
        return Json.TryParse(data) is JsonObject saved ? new(saved) : null;
    }

    internal string Command(AgentKind agent) => agent == AgentKind.Claude ? ClaudeCommand : CodexCommand;
}
