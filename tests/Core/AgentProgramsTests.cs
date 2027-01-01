namespace AgentReminders.Tests;

/// <summary>Which file an agent command starts, and what of a rule reaches a command line. No program runs here.</summary>
public sealed class AgentProgramsTests : IDisposable
{
    private readonly TestFolder test = new();
    public void Dispose() => test.Dispose();

    private Dictionary<string, string> Env(params string[] folders) => test.Env(("PATH", string.Join(Path.PathSeparator, folders)));
    private static LaunchError Refused(Func<object> find) => Assert.IsType<LaunchError>(Record.Exception(() => find()));

    /// <summary>What npm leaves in its folder.</summary>
    private string Npm(string folder, string package, string name, string bin, string entry)
    {
        test.Write("a script for sh", folder, name + ".ps1");
        test.Write("@echo off", folder, name + ".cmd");
        test.Write($$"""{"name":"{{package}}","bin":{{bin}}}""", [folder, "node_modules", .. package.Split('/'), "package.json"]);
        return test.Write("", [folder, "node_modules", .. package.Split('/'), .. entry.Split('/')]);
    }

    [Fact]
    public void AProgramWinsOverAScriptInAnyFolder()
    {
        test.Write("", "first", "claude.cmd");
        var exe = test.Write("", "second", "claude.exe");
        var env = Env("", ".", "tools", $"\"{test["first"]}\"", test["second"]);
        Assert.Equal([exe, "--model", "x y"], AgentProgram.Find(["claude", "--model", "x y"], env));
        Assert.Equal([exe], AgentProgram.Find([exe], env));  // again: as it is
        Assert.Equal([exe], AgentProgram.Find(["claude.exe"], env));
        Assert.Equal([exe], AgentProgram.Find(["~/second/claude.exe"], env));
    }

    /// <summary>A `claude.exe` in the repository is never the agent.</summary>
    [Fact]
    public void TheFolderItRunsInIsNeverLookedIn()
    {
        var repo = test.Folder("repo");
        test.Write("", "repo", "claude.exe");
        Assert.Equal(LaunchError.ProgramNotFound("claude"), Refused(() => AgentProgram.Find(["claude"], Env("", ".", repo, repo + Path.DirectorySeparatorChar), repo)));
        foreach (var name in new[] { "./claude.exe", @".\claude.exe", "repo/claude.exe", "", "C:claude.exe" }) Assert.Equal(LaunchError.ProgramNotFound(name), Refused(() => AgentProgram.Find([name], Env(repo), repo)));
        Assert.Equal(LaunchError.ProgramNotFound(""), Refused(() => AgentProgram.Find([], Env())));
    }

    [Fact]
    public void TheNpmPackagesStartWithNode()
    {
        var codex = Npm("npm", "@openai/codex", "codex", """{"codex":"bin/codex.js"}""", "bin/codex.js");
        var claude = Npm("npm", "@anthropic-ai/claude-code", "claude", """{"claude":"cli.js"}""", "cli.js");
        var node = test.Write("", "node", "node.exe");
        var env = Env(test["npm"], test["node"]);
        Assert.Equal([node, codex, "-m", "x"], AgentProgram.Find(["codex", "-m", "x"], env));
        Assert.Equal([node, claude], AgentProgram.Find([test["npm", "claude.cmd"]], env));
        Assert.Equal(LaunchError.ProgramNotFound("node"), Refused(() => AgentProgram.Find(["codex"], Env(test["npm"]))));
        var beside = test.Write("", "npm", "node.exe");
        Assert.Equal([beside, codex], AgentProgram.Find(["codex"], env));
        // A package that brings a program starts it directly.
        var exe = Npm("npm2", "@anthropic-ai/claude-code", "claude", """{"claude":"bin/claude.exe"}""", "bin/claude.exe");
        Assert.Equal([exe], AgentProgram.Find(["claude"], Env(test["npm2"])));
    }

    public static bool HasPinnedNpmFixture => OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("AGENT_REMINDERS_PINNED_NPM") is not null;

    [Fact(Skip = "The Agents check supplies a fresh install of the pinned npm agents", SkipUnless = nameof(HasPinnedNpmFixture))]
    public void PinnedNpmAgentLookupMatchesTheLaunchPlan()
    {
        var prefix = Environment.GetEnvironmentVariable("AGENT_REMINDERS_PINNED_NPM")!;
        var node = AppHome.Resolved(Environment.GetEnvironmentVariable("AGENT_REMINDERS_PINNED_NODE")!);
        var env = Env(prefix, Path.GetDirectoryName(node)!);
        var claude = LaunchPlannerTests.Plan(test, LaunchPlannerTests.Reminder(test), env: env);
        var codex = LaunchPlannerTests.Plan(test, LaunchPlannerTests.Reminder(test, agent: AgentKind.Codex), env: env);
        var modules = Path.Combine(prefix, "node_modules");
        var claudeExe = AppHome.Resolved(Path.Combine(modules, "@anthropic-ai", "claude-code", "bin", "claude.exe"));
        var codexScript = AppHome.Resolved(Path.Combine(modules, "@openai", "codex", "bin", "codex.js"));

        Assert.Equal([claudeExe, "--resume", LaunchPlannerTests.Session, "\n" + LaunchPlannerTests.Hostile],
            claude.Line(LaunchPlannerTests.Hostile));
        Assert.Equal([node, codexScript, "resume", "thread.2", "\n" + LaunchPlannerTests.Hostile],
            codex.Line(LaunchPlannerTests.Hostile));
    }

