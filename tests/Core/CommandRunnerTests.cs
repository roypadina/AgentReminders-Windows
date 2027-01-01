using System.Diagnostics;
using System.Text;

namespace AgentReminders.Tests;

public sealed class CommandRunnerTests : IDisposable
{
    private readonly TestFolder test = new();
    private string Cwd => test.Folder("workspace & א");
    private string Log => test["logs", "example.log"];

    private CommandRunner Runner(TimeSpan? timeout = null) => new()
    {
        Timeout = timeout ?? TimeSpan.FromMinutes(10),
        UserEnvironment = () => AgentRun.UserEnvironment(
            test.Env(("EXAMPLE", "שלום"), ("claude_code_session_id", "outer-session"), ("my_PASSword", "made-up"),
                ("SystemRoot", Path.GetDirectoryName(Environment.SystemDirectory) ?? ""), ("TEMP", test.Path)),
            new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "saved-example", ["AGENT_REMINDERS_HOME"] = "excluded-example" }),
    };

    [Fact]
    public async Task RunsInTheFolderWithTheStrippedEnvironmentAndEmptyInput()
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
        Assert.Equal(new CommandResult(0, false), await Runner().Run(command, Cwd, Log));
        var lines = File.ReadAllLines(Log);
        Assert.True(Paths.Same(Cwd, lines[0]));
        Assert.Equal(["שלום", ":", "stderr", "saved-example:"], lines.Skip(1));
    }

    [Fact]
    public async Task RecordsTheExitStatusOfTheLastCommand()
    {
        var cases = OperatingSystem.IsWindows()
            ? new[] { ("exit 7", 7), ("& cmd.exe /d /c exit 9", 9), ("& cmd.exe /d /c exit 9; Write-Output works", 0),
                ("Write-Error 'failed'", 1), ("if (", 1), ("throw 'failed'", 1) }
            : new[] { ("exit 7", 7), ("false; true", 0), ("true; false", 1), ("if (", 2) };
        foreach (var (command, status) in cases)
            Assert.Equal(new CommandResult(status, false), await Runner().Run(command, Cwd, Log));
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
            ? $"$child = Start-Process -WindowStyle Hidden -FilePath '{CommandRunner.PowerShell(test.Env(), Cwd)}' -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 20' -PassThru; [IO.File]::WriteAllText('{pidFile}', $child.Id); Start-Sleep -Seconds 20"
            : """sleep 20 & printf '%s' "$!" > "$PWD/../pid"; wait""";
        Assert.Equal(new CommandResult(137, true), await Runner(TimeSpan.FromSeconds(3)).Run(command, Cwd, Log));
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
            ? $"Start-Process -NoNewWindow -FilePath '{CommandRunner.PowerShell(test.Env(), Cwd)}' -ArgumentList '-NoProfile','-EncodedCommand','{CommandRunner.EncodedCommand("Start-Sleep -Seconds 3; [IO.File]::WriteAllText($pwd.Path + ''/done'', ''ok'')".Replace("''", "'", StringComparison.Ordinal))}'; exit 0"
            : """(sleep 3; printf ok > done) & exit 0""";
        var clock = Stopwatch.StartNew();
        Assert.Equal(new CommandResult(0, false), await Runner().Run(command, Cwd, Log));
        var file = Path.Combine(Cwd, "done");
        Assert.False(File.Exists(file));  // The runner returned before the background command.
        while (!File.Exists(file) && clock.Elapsed < TimeSpan.FromSeconds(8)) await Task.Delay(25);
        Assert.Equal("ok", File.ReadAllText(file));
    }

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
        var encoded = CommandRunner.EncodedCommand(input);
        var script = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
        Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(input)), script);
        Assert.DoesNotContain(LaunchPlannerTests.Hostile, script);
        Assert.True(CommandLine.Join([@"C:\Program Files\PowerShell\7\pwsh.exe", "-NoLogo", "-NoProfile",
            "-NonInteractive", "-EncodedCommand", encoded]).Length < CommandLine.Limit);
    }

    public void Dispose() => test.Dispose();
}
