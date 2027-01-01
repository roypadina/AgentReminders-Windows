using System.Diagnostics;
using System.Text.Json.Nodes;

namespace AgentReminders.Tests;

// macOS shell scripts, Ghostex reuse, and the Ghostty permission prompt do not apply to Windows.
public sealed class LaunchPlannerTests : IDisposable
{
    private readonly TestFolder test = new();
    internal const string Hostile = "-lead \" & calc; %PATH% %COMSPEC% $(example) `example` 'quoted'\nשלום";
    internal const string Session = "aabbccdd-0000-4000-8000-000000000001";
    internal const string NewId = "aabbccdd-0000-4000-8000-000000000002";
    internal static readonly DateTimeOffset Now = new(2027, 1, 15, 9, 0, 0, TimeSpan.Zero);

    internal static Reminder Reminder(TestFolder folder, ReminderAction action = ReminderAction.Resume, AgentKind agent = AgentKind.Claude) =>
        new("aaaa0001", Hostile, Now, Now.AddHours(-1), Session)
        {
            Cwd = folder.Folder("workspace & א"), Notes = "Deploy 42\nsecond line", Prompt = Hostile,
            Action = action, Agent = agent, SessionID = agent == AgentKind.Claude ? Session : "thread.2",
        };

    internal static LaunchPlan Plan(TestFolder folder, Reminder reminder, LaunchSettings? settings = null, bool automatic = false,
        IReadOnlyDictionary<string, string>? env = null, Func<Launcher, bool>? installed = null) =>
        LaunchPlanner.Plan(reminder, settings ?? new(), Guid.NewGuid().Lower(), folder["runs"], folder.Path, NewId, Now,
            installed, automatic: automatic, timeZone: TimeZoneInfo.Utc, env: env);

    [Fact]
    public void CommandsPerAgentAndAction()
    {
        var claude = Plan(test, Reminder(test));
        Assert.Equal(["claude"], claude.Command);
        Assert.Equal(["--resume", Session], claude.Arguments);
        var codex = Plan(test, Reminder(test, agent: AgentKind.Codex));
        Assert.Equal(["codex"], codex.Command);
        Assert.Equal(["resume", "thread.2"], codex.Arguments);

        var fresh = Plan(test, Reminder(test, ReminderAction.New));
        Assert.Equal(["--session-id", NewId], fresh.Arguments);
        Assert.Equal(NewId, fresh.NewSessionID);
        Assert.True(Guid.TryParse(LaunchPlanner.NewSessionID(Reminder(test, ReminderAction.New)), out _));
        var freshCodex = Reminder(test, ReminderAction.New, AgentKind.Codex);
        var plan = Plan(test, freshCodex, new() { ClaudeCommand = "cc" });
        Assert.Empty(plan.Arguments);
        Assert.Equal(["codex"], plan.Command);
        Assert.Null(plan.NewSessionID);
        Assert.Null(LaunchPlanner.NewSessionID(freshCodex));
        Assert.Equal(["cc", "--model", "a b"], Plan(test, Reminder(test), new() { ClaudeCommand = " cc --model \"a b\" " }).Command);
        Assert.Equal(LaunchError.NothingToLaunch(), Assert.Throws<LaunchError>(() => Plan(test, Reminder(test, ReminderAction.Remind))));
    }

    [Fact]
    public void ScriptAndLaunchLines()
    {
        var r = Reminder(test);
        var settings = new LaunchSettings { Launcher = Launcher.Custom, CustomCommand = "runner --title {title} --cwd {cwd} -e {script} {prompt_file} {unknown}" };
        var plan = Plan(test, r, settings);
        Assert.Equal(["runner", "--title", PromptTemplate.Clean("Agent Reminders: " + Hostile, 200), "--cwd", r.Cwd!,
            "-e", AgentRun.Program, "agent-run", plan.RunID, plan.PromptPath, "{unknown}"], plan.CustomLine);
        Assert.Contains(Hostile, plan.PromptText);
        Assert.DoesNotContain("What to do", string.Join(' ', plan.CustomLine));
        Assert.Equal(plan.PromptText.TrimEnd('\n'), plan.Line(plan.PromptText)[^1]);
        foreach (var bad in new[] { "", "  ", "open Foo {cwd}" })
            Assert.Equal(LaunchError.EmptyCustomCommand(), Assert.Throws<LaunchError>(() => Plan(test, r, settings with { CustomCommand = bad })));
        Assert.Equal(LaunchError.NotInstalled("PowerShell"), Assert.Throws<LaunchError>(() => Plan(test, r, installed: _ => false)));
    }

