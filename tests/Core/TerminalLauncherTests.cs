namespace AgentReminders.Tests;

// The Windows desktop decides whether a minimized console gets focus. These tests check which process and arguments it receives.
public sealed class TerminalLauncherTests : IDisposable
{
    private readonly TestFolder test = new();
    private string Runs => test["runs"];

    private LaunchPlan Plan(Launcher launcher, string? custom = null) => LaunchPlannerTests.Plan(test, LaunchPlannerTests.Reminder(test),
        new() { Launcher = launcher, CustomCommand = custom ?? "runner {script}" });

    private TerminalLauncher Terminal(int timeout = 2000, string? delay = null) => new(Runs, AgentRunTests.FakeAgent)
    {
        Limit = TimeSpan.FromMilliseconds(timeout),
        UserEnvironment = () => delay is null ? test.Env(("FAKE_CLAUDE", Runs))
            : test.Env(("FAKE_CLAUDE", Runs), ("FAKE_START_DELAY", delay)),
    };

    [Fact]
    public async Task AConsoleWaitsForTheAgentAndTheFilesHoldTheRun()
    {
        var plan = Plan(Launcher.Powershell);
        var (error, note) = await Terminal(delay: "40", timeout: 5000).Launch(plan);
        Assert.Null(error);
        Assert.Equal("", note);
        Assert.True(File.Exists(AgentRun.StartedPath(Runs, plan.RunID)));
        Assert.Equal(plan.PromptText, File.ReadAllText(plan.PromptPath));
        Assert.Equal(plan.Arguments, LaunchPlan.FromJson(Json.Parse(File.ReadAllBytes(AgentRun.RecordPath(Runs, plan.RunID)))).Arguments);
        Assert.Contains("already", (await Terminal().Launch(plan)).Error);
    }