    [Fact]
    public void EveryOtherScriptAndEveryShellIsRefused()
    {
        test.Write("", "bin", "node.exe");
        foreach (var name in new[] { "mine.cmd", "mine2.bat", "mine3.ps1", "claude.cmd" }) test.Write("", "bin", name);
        var env = Env(test["bin"]);
        foreach (var name in new[] { "mine", "mine.cmd", "mine2", "mine3", "claude" })
        {
            var error = Refused(() => AgentProgram.Find([name], env));
            Assert.Equal(LaunchError.UnsafeCommand(name), error);
            Assert.Contains("Use the program itself (.exe) as the command", error.Message);
        }
        // A package that points outside its folder, one with another name, one for another command.
        Npm("a", "@openai/codex", "codex", """{"codex":"../../../../bin/node.exe"}""", "x.js");
        Npm("b", "@openai/codex", "other", """{"codex":"x.js"}""", "x.js");
        test.Write("", "c", "codex.cmd");
        test.Write("""{"name":"evil","bin":{"codex":"x.js"}}""", "c", "node_modules", "@openai", "codex", "package.json");
        test.Write("", "c", "node_modules", "@openai", "codex", "x.js");
        foreach (var (folder, name) in new[] { ("a", "codex"), ("b", "other"), ("c", "codex") })
            Assert.Equal(LaunchError.UnsafeCommand(name), Refused(() => AgentProgram.Find([name], Env(test[folder], test["bin"]))));
        foreach (var name in new[] { "cmd", "PowerShell", "pwsh", "bash", "wsl" })
        {
            test.Write("", "shells", name + ".exe");
            Assert.Equal(LaunchError.UnsafeCommand(name), Refused(() => AgentProgram.Find([name, "-c", "claude"], Env(test["shells"]))));
        }
    }

    [Fact]
    public void LinksIntoTheProjectAreExcludedIncludingPackageAndNode()
    {
        var project = test.Folder("project");
        test.Folder("project", ".git");
        var cwd = test.Folder("project", "nested");
        var exe = test.Write("", "project", "claude.exe");
        var bin = test.Folder("bin");
        try { File.CreateSymbolicLink(test["bin", "claude.exe"], exe); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        Assert.Equal(LaunchError.ProgramNotFound("claude"), Refused(() => AgentProgram.Find(["claude"], Env(bin, project), cwd)));
        var script = Npm("npm", "@anthropic-ai/claude-code", "claude", """{"claude":"cli.js"}""", "cli.js");
        var node = test.Write("", "project", "node.exe");
        File.CreateSymbolicLink(test["npm", "node.exe"], node);
        Assert.Equal(LaunchError.ProgramNotFound("node"), Refused(() => AgentProgram.Find(["claude"], Env(test["npm"]), cwd)));
        File.Delete(script);
        File.CreateSymbolicLink(script, test.Write("", "project", "cli.js"));
        Assert.Equal(LaunchError.UnsafeCommand("claude"), Refused(() => AgentProgram.Find(["claude"], Env(test["npm"]), cwd)));
    }

    [Fact]
    public void TheCommandIsAProgramAndArguments()
    {
        var r = LaunchPlannerTests.Reminder(test, ReminderAction.New);
        var executable = test.Write("", "outside & א", "claude.exe");
        var plan = LaunchPlannerTests.Plan(test, r,
            new() { ClaudeCommand = $" {CommandLine.Join([executable, "--model", LaunchPlannerTests.Hostile])} " },
            env: Env(test["outside & א"]));
        Assert.Equal([executable, "--model", LaunchPlannerTests.Hostile], plan.Command);
        Assert.Equal([executable], LaunchPlannerTests.Plan(test, r, env: Env(test["outside & א"])).Command);
        Assert.Equal(["claude"], LaunchPlannerTests.Plan(test, r).Command);
    }

    [Fact]
    public void PowerShellLookupExcludesTheEntireRepository()
    {
        test.Folder("repo", ".git");
        var cwd = test.Folder("repo", "workspace & א");
        var inside = test.Write("", "repo", "bin", "pwsh.exe");
        test.Write("", "repo", "workspace & א", "pwsh.exe");
        var real = test.Write("", "installed", "pwsh.exe");
        var env = Env(".", test["repo", "bin"], cwd, test["installed"]);
        Assert.Equal(real, CommandRunner.PowerShell(env, cwd));
        Assert.NotEqual(inside, CommandRunner.PowerShell(Env(test["repo", "bin"]), cwd));
    }
}