    [Fact]
    public void VSCode()
    {
        var r = Reminder(test);
        var settings = new LaunchSettings { Launcher = Launcher.Vscode };
        var plan = Plan(test, r, settings);
        var link = LaunchPlanner.VscodeLink(plan.SessionID, plan.PromptText, plan.PromptPath);
        Assert.StartsWith($"vscode://anthropic.claude-code/open?session={Session}&prompt=This%20is%20", link);
        Assert.EndsWith(plan.PromptText, Uri.UnescapeDataString(link.Split("&prompt=")[1]));
        Assert.DoesNotContain("'", link);
        Assert.DoesNotContain("`", link);
        foreach (var text in new[] { new string('x', 20_000), string.Concat(Enumerable.Repeat("😀א%&\n", 10_000)) })
        {
            var longLink = LaunchPlanner.VscodeLink(plan.SessionID, text, plan.PromptPath);
            Assert.True(longLink.Length < LaunchPlanner.VscodeLinkMax);
            var decoded = Uri.UnescapeDataString(longLink.Split("&prompt=")[1]);
            Assert.True(Text.Count(decoded) <= LaunchPlanner.VscodePromptMax);
            Assert.EndsWith($"[Cut here. The whole reminder is in {plan.PromptPath}]", decoded);
        }
        var fresh = Plan(test, r with { Action = ReminderAction.New }, settings);
        Assert.Null(fresh.NewSessionID);
        Assert.DoesNotContain("session=", LaunchPlanner.VscodeLink(fresh.SessionID, fresh.PromptText, fresh.PromptPath));
        Assert.Equal(LaunchError.ClaudeOnly("VS Code"), Assert.Throws<LaunchError>(() => Plan(test, r with { Agent = AgentKind.Codex }, settings)));
    }

    [Theory]
    [InlineData("cmd.exe /c {script} {cwd}")]
    [InlineData("pwsh.exe -Command {script} {cwd}")]
    [InlineData("conhost.exe \"cmd.exe /k {script} {cwd}\"")]
    public void ShellsRefuseUnsafeFolderAndReduceTitle(string template)
    {
        var cwd = test.Folder("workspace & א");
        Assert.Equal(LaunchError.UnsafeFolder(cwd), Assert.Throws<LaunchError>(() =>
            LaunchPlanner.Custom(template, NewId, cwd, Hostile, test["prompt.md"], null, test["agent-reminders.exe"])));
        var safe = test.Folder("workspace safe א");
        var line = LaunchPlanner.Custom(template.Replace("{cwd}", "{title}", StringComparison.Ordinal), NewId, safe,
            PromptTemplate.Clean(Hostile, 200), test["prompt.md"], null, test["agent-reminders.exe"]);
        var argument = string.Join(' ', line);
        Assert.Contains("-lead   calc PATH COMSPEC example example quoted שלום", argument);
        foreach (var literal in new[] { " & calc", "$(", "%COMSPEC%", ";", "`", "\n" }) Assert.DoesNotContain(literal, argument);
    }

    [Fact]
    public void LineIsMeasuredAfterQuoting()
    {
        var r = Reminder(test) with { Prompt = string.Concat(Enumerable.Repeat("\\\"", 16 * 1024)) };
        var plan = Plan(test, r);
        Assert.Contains(r.Prompt, plan.PromptText);
        Assert.Equal($"Agent Reminders: a reminder you set is due. Read {plan.PromptPath} and act on it.", plan.Line(plan.PromptText)[^1]);
        var oversized = new LaunchSettings { ClaudeCommand = "claude " + new string('x', LaunchPlanner.MaxLine) };
        Assert.Equal(LaunchError.Kinds.TooLong, Assert.Throws<LaunchError>(() => Plan(test, r, oversized)).Kind);
    }

    [Fact]
    public void FolderAndSessionChecks()
    {
        var r = Reminder(test);
        Assert.Equal(LaunchError.FolderGone(test["gone"]), Assert.Throws<LaunchError>(() => Plan(test, r with { Cwd = test["gone"] })));
        Assert.True(Assert.Throws<LaunchError>(() => Plan(test, r with { Cwd = Path.Combine(r.Cwd!, "..", "other") })).OffersNewSession);
        Assert.Equal(r.Cwd, Plan(test, r with { Cwd = "~/workspace & א" }).Cwd);
        foreach (var agent in new[] { AgentKind.Claude, AgentKind.Codex })
        foreach (var id in new[] { "a b", "--some-option", "-x", ".x", "_x", new string('a', 129) })
        {
            Assert.Equal(LaunchError.BadSessionID(), Assert.Throws<LaunchError>(() => Plan(test, r with { SessionID = id, Agent = agent })));
            Assert.False(LaunchPlanner.IsValidSessionID(id));
        }
        Assert.True(LaunchPlanner.IsValidSessionID("0f3c2a1e-x.y_z"));
        Assert.Equal(LaunchError.BadSessionID(), Assert.Throws<LaunchError>(() =>
            LaunchPlanner.Plan(r with { Action = ReminderAction.New }, new(), NewId, test["runs"], test.Path, "not-a-uuid", Now)));
    }

