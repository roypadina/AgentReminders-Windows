namespace AgentReminders;

internal static partial class CLI
{
    static partial void SetHostLaunch(IReadOnlyDictionary<string, string> env, ref ICliLaunch? launch) => launch = new HostLaunch(env);
}

/// <summary>The command line's view of the real launch and setup code. It plans and installs; it never starts anything.</summary>
internal sealed class HostLaunch(IReadOnlyDictionary<string, string> environment) : ICliLaunch
{
    public CLI.SessionPlan Plan(Reminder reminder, LaunchSettings settings, string runID, string runsDirectory, string home,
        DateTimeOffset now, Func<Launcher, bool> installed, bool automatic)
    {
        var plan = LaunchPlanner.Plan(reminder, settings, runID, runsDirectory, home, LaunchPlanner.NewSessionID(reminder), now, installed, automatic: automatic);
        var line = CommandLine.Join(new TerminalLauncher(runsDirectory).Line(plan, environment));
        // VS Code has no agent-run: its second start, the link, is the part that does the work.
        var script = plan.Launcher == Launcher.Vscode ? "--open-url " + LaunchPlanner.VscodeLink(plan.SessionID, plan.PromptText, plan.PromptPath)
            : CommandLine.Join(AgentRun.Line(runID));
        return new(plan.Cwd, plan.LaunchLine, line, script, plan.PromptText, plan.PromptPath, plan.NewSessionID, plan.Focus);
    }

    public CLI.CommandPlan CommandPlan(Reminder reminder, string home)
    {
        var (cwd, command) = LaunchPlanner.CommandPlan(reminder, home);
        // The last argument is the command itself, shown in clear by the caller.
        return new(cwd, command, CommandRunner.Line(command, cwd, environment).SkipLast(1).ToArray(), 600);
    }

    public void Preflight(Reminder reminder, IReadOnlyDictionary<string, string> env) => LaunchPlanner.Preflight(reminder, env);
    public string? TranscriptPath(string sessionID, IReadOnlyDictionary<string, string> env) => ClaudeSessions.TranscriptPath(sessionID, env);
    public string? LaunchDirectory(string sessionID, IReadOnlyDictionary<string, string> env) => ClaudeSessions.LaunchDirectory(sessionID, env);
    public string? ConfigDir(string raw, string home) => LaunchPlanner.ConfigDir(raw, home);
    public string Guide => AgentSetup.Guide;
    public string Prompt => AgentSetup.Prompt;

    public string Install(AgentKind agent, IReadOnlyDictionary<string, string> env) => Setup(() =>
    {
        if (agent == AgentKind.Claude)
        {
            var config = AgentSetup.ClaudeConfig(env);
            AgentSetup.InstallClaude(config);
            return $"Installed the Claude Code skill in {AgentSetup.SkillFolder(config)}.";
        }
        var home = AgentSetup.CodexHome(env);
        AgentSetup.InstallCodex(home);
        return $"Added the Agent Reminders note to {AgentSetup.AgentsFile(home)}.";
    });

    public string Uninstall(AgentKind agent, IReadOnlyDictionary<string, string> env) => Setup(() =>
    {
        if (agent == AgentKind.Claude)
        {
            var config = AgentSetup.ClaudeConfig(env);
            AgentSetup.UninstallClaude(config);
            return $"Removed the Claude Code skill from {Path.Combine(config, "skills")}.";
        }
        var home = AgentSetup.CodexHome(env);
        AgentSetup.UninstallCodex(home);
        return $"Removed the Agent Reminders note from {AgentSetup.AgentsFile(home)}.";
    });

    private static string Setup(Func<string> change)
    {
        try { return change(); }
        catch (Exception e) when (e is AgentSetup.SetupError or IOException or UnauthorizedAccessException) { throw new CLI.Failure(e.Message); }
    }

    public (bool ClaudeSkill, bool CodexNote) SetupStatus(IReadOnlyDictionary<string, string> env) =>
        (AgentSetup.IsClaudeInstalled(AgentSetup.ClaudeConfig(env)), AgentSetup.IsCodexInstalled(AgentSetup.CodexHome(env)));
}