    [Fact]
    public async Task AClaimInProgressCanConfirmAfterTheFirstLimit()
    {
        var plan = Plan(Launcher.Powershell);
        using var starting = Files.Lock(AgentRun.LockPath(Runs, plan.RunID), TimeSpan.Zero);
        var pending = Terminal(timeout: 600).Launch(plan);
        var path = AgentRun.RecordPath(Runs, plan.RunID);
        var until = DateTime.UtcNow.AddSeconds(3);
        while (!File.Exists(path) && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.True(File.Exists(path));
        await Task.Delay(800);
        Assert.False(pending.IsCompleted);
        Files.Claim(AgentRun.ClaimedPath(Runs, plan.RunID));
        Files.Claim(AgentRun.StartedPath(Runs, plan.RunID));
        Assert.Null((await pending).Error);
    }

    [Fact]
    public async Task AClaimInProgressWithoutAnAnswerIsInDoubt()
    {
        var plan = Plan(Launcher.Powershell);
        using var starting = Files.Lock(AgentRun.LockPath(Runs, plan.RunID), TimeSpan.Zero);
        var answer = await Terminal(timeout: 200).Launch(plan);
        Assert.Contains("has not confirmed that it started", answer.Error);
        Assert.True(answer.Doubt);
        Assert.False(File.Exists(AgentRun.ClaimedPath(Runs, plan.RunID)));
    }

    [Theory]
    [InlineData("exit locked")]
    [InlineData("helper claimed")]
    [InlineData("console closed")]
    [InlineData("claim cannot be made")]
    public async Task ADispatchedRunWithAnUncertainStartLeavesDoubt(string problem)
    {
        var plan = Plan(Launcher.Powershell);
        var pending = Terminal(timeout: 1000).Launch(plan);
        var record = AgentRun.RecordPath(Runs, plan.RunID);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(record) && clock.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(10);
        Assert.True(File.Exists(record));
        var claimed = AgentRun.ClaimedPath(Runs, plan.RunID);
        var exit = AgentRun.ExitPath(Runs, plan.RunID);
        using var hold = problem == "exit locked" ? Files.Lock(exit, TimeSpan.Zero) : null;
        if (problem == "exit locked") Files.Claim(AgentRun.StartedPath(Runs, plan.RunID));
        else if (problem is "helper claimed" or "console closed")
        {
            Files.Claim(claimed);
            if (problem == "console closed") Files.Write(exit, "129 0\n"u8);
        }
        else Directory.CreateDirectory(claimed);
        var outcome = await pending.WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Contains("has not confirmed that it started", outcome.Error);
        Assert.True(outcome.Doubt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task AStarterEndingSuccessfullyDoesNotProveTheAgentStarted(int choice)
    {
        // The fake is the starter. An independent agent-run invocation owns the .started/.exit protocol.
        var launcher = (Launcher)choice;
        FakeProgram("wt.exe");
        var custom = CommandLine.Join([AgentRunTests.FakeAgent]) + " agent-run " + LaunchPlannerTests.NewId + " {script}";
        var plan = Plan(launcher, custom);
        var terminal = new TerminalLauncher(Runs, AgentRunTests.FakeAgent)
        {
            Limit = TimeSpan.FromSeconds(1),
            UserEnvironment = () => test.Env(("FAKE_CLAUDE", Runs), ("PATH", test["bin"])),
        };
        var pending = terminal.Launch(plan);
        var result = await pending;
        Assert.NotNull(result.Error);
        Assert.False(File.Exists(AgentRun.StartedPath(Runs, plan.RunID)));
        Assert.True(File.Exists(AgentRun.ClaimedPath(Runs, plan.RunID)));
        Assert.Equal(1, AgentRun.Run(plan.RunID, false, Runs, test.Env()));
    }

    [Theory]
    [InlineData(0, 127, 0, true)]
    [InlineData(1, 7, 1, true)]
    [InlineData(3, 9, 1, true)]
    [InlineData(0, 0, 0, false)]
    [InlineData(1, 127, 3, false)]
    public async Task EarlyAgentExitRecordDeterminesLaunchResult(int choice, int status, int seconds, bool failed)
    {
        FakeProgram("wt.exe");
        var custom = CommandLine.Join([AgentRunTests.FakeAgent]) + " agent-run " + LaunchPlannerTests.NewId + " {script}";
        var plan = Plan((Launcher)choice, custom);
        var launcher = new TerminalLauncher(Runs, AgentRunTests.FakeAgent)
        {
            Limit = TimeSpan.FromSeconds(5),
            UserEnvironment = () => test.Env(("FAKE_CLAUDE", test.Folder("observed")), ("PATH", test["bin"])),
        };
        var pending = launcher.Launch(plan);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(AgentRun.RecordPath(Runs, plan.RunID)) && clock.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Delay(20);
        Assert.True(File.Exists(AgentRun.RecordPath(Runs, plan.RunID)));
        Files.Claim(AgentRun.StartedPath(Runs, plan.RunID));
        await Task.Delay(150);
        Files.Write(AgentRun.ExitPath(Runs, plan.RunID), System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{status} {seconds}\n")));
        var result = await pending;
        if (failed)
        {
            Assert.Contains($"status {status}", result.Error);
            Assert.True(result.Doubt);
        }
        else Assert.Null(result.Error);
    }

    [Fact]
    public async Task TheAgentsLastWordsAreOnTheCard()
    {
        var plan = Plan(Launcher.Powershell);
        var pending = Terminal(timeout: 5000).Launch(plan);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(AgentRun.RecordPath(Runs, plan.RunID)) && clock.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(20);
        Files.Claim(AgentRun.StartedPath(Runs, plan.RunID));
        Files.Write(AgentRun.ExitPath(Runs, plan.RunID), "1 0\n"u8);
        await Task.Delay(300); // Reading the console takes its time.
        Files.Write(AgentRun.WordsPath(Runs, plan.RunID), "The session is open elsewhere.\n"u8);
        Assert.Equal("The agent ended at once (status 1): The session is open elsewhere.", (await pending).Error);
        Assert.False(File.Exists(AgentRun.WordsPath(Runs, plan.RunID)));
    }

    [Fact]
    public async Task AFailedAgentStartIsReportedFromItsErrorFile()
    {
        var plan = Plan(Launcher.Powershell) with { Command = [test["not-installed.exe"]] };
        var pending = Terminal(timeout: 5000).Launch(plan);
        var path = AgentRun.RecordPath(Runs, plan.RunID);
        var until = DateTime.UtcNow.AddSeconds(3);
        while (!File.Exists(path) && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.True(File.Exists(path));
        Assert.Equal(127, AgentRun.Run(plan.RunID, false, Runs, test.Env()));
        var result = await pending;
        Assert.Contains("the agent did not start", result.Error);
        Assert.Contains(AgentRun.ErrorPath(Runs, plan.RunID), result.Error);
        Assert.False(result.Doubt);
    }

    [Fact]
    public void WhatATerminalGets()
    {
        var wt = test.Write("", "bin", "wt.exe");
        var plan = Plan(Launcher.WindowsTerminal);
        var line = Terminal().Line(plan, test.Env(("PATH", test["bin"])));
        Assert.Equal([wt, "-w", "new", "new-tab", "--title", TerminalLauncher.Escaped(plan.Title), "-d",
            plan.Cwd, AgentRunTests.FakeAgent, "agent-run", plan.RunID], line);
        Assert.Contains("\\;", line[5]);
        Assert.DoesNotContain("What to do", string.Join(' ', line));
        Assert.Equal([AgentRunTests.FakeAgent, "agent-run", plan.RunID], Terminal().Line(plan with { Launcher = Launcher.Powershell }, test.Env()));
    }

    [Fact]
    public void ACustomWindowsTerminalLineEscapesOnlySubstitutions()
    {
        var wt = test.Write("", "bin", "wt.exe");
        var plan = Plan(Launcher.Custom, "wt.exe --title {title} -d {cwd} {script} ; new-tab {prompt_file}");
        var line = Terminal().Line(plan, test.Env(("PATH", test["bin"])));
        Assert.Equal([wt, "--title", TerminalLauncher.Escaped(plan.Title), "-d", plan.Cwd,
            AgentRunTests.FakeAgent, "agent-run", plan.RunID, ";", "new-tab", plan.PromptPath], line);
    }

    [Fact]
    public void CodeUsesItsExecutableBesideTheShimThenTheStandardFolders()
    {
        test.Write("", "vscode", "bin", "code.cmd");
        var sibling = test.Write("", "vscode", "Code.exe");
        var user = test.Write("", "local", "Programs", "Microsoft VS Code", "Code.exe");
        var machine = test.Write("", "programs", "Microsoft VS Code", "Code.exe");
        var env = test.Env(("PATH", test["vscode", "bin"]), ("LOCALAPPDATA", test["local"]), ("ProgramFiles", test["programs"]));
        var plan = Plan(Launcher.Vscode);
        Assert.Equal([sibling, plan.Cwd], Terminal().Line(plan, env));
        File.Delete(sibling);
        Assert.Equal(user, TerminalLauncher.Code(env));
        File.Delete(user);
        Assert.Equal(machine, TerminalLauncher.Code(env));
    }

    [Fact]
    public void OldRunsGoAfterSevenDays()
    {
        var id = LaunchPlannerTests.NewId;
        var old = test.Write("", "runs", id + ".prompt.md");
        var recent = test.Write("", "runs", id + ".started");
        var words = test.Write("", "runs", id + ".words");
        var unrelated = test.Write("", "runs", "a.log");
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(old, now.AddDays(-8).UtcDateTime);
        File.SetLastWriteTimeUtc(unrelated, now.AddDays(-8).UtcDateTime);
        File.SetLastWriteTimeUtc(words, now.AddMinutes(-2).UtcDateTime); // what an agent said stays only until its card shows it
        TerminalLauncher.RemoveOldRuns(Runs, now);
        Assert.False(File.Exists(old));
        Assert.False(File.Exists(words));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public async Task VSCodeStartsTheFolderBeforePassingTheEncodedLink()
    {
        FakeProgram("Code.exe");
        var plan = Plan(Launcher.Vscode);
        var observed = test.Folder("observed");
        var terminal = new TerminalLauncher(Runs)
        {
            UserEnvironment = () => test.Env(("FAKE_CLAUDE", observed), ("PATH", test["bin"])),
        };
        var result = await terminal.Launch(plan);
        Assert.Null(result.Error);
        var log = test["observed", "starts.jsonl"];
        var until = DateTime.UtcNow.AddSeconds(3);
        while ((!File.Exists(log) || File.ReadAllLines(log).Length < 2) && DateTime.UtcNow < until) await Task.Delay(25);
        var entries = File.ReadAllLines(log).Select(line => Json.List(Json.Parse(line).At("args"), Json.Text)).ToArray();
        Assert.Equal(2, entries.Length);
        Assert.Equal([plan.Cwd], entries[0]);
        Assert.Equal(["--open-url", LaunchPlanner.VscodeLink(plan.SessionID, plan.PromptText, plan.PromptPath)], entries[1]);
    }

    private void FakeProgram(string name)
    {
        var destination = test.Folder("bin");
        File.Copy(AgentRunTests.FakeAgent, Path.Combine(destination, name));
        foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, "claude" + suffix), Path.Combine(destination, "claude" + suffix));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "AgentReminders.Core.dll"), Path.Combine(destination, "AgentReminders.Core.dll"));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(destination, name), File.GetUnixFileMode(AgentRunTests.FakeAgent));
    }

    public void Dispose() => test.Dispose();

    [Fact]
    public void PruningKeepsLinksInsideTheRunsFolder()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Portable symlink test.");
        using var folder = new TestFolder();
        var runs = folder.Folder("runs");
        var target = folder.Write("Keep me", "outside.txt");
        var link = folder["runs", Guid.NewGuid().ToString("D") + ".prompt.md"];
        File.CreateSymbolicLink(link, target);
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(target, now.AddDays(-9).UtcDateTime);
        TerminalLauncher.RemoveOldRuns(runs, now.AddDays(8));
        Assert.True(File.Exists(target));
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    [Fact]
    public void PruningLeavesTheTargetOfALinkedRunsFolderAlone()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Portable symlink test.");
        using var folder = new TestFolder();
        var target = folder.Folder("target");
        var file = folder.Write("Keep me", "target", Guid.NewGuid().ToString("D") + ".prompt.md");
        var runs = folder["runs"];
        Directory.CreateSymbolicLink(runs, target);
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(file, now.AddDays(-8).UtcDateTime);
        TerminalLauncher.RemoveOldRuns(runs, now);
        TerminalLauncher.RemoveOldRuns(runs + System.IO.Path.DirectorySeparatorChar, now);
        Assert.True(File.Exists(file));
    }

}