    [Fact]
    public void PreflightNeedsTheClaudeTranscriptAndRecordedConfig()
    {
        var r = Reminder(test);
        LaunchPlanner.Preflight(r, test.Env());
        test.Write("", ".claude", "projects", "a", "unrelated.jsonl");
        Assert.Equal(LaunchError.SessionGone(Session), Assert.Throws<LaunchError>(() => LaunchPlanner.Preflight(r, test.Env())));
        test.Write("", ".claude", "projects", "a", Session + ".jsonl");
        LaunchPlanner.Preflight(r, test.Env());
        LaunchPlanner.Preflight(r with { Agent = AgentKind.Codex }, test.Env());
        var config = test["config & א"];
        r = r with { ConfigDir = config };
        Assert.Equal(LaunchError.SessionGone(Session), Assert.Throws<LaunchError>(() => LaunchPlanner.Preflight(r, test.Env())));
        test.Write("", "config & א", "projects", "a", Session + ".jsonl");
        LaunchPlanner.Preflight(r, test.Env());
        Assert.Equal(config, Plan(test, r).ConfigDir);
        Assert.DoesNotContain("CLAUDE_CONFIG_DIR", Plan(test, r).LaunchLine);
        Assert.Null(Plan(test, r with { Agent = AgentKind.Codex }).ConfigDir);
        Assert.Null(LaunchPlanner.ConfigDir("~/workspace & א/../config & א", test.Path));
        Assert.Null(LaunchPlanner.ConfigDir("relative/dir", test.Path));
    }

