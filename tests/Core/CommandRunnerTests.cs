using System.Diagnostics;
using System.Text;

namespace AgentReminders.Tests;

public sealed class CommandRunnerTests : IDisposable
{
    private readonly TestFolder test = new();
    private string Cwd => test.Folder("workspace & א");
    private string Log => test["logs", "example.log"];

    private CommandRunner Runner(TimeSpan? timeout = null, bool old = false) => new()
    {
        Timeout = timeout ?? TimeSpan.FromMinutes(10), UserEnvironment = () => Env(old),
    };

    /// <summary>What a user has. On Windows that is the real one around it: without PATH and its module cache PowerShell finds nothing and needs 20 seconds.
    /// `old`: without PowerShell 7 in PATH, so Windows PowerShell 5.1 runs it.</summary>
    private Dictionary<string, string> Env(bool old = false)
    {
        var inherited = OperatingSystem.IsWindows() ? new Dictionary<string, string>(Paths.Environment, StringComparer.OrdinalIgnoreCase) : [];
        foreach (var (name, value) in test.Env(("EXAMPLE", "שלום"), ("claude_code_session_id", "outer-session"), ("my_PASSword", "made-up"))) inherited[name] = value;
        if (OperatingSystem.IsWindows() && old)
            inherited["PATH"] = string.Join(';', inherited["PATH"].Split(';').Where(x => x.Length > 0 && !File.Exists(Path.Combine(x, "pwsh.exe"))));
        return AgentRun.UserEnvironment(inherited, new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "saved-example", ["AGENT_REMINDERS_HOME"] = "excluded-example" });
    }

    private async Task Ends(int status, string command, CommandRunner runner)
    {
        var result = await runner.Run(command, Cwd, Log);
        Assert.True(result == new CommandResult(status, false), $"{command}: {result}, expected {status}\n{File.ReadAllText(Log)}");
    }

    /// <summary>Both PowerShells on Windows; one shell elsewhere.</summary>
    public static TheoryData<bool> Shells => OperatingSystem.IsWindows() ? [false, true] : [false];

    [Fact]
    public void FindsBothPowerShells()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.EndsWith("powershell.exe", CommandRunner.PowerShell(Env(old: true), Cwd), StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("pwsh.exe", CommandRunner.PowerShell(Env(), Cwd), StringComparison.OrdinalIgnoreCase);
    }

    [Theory, MemberData(nameof(Shells))]
    public async Task RunsInTheFolderWithTheStrippedEnvironmentAndEmptyInput(bool old)
    {
        var command = OperatingSystem.IsWindows()
            ? """[Console]::WriteLine((Get-Location).Path); [Console]::WriteLine($env:EXAMPLE); [Console]::WriteLine($env:claude_code_session_id + ':' + $env:my_PASSword); [Console]::Error.WriteLine('stderr'); [Console]::WriteLine($env:ANTHROPIC_API_KEY + ':' + $env:AGENT_REMINDERS_HOME); if ($null -ne [Console]::ReadLine()) { exit 6 }; exit 0"""
            : """
              printf '%s\n' "$PWD" "$EXAMPLE" "$claude_code_session_id:$my_PASSword"
              printf '%s\n' stderr >&2
              printf '%s\n' "$ANTHROPIC_API_KEY:$AGENT_REMINDERS_HOME"
              if read -r value; then exit 6; fi
              exit 0
              """;
        await Ends(0, command, Runner(old: old));
        var lines = File.ReadAllLines(Log);
        Assert.True(Paths.Same(Cwd, lines[0]), File.ReadAllText(Log));
        Assert.Equal(["שלום", ":", "stderr", "saved-example:"], lines.Skip(1));
    }

    [Theory, MemberData(nameof(Shells))]
    public async Task RecordsTheExitStatusOfTheLastCommand(bool old)
    {
        var cases = OperatingSystem.IsWindows()
            ? new[] { ("exit 7", 7), ("& cmd.exe /d /c exit 9", 9), ("& cmd.exe /d /c exit 9; Write-Output works", 0),
                ("Write-Error 'failed'", 1), ("if (", 1), ("throw 'failed'", 1) }
            : new[] { ("exit 7", 7), ("false; true", 0), ("true; false", 1), ("if (", 2) };
        foreach (var (command, status) in cases)
            await Ends(status, command, Runner(old: old));
    }

    [Theory, MemberData(nameof(Shells))]
    public async Task ErrorsAreReadableText(bool old)
    {
        await Ends(OperatingSystem.IsWindows() ? 1 : 3, OperatingSystem.IsWindows() ? "Write-Output 'before'; Write-Error 'a made-up failure שלום'" : "echo before; echo 'a made-up failure שלום' >&2; exit 3", Runner(old: old));
        var log = File.ReadAllText(Log);
        Assert.Contains("before", log);
        Assert.Contains("a made-up failure שלום", log);
        Assert.DoesNotContain("CLIXML", log);
        Assert.DoesNotContain("<Objs", log);
        Assert.False(log.Contains((char)27), log);  // no colors in a file
    }

    [Fact]
    public async Task CapsTheOutput()
    {
        var command = OperatingSystem.IsWindows() ? "[Console]::Write('א' * 1100000)" : "/usr/bin/yes 'שלום' | /usr/bin/head -c 1100000";
        Assert.Equal(new CommandResult(0, false), await Runner().Run(command, Cwd, Log));
        var bytes = File.ReadAllBytes(Log);
        Assert.InRange(bytes.Length, CommandRunner.OutputMax - 4, CommandRunner.OutputMax);
        Assert.EndsWith($"\n[Agent Reminders: output cut at {CommandRunner.OutputMax} bytes]\n",
            new UTF8Encoding(false, true).GetString(bytes));
    }

    [Fact]
    public async Task TimeoutKillsTheProcessGroup()
    {
        var pidFile = test["pid"];
        var command = OperatingSystem.IsWindows()
            ? $"$child = Start-Process -WindowStyle Hidden -FilePath '{CommandRunner.PowerShell(Env(), Cwd)}' -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 60' -PassThru; [IO.File]::WriteAllText('{pidFile}', $child.Id); Start-Sleep -Seconds 60"
            : """sleep 20 & printf '%s' "$!" > "$PWD/../pid"; wait""";
        Assert.Equal(new CommandResult(137, true), await Runner(TimeSpan.FromSeconds(OperatingSystem.IsWindows() ? 10 : 3)).Run(command, Cwd, Log));
        Assert.EndsWith($"\n[Agent Reminders: {CommandRunner.TimeoutMessage}]\n", File.ReadAllText(Log));
        var pid = int.Parse(File.ReadAllText(pidFile), System.Globalization.CultureInfo.InvariantCulture);
        var until = Stopwatch.StartNew();
        while (Processes.Current.Read(pid) is not null && until.Elapsed < TimeSpan.FromSeconds(2)) await Task.Delay(20);
        Assert.Null(Processes.Current.Read(pid));
    }

    [Fact]
    public async Task AProgramLeftInTheBackgroundSurvivesWithoutHoldingTheRun()
    {
        var command = OperatingSystem.IsWindows()
            ? $"Start-Process -NoNewWindow -FilePath '{CommandRunner.PowerShell(Env(), Cwd)}' -ArgumentList '-NoProfile','-EncodedCommand','{Convert.ToBase64String(Encoding.Unicode.GetBytes("Start-Sleep -Seconds 3; [IO.File]::WriteAllText($pwd.Path + '/done', 'ok')"))}'; exit 0"
            : """(sleep 3; printf ok > done) & exit 0""";
        var clock = Stopwatch.StartNew();
        Assert.Equal(new CommandResult(0, false), await Runner().Run(command, Cwd, Log));
        var file = Path.Combine(Cwd, "done");
        Assert.False(File.Exists(file));  // The runner returned before the background command.
        // The program may still have the file open, and empty, when it first shows up.
        while (Files.Read(file) is not { Length: > 0 } && clock.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(25);
        Assert.Equal("ok", File.ReadAllText(file));
    }

    [Fact]
    public async Task StartingACommandPrunesOnlyItsExpiredLogNames()
    {
        var now = DateTimeOffset.UtcNow;
        var old = test.Write("old", "logs", Reminder.LogName("aaaa0001", now.AddDays(-8))!);
        var recent = test.Write("keep", "logs", Reminder.LogName("aaaa0001", now.AddDays(-6))!);
        var unrelated = test.Write("keep", "logs", "aaaa0001-0001.log");
        foreach (var path in new[] { old, unrelated }) File.SetLastWriteTimeUtc(path, now.AddDays(-8).UtcDateTime);
        File.SetLastWriteTimeUtc(recent, now.AddDays(-6).UtcDateTime);

        await Ends(0, "exit 0", Runner());
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(unrelated));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task ExitStatusSurvivesACommandLogWriteFailure(int status)
    {
        // A directory at the log path blocks both writes without blocking the command.
        Directory.CreateDirectory(Log);
        var result = await Runner().Run($"exit {status}", Cwd, Log);
        Assert.Equal(status, result.Status);
        Assert.False(result.TimedOut);
        Assert.Contains(Log, result.OutputWarning);
    }

    [Fact(Skip = "Windows job objects are only available on Windows", SkipUnless = nameof(IsWindows))]
    public async Task ClosingAnActiveCommandJobEndsTheWholeTree()
    {
        var env = Env();
        var shell = CommandRunner.PowerShell(env, Cwd);
        var pidFile = test["process-ids"];
        var command = $"""
            $child = Start-Process -NoNewWindow -FilePath '{shell}' -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 60' -PassThru
            [IO.File]::WriteAllText('{pidFile}.partial', "$PID $($child.Id)")
            [IO.File]::Move('{pidFile}.partial', '{pidFile}')
            Start-Sleep -Seconds 60
            """;
        using var tree = ProcessTree.Start(CommandRunner.Line(command, Cwd, env), Cwd, env);
        var clock = Stopwatch.StartNew();
        while (!File.Exists(pidFile) && !tree.Exited && clock.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(20);
        if (!File.Exists(pidFile)) tree.Stop();
        var ids = File.ReadAllText(pidFile).Split(' ').Select(s => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        using var parent = Process.GetProcessById(ids[0]);
        using var child = Process.GetProcessById(ids[1]);
        Assert.False(parent.HasExited);
        Assert.False(child.HasExited);
        tree.Dispose();
        try
        {
            Assert.True(parent.WaitForExit(2000));
            Assert.True(child.WaitForExit(2000));
        }
        finally
        {
            foreach (var process in new[] { child, parent })
                if (!process.HasExited) process.Kill();
        }
    }

    [Fact(Skip = "Windows job objects are only available on Windows", SkipUnless = nameof(IsWindows))]
    public async Task WhatAFinishedCommandOpenedStays()
    {
        var env = Env();
        var shell = CommandRunner.PowerShell(env, Cwd);
        var pidFile = test["opened"];
        var result = await Runner().Run($"""
            $opened = Start-Process -WindowStyle Hidden -FilePath '{shell}' -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 60' -PassThru
            [IO.File]::WriteAllText('{pidFile}', "$($opened.Id)")
            """, Cwd, Log);
        Assert.Equal(0, result.Status);
        using var opened = Process.GetProcessById(int.Parse(File.ReadAllText(pidFile), System.Globalization.CultureInfo.InvariantCulture));
        try { Assert.False(opened.WaitForExit(1000)); }
        finally { if (!opened.HasExited) opened.Kill(); }
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact]
    public async Task AMissingFolderThrows()
    {
        await Assert.ThrowsAsync<LaunchError>(() => Runner().Run("exit 0", test["gone"], Log));
        Assert.False(File.Exists(Log));
    }

    [Fact]
    public void PowerShellEncodesTheWholeCommandWithinTheWindowsLimit()
    {
        var input = LaunchPlannerTests.Hostile + new string('x', Reminder.CommandMaxBytes - Encoding.UTF8.GetByteCount(LaunchPlannerTests.Hostile));
        var line = CommandRunner.Bootstrap(input);
        Assert.DoesNotContain(line, c => c is '"' or '\r' or '\n' || c > 126);
        var script = Encoding.UTF8.GetString(Convert.FromBase64String(line.Split('\'')[1]));
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(input)), script);
        Assert.DoesNotContain(LaunchPlannerTests.Hostile, script);
        Assert.True(CommandLine.Join([@"C:\Program Files\PowerShell\7\pwsh.exe", "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", line]).Length < CommandLine.Limit);
    }

    public void Dispose() => test.Dispose();

    [Fact]
    public void PruningKeepsLinksInsideTheRunsFolder()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Portable symlink test.");
        using var folder = new TestFolder();
        var runs = folder.Folder("runs");
        var target = folder.Write("Keep me", "outside.txt");
        var link = folder["runs", "abcd0001-101.log"];
        File.CreateSymbolicLink(link, target);
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(target, now.AddDays(-9).UtcDateTime);
        CommandRunner.RemoveOldLogs(runs, now.AddDays(8));
        Assert.True(File.Exists(target));
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    [Fact]
    public void PruningLeavesTheTargetOfALinkedRunsFolderAlone()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Portable symlink test.");
        using var folder = new TestFolder();
        var target = folder.Folder("target");
        var file = folder.Write("Keep me", "target", "abcd0001-101.log");
        var runs = folder["runs"];
        Directory.CreateSymbolicLink(runs, target);
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(file, now.AddDays(-8).UtcDateTime);
        CommandRunner.RemoveOldLogs(runs, now);
        CommandRunner.RemoveOldLogs(runs + System.IO.Path.DirectorySeparatorChar, now);
        Assert.True(File.Exists(file));
    }

}
