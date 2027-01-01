namespace AgentReminders.Tests;

public sealed class FollowupWordsTests
{
    [Fact]
    public async Task BusyWordsMustNotLoseExit()
    {
        using var folder = new TestFolder();
        var runs = folder.Folder("runs");
        var plan = LaunchPlannerTests.Plan(folder, LaunchPlannerTests.Reminder(folder), new() { Launcher = Launcher.Powershell });
        var terminal = new TerminalLauncher(runs, AgentRunTests.FakeAgent)
        {
            Limit = TimeSpan.FromSeconds(5),
            UserEnvironment = () => folder.Env(("FAKE_CLAUDE", runs))
        };
        var pending = terminal.Launch(plan);
        for (var i = 0; i < 150 && !File.Exists(AgentRun.RecordPath(runs, plan.RunID)); i++) await Task.Delay(20);
        var path = AgentRun.WordsPath(runs, plan.RunID);
        using var held = Files.Lock(path, TimeSpan.Zero);
        Files.Claim(AgentRun.StartedPath(runs, plan.RunID));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Files.Write(AgentRun.ExitPath(runs, plan.RunID), "7 0\n"u8);
        var result = await pending;
        Assert.True(clock.Elapsed.TotalSeconds < 1.5 && result.Error?.Contains("status 7", StringComparison.Ordinal) == true, $"{clock.Elapsed} {result.Error}");
    }
}
