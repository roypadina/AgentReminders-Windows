using System.Text.Json.Nodes;

namespace AgentReminders.Tests;

// Console close, logoff, and interruption are Windows console behavior. Run/claim/argv are tested without a window.
public sealed class AgentRunTests : IDisposable
{
    private readonly TestFolder test = new();
    internal static string FakeAgent => FakeProgram("claude");
    private static string FakeProgram(string name) => Path.Combine(AppContext.BaseDirectory, name + (OperatingSystem.IsWindows() ? ".exe" : ""));

    private string Runs => test["runs"];
    private Dictionary<string, string> Env() => test.Env(("FAKE_CLAUDE", test.Folder("observed")), ("FAKE_AGENT_STATUS", "7"),
        ("claude_code_session_id", "parent"), ("GH_TOKEN", "made-up"), ("credentials_example", "made-up"), ("PATH", AppContext.BaseDirectory));

    private LaunchPlan Write(AgentKind kind = AgentKind.Claude, Func<LaunchPlan, LaunchPlan>? change = null)
    {
        var reminder = LaunchPlannerTests.Reminder(test, agent: kind) with { ConfigDir = test.Folder("profile & א") };
        var plan = LaunchPlannerTests.Plan(test, reminder);
        plan = plan with { Command = [FakeProgram(kind.Raw()), "--model", LaunchPlannerTests.Hostile] };
        if (change is not null) plan = change(plan);
        test.Write(plan.PromptText, "runs", plan.RunID + ".prompt.md");
        Files.Write(AgentRun.RecordPath(Runs, plan.RunID), Json.Bytes(plan.ToJson(), JsonStyle.Compact));
        return plan;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheAgentGetsItsArgumentsFolderAndPrompt(bool codex)
    {
        var plan = Write(codex ? AgentKind.Codex : AgentKind.Claude);
        Assert.Equal(7, AgentRun.Run(plan.RunID, false, Runs, Env()));
        Assert.True(File.Exists(AgentRun.StartedPath(Runs, plan.RunID)));
        Assert.StartsWith("7 ", File.ReadAllText(AgentRun.ExitPath(Runs, plan.RunID)));
        var start = Assert.IsType<JsonObject>(Json.Parse(Assert.Single(File.ReadAllLines(test["observed", "starts.jsonl"]))));
        Assert.Equal(plan.Line(plan.PromptText).Skip(1), Json.List(start["args"], Json.Text));
        Assert.True(Paths.Same(plan.Cwd, Json.Text(start["cwd"])));
        Assert.Equal(plan.ConfigDir, Json.AsText(start["configDir"]));
        var variables = Json.List(start["variables"], Json.Text);
        Assert.DoesNotContain(variables, x => x.Equals("claude_code_session_id", StringComparison.OrdinalIgnoreCase)
            || x.Equals("GH_TOKEN", StringComparison.OrdinalIgnoreCase) || x.Equals("credentials_example", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "Only a Windows console can be read back", SkipUnless = nameof(IsWindows))]
    public void AnAgentThatEndsAtOnceLeavesItsLastWords()
    {
        var plan = Write();
        var said = "This session is still open in another window. " + string.Concat(Enumerable.Repeat("Close it there first. ", 6)).TrimEnd();
        var env = Env();
        (env["FAKE_CLAUDE"], env["FAKE_AGENT_SAYS"], env["SystemRoot"]) = (Runs, "\u250C\u2500 first line\n\n" + said, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        using var console = StartedProgram.Start([FakeAgent, "real-agent-run", plan.RunID], Runs, env, keep: true);
        Assert.True(console.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(7, console.ExitCode);
        var words = File.ReadAllText(AgentRun.WordsPath(Runs, plan.RunID));
        Assert.EndsWith(said + "\n", words);
    }

    [Fact]
    public void LastWordsAreShortPlainAndWhole()
    {
        string Row(string text) => text.PadRight(20);
        Assert.Null(LastWords.Of([Row(""), Row("  ")], 20));
        Assert.Equal("one two three", LastWords.Of([Row("zero"), Row("one"), Row(""), Row("\u2502 two \u2502"), Row("three"), Row("")], 20));
        Assert.Equal("a line that is longer than the console", LastWords.Of(["a line that is longe", Row("r than the console")], 20));
        Assert.Equal("red text", LastWords.Of([Row("\u001bred \u202Etext")], 20));
        var endless = LastWords.Of([new string('x', 500)], 500)!;
        Assert.Equal((241, '…'), (endless.Length, endless[^1]));
        Assert.Equal("short", LastWords.Of([Row(""), new string('x', 239), "short"], 300));
    }

    [Fact]
    public void ASecondCallStartsNothing()
    {
        var plan = Write();
        Assert.Equal(7, AgentRun.Run(plan.RunID, false, Runs, Env()));
        Assert.Equal(1, AgentRun.Run(plan.RunID, false, Runs, Env()));
        Assert.Single(File.ReadAllLines(test["observed", "starts.jsonl"]));
    }

    [Fact]
    public async Task ManyCallsAtOnceStartOneAgent()
    {
        var plan = Write();
        var env = Env();
        var codes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => AgentRun.Run(plan.RunID, false, Runs, env))));
        Assert.Equal(7, Assert.Single(codes, x => x != 1));
        Assert.Single(File.ReadAllLines(test["observed", "starts.jsonl"]));
    }

    [Fact]
    public void OnlyAWholeRecordStarts()
    {
        var plan = Write(change: p => p with { PromptPath = test["someone-elses-prompt.md"] });
        Assert.Equal(1, AgentRun.Run(plan.RunID, false, Runs, Env()));
        Assert.Equal(1, AgentRun.Run("../not-an-id", false, Runs, Env()));
        Files.Write(AgentRun.RecordPath(Runs, plan.RunID), "{"u8);
        Assert.Equal(1, AgentRun.Run(plan.RunID, false, Runs, Env()));
        var missing = Write();
        Files.Delete(missing.PromptPath);
        Assert.Equal(1, AgentRun.Run(missing.RunID, false, Runs, Env()));
        Assert.False(test.Has("observed", "starts.jsonl"));
        Assert.False(File.Exists(AgentRun.ClaimedPath(Runs, plan.RunID)));
    }

    [Fact]
    public void AnAgentThatCannotStartHasAnEndAndError()
    {
        var plan = Write(change: p => p with { Command = [test["not-installed.exe"]] });
        Assert.Equal(127, AgentRun.Run(plan.RunID, false, Runs, Env()));
        Assert.False(File.Exists(AgentRun.StartedPath(Runs, plan.RunID)));
        Assert.StartsWith("127 ", File.ReadAllText(AgentRun.ExitPath(Runs, plan.RunID)));
        Assert.Contains("the agent did not start", File.ReadAllText(AgentRun.ErrorPath(Runs, plan.RunID)));
        Assert.Equal(1, AgentRun.Run(plan.RunID, false, Runs, Env()));
    }

    [Fact]
    public void AClaimedRunStaysClaimedEvenWithoutAStart()
    {
        var plan = Write();
        Assert.True(Files.Claim(AgentRun.ClaimedPath(Runs, plan.RunID)));
        Assert.Equal(1, AgentRun.Run(plan.RunID, false, Runs, Env()));
        Assert.False(test.Has("observed", "starts.jsonl"));
    }

    [Fact]
    public void TheEnvironmentKeepsSavedSettingsAndDropsInheritedCredentials()
    {
        var inherited = new Dictionary<string, string>
        {
            ["CLAUDE_CODE_SESSION_ID"] = "outer-session", ["GH_TOKEN"] = "inherited-example",
            ["PATH"] = "old-bin", ["AGENT_REMINDERS_HOME"] = "inherited-home", ["HOME"] = test.Path,
        };
        var saved = new Dictionary<string, string>
        {
            ["CLAUDE_CONFIG_DIR"] = test["profile"], ["CLAUDE_CODE_USE_BEDROCK"] = "1",
            ["ANTHROPIC_API_KEY"] = "saved-example", ["CODEX_HOME"] = test["codex"],
            ["Path"] = "saved-bin", ["agent_reminders_store"] = "saved-store",
        };
        var env = AgentRun.UserEnvironment(inherited, saved);
        Assert.False(env.ContainsKey("CLAUDE_CODE_SESSION_ID"));
        Assert.False(env.ContainsKey("GH_TOKEN"));
        Assert.Equal(test["profile"], env["CLAUDE_CONFIG_DIR"]);
        Assert.Equal("1", env["CLAUDE_CODE_USE_BEDROCK"]);
        Assert.Equal(test["codex"], env["CODEX_HOME"]);
        Assert.Equal("saved-example", env["ANTHROPIC_API_KEY"]);
        Assert.Equal("saved-bin", env["PATH"]);
        Assert.Equal(test.Path, env["HOME"]);
        Assert.DoesNotContain(env.Keys, key => key.StartsWith("AGENT_REMINDERS_", StringComparison.OrdinalIgnoreCase));
    }

    public void Dispose() => test.Dispose();
}