    [Fact]
    public void EnvironmentDropsAgentSessionVariablesAndCredentialsWithoutCase()
    {
        var env = new Dictionary<string, string>
        {
            ["PATH"] = "bin", ["HOME"] = "home", ["claude_code_session_id"] = "x", ["CLAUDECODE"] = "1",
            ["sessionhopper_profile"] = "p", ["CODEX_HOME"] = "c", ["agentctl_name"] = "n", ["GHOSTEX_SESSION_ID"] = "g",
            ["AGENT_REMINDERS_STORE"] = "s", ["zmx_session"] = "z", ["CMUX_SOCKET"] = "c", ["ai_agent"] = "a",
            ["GITHUB_TOKEN"] = "t", ["NPM_CONFIG_USERCONFIG"] = "u", ["GH_TOKEN"] = "t", ["gh_enterprise_token"] = "t",
            ["ANTHROPIC_BASE_URL"] = "a", ["openai_api_key"] = "k", ["servicePaSsWoRd"] = "p", ["x_apiKey"] = "k",
            ["x_accesS_KEY"] = "z", ["aws_secret_key"] = "w", ["x_cRedential"] = "w", ["hf_token"] = "t",
        };
        Assert.Equal(["HOME", "PATH"], LaunchPlanner.LaunchEnvironment(env).Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void OpenWithoutShowingAndStoredSettings()
    {
        foreach (var launcher in Enum.GetValues<Launcher>())
        {
            var settings = new LaunchSettings { Launcher = launcher, CustomCommand = "runner {script}" };
            Assert.Equal(launcher == Launcher.Powershell ? OpenFocus.Keep : OpenFocus.Show, Plan(test, Reminder(test), settings, true).Focus);
            Assert.Equal(OpenFocus.Show, Plan(test, Reminder(test), settings).Focus);
        }
        Assert.Equal(OpenFocus.Show, new LaunchSettings { AutoFocus = OpenFocus.Show }.Focus(true));
        Assert.Equal(OpenFocus.Keep, new LaunchSettings { ClickFocus = OpenFocus.Keep }.Focus(false));
        Assert.Equal(new LaunchSettings(), new LaunchSettings((JsonObject)Json.Parse("""{"launcher":"warp","autoFocus":"odd"}""")!));
        Assert.Equal(new LaunchSettings { Launcher = Launcher.Custom, CustomCommand = "x {script}", ClaudeCommand = "cc", CodexCommand = "cx", CloseInstruction = "bye" },
            new LaunchSettings((JsonObject)Json.Parse("""{"launcher":"custom","customCommand":"x {script}","claudeCommand":"cc","codexCommand":"cx","closeInstruction":"bye"}""")!));
    }

    [Fact]
    public void PromptTextAndClose()
    {
        var r = Reminder(test);
        var expected = $"""
            This is a reminder from Agent Reminders (a reminder app on this PC). You (this session) set it on 15 Jan 2027, 08:00
            for 15 Jan 2027, 09:00. It is now 15 Jan 2027, 09:00.

            Reminder: {r.Title}
            Deploy 42
            second line

            What to do:
            {r.Prompt}

            First, as soon as you read this, run `agent-reminders seen aaaa0001 --note "<a few words on what you will do>"`: the user sees that you have it. When the work is finished, run `agent-reminders done aaaa0001 --note "<one line on the result>"`.

            If this cannot be finished now, set a new reminder with `agent-reminders add` (see `agent-reminders setup guide`) instead of waiting, then run `agent-reminders done aaaa0001`.

            """;
        Assert.Equal(expected, Plan(test, r).PromptText);
        Assert.Contains("Agent session 5e6f7a8b… set it on", Plan(test, r with { CreatedBy = "5e6f7a8b-long" }).PromptText);
        Assert.Contains("The user set it on", Plan(test, r with { CreatedBy = "user" }).PromptText);
        Assert.Contains("An agent (cli) set it on", Plan(test, r with { CreatedBy = "cli" }).PromptText);
        Assert.Contains("It started by itself (set to run automatically): the user did not click it.", Plan(test, r, automatic: true).PromptText);
        Assert.DoesNotContain("When you have finished", expected);
        Assert.EndsWith(LaunchPlanner.BuiltInClose(Launcher.Powershell) + "\n", Plan(test, r with { CloseWhenDone = true }).PromptText);
        Assert.EndsWith("\n\nWhen done, stop.\n", Plan(test, r with { CloseWhenDone = true }, new() { CloseInstruction = " When done, stop. " }).PromptText);
    }

    [Fact]
    public void FallbackAfterAFailedLaunch()
    {
        var r = Reminder(test);
        var gone = LaunchPlanner.Fallback(r, LaunchError.SessionGone(Session), test.Path)!.Value;
        Assert.Equal(ReminderAction.New, gone.Reminder.Action);
        Assert.Equal(r.Cwd, gone.Reminder.Cwd);
        Assert.Equal(r.Prompt, gone.Reminder.Prompt);
        Assert.Contains(Session, gone.Unavailable);
        Assert.Contains("--session-id", Plan(test, gone.Reminder).Arguments);
        var moved = LaunchPlanner.Fallback(r, LaunchError.FolderGone(test["gone"]), test.Path)!.Value;
        Assert.Equal(test.Path, moved.Reminder.Cwd);
        Assert.Contains(test["gone"], moved.Unavailable);
        Assert.Equal(test.Path, Plan(test, moved.Reminder).Cwd);
        Assert.Contains($"09:00.\n\n{moved.Unavailable}\n\nReminder:",
            LaunchPlanner.PromptText(moved.Reminder, new(), Now, moved.Unavailable, timeZone: TimeZoneInfo.Utc));
        Assert.Null(LaunchPlanner.Fallback(r, LaunchError.NotInstalled("PowerShell"), test.Path));
        Assert.Null(LaunchPlanner.Fallback(r, LaunchError.EmptyCustomCommand(), test.Path));
    }

    [Fact(Skip = "Windows path rules", SkipUnless = nameof(IsWindows), SkipType = typeof(LaunchPlannerTests))]
    public void WindowsPathFormsAndJunction()
    {
        var r = Reminder(test);
        var cwd = r.Cwd!;
        Assert.Equal(cwd, Plan(test, r with { Cwd = cwd + "\\" }).Cwd);
        Assert.True(Paths.Same(cwd, Plan(test, r with { Cwd = cwd.ToUpperInvariant() }).Cwd));
        Assert.True(Paths.Same(cwd, Plan(test, r with { Cwd = "/" + cwd[0] + cwd[2..].Replace('\\', '/') }).Cwd));
        Assert.True(Paths.IsAbsolute(@"\\host.invalid\share\folder & א"));
        Assert.True(Paths.Same(@"\\HOST.INVALID\share\folder & א\", @"\\host.invalid\share\folder & א"));
        Assert.False(Paths.IsAbsolute("C:folder"));

        var alias = test["junction & א"];
        var program = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var info = new ProcessStartInfo(program)
        {
            // mklink is a cmd built-in. Its quoted paths are both under the fixture folder.
            Arguments = $"/d /v:off /c mklink /J \"{alias}\" \"{cwd}\"", UseShellExecute = false, CreateNoWindow = true,
        };
        using var child = Process.Start(info)!;
        Assert.True(child.WaitForExit(5000));
        Assert.Equal(0, child.ExitCode);
        Assert.Equal(alias, Plan(test, r with { Cwd = alias }).Cwd);
        Assert.True(Paths.Same(cwd, AppHome.Resolved(alias)));
    }

    public static bool IsWindows => OperatingSystem.IsWindows();
    public void Dispose() => test.Dispose();
}
