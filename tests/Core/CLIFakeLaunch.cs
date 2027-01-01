using System.Text.Json.Nodes;

namespace AgentReminders;

/// <summary>Plans and setup use synthetic files and a fixed command line. No program is started.</summary>
internal sealed class CLIFakeLaunch(string? guide = null) : ICliLaunch
{
    internal const string SetupPrompt = @"Run `agent-reminders setup guide` and use it when I ask you to come back to something later. If the command is not on the PATH, use /Applications/AgentReminders.app/Contents/MacOS/AgentReminders on a Mac or %LOCALAPPDATA%\Programs\AgentReminders\bin\agent-reminders.exe on Windows, with the same arguments.";
    internal static readonly string[] Shell = ["PowerShell", "-NoProfile", "-NonInteractive", "-EncodedCommand"];
    internal Reminder? Planned { get; private set; }

    public CLI.SessionPlan Plan(Reminder reminder, LaunchSettings settings, string runID, string runsDirectory, string home,
        DateTimeOffset now, Func<Launcher, bool> installed, bool automatic)
    {
        if (!installed(settings.Launcher)) throw LaunchError.NotInstalled(settings.Launcher.Title());
        if (settings.Launcher == Launcher.Vscode && reminder.Agent == AgentKind.Codex)
            throw LaunchError.ClaudeOnly(settings.Launcher.Title());
        Planned = reminder;
        var cwd = LaunchPlanner.Directory(reminder.Cwd ?? home, home);
        var script = $"agent-reminders.exe agent-run {runID}";
        var command = reminder.Action == ReminderAction.Resume ? $"{reminder.Agent.Raw()} --resume {reminder.SessionID}" : reminder.Agent.Raw();
        return new(cwd, command, $"powershell.exe -NoExit -Command {script}", script, reminder.Prompt,
            Path.Combine(runsDirectory, runID + ".prompt.md"), null, settings.Focus(automatic));
    }

    public CLI.CommandPlan CommandPlan(Reminder reminder, string home) =>
        new(LaunchPlanner.Directory(reminder.Cwd ?? home, home), reminder.Command, Shell, 600);

    public void Preflight(Reminder reminder, IReadOnlyDictionary<string, string> env)
    {
        if (reminder.Action == ReminderAction.Remind) throw LaunchError.NothingToLaunch();
        if (reminder.Cwd is { } dir && !Directory.Exists(dir)) throw LaunchError.FolderGone(dir);
        if (reminder.Action == ReminderAction.Resume && reminder.Agent == AgentKind.Claude && reminder.SessionID is { } id
            && TranscriptPath(id, env) is null) throw LaunchError.SessionGone(id);
    }

    public string? TranscriptPath(string sessionID, IReadOnlyDictionary<string, string> env)
    {
        var config = Config(AgentKind.Claude, env);
        var projects = Path.Combine(config, "projects");
        var standard = Path.Combine(Paths.Home(env), ".claude", "projects");
        return Find(projects) ?? Find(standard);

        string? Find(string folder) => Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, sessionID + ".jsonl", SearchOption.AllDirectories).FirstOrDefault() : null;
    }

    public string? LaunchDirectory(string sessionID, IReadOnlyDictionary<string, string> env) =>
        TranscriptPath(sessionID, env) is { } path ? File.ReadLines(path).Select(line => Json.AsText(Json.Parse(line).At("cwd"))).FirstOrDefault(cwd => cwd is not null) : null;

    public string? ConfigDir(string raw, string home) => LaunchPlanner.Directory(raw, home);

    public string Guide => guide ?? "# Agent Reminders: reminders for agent sessions";
    public string Prompt => SetupPrompt;

    public string Install(AgentKind agent, IReadOnlyDictionary<string, string> env)
    {
        var folder = Config(agent, env);
        var claude = agent == AgentKind.Claude;
        if (!Directory.Exists(folder))
            throw new CLI.Failure(claude ? $"Claude Code's folder {folder} does not exist; is Claude Code installed?"
                : $"Codex's folder {folder} does not exist; is Codex installed?");
        Files.Write(SetupFile(agent, env), "agent-reminders"u8);
        return claude ? $"Installed the Claude Code skill in {Path.Combine(folder, "skills", "agent-reminders")}."
            : $"Added the Agent Reminders note to {Path.Combine(folder, "AGENTS.md")}.";
    }

    public string Uninstall(AgentKind agent, IReadOnlyDictionary<string, string> env)
    {
        var folder = Config(agent, env);
        File.Delete(SetupFile(agent, env));
        return agent == AgentKind.Claude ? $"Removed the Claude Code skill from {Path.Combine(folder, "skills")}."
            : $"Removed the Agent Reminders note from {Path.Combine(folder, "AGENTS.md")}.";
    }

    public (bool ClaudeSkill, bool CodexNote) SetupStatus(IReadOnlyDictionary<string, string> env) =>
        (File.Exists(SetupFile(AgentKind.Claude, env)), File.Exists(SetupFile(AgentKind.Codex, env)));

    private static string Config(AgentKind agent, IReadOnlyDictionary<string, string> env) => agent == AgentKind.Claude
        ? Paths.Variable(env, "CLAUDE_CONFIG_DIR") ?? Path.Combine(Paths.Home(env), ".claude")
        : Paths.Variable(env, "CODEX_HOME") ?? Path.Combine(Paths.Home(env), ".codex");

    private static string SetupFile(AgentKind agent, IReadOnlyDictionary<string, string> env) => agent == AgentKind.Claude
        ? Path.Combine(Config(agent, env), "skills", "agent-reminders", "SKILL.md")
        : Path.Combine(Config(agent, env), "AGENTS.md");
}
