using System.Text.RegularExpressions;
using static AgentReminders.ReminderTestSupport;
using static AgentReminders.TestSupport;

namespace AgentReminders.Tests;

/// <summary>The command line on the real launch and setup code: what `show --plan` says, and that the guide names only what exists.</summary>
public sealed partial class HostLaunchTests : IDisposable
{
    private readonly TestFolder test = new();
    public void Dispose() => test.Dispose();

    private (string Output, string Error, int Status) Run(ReminderStore store, string[] args, LaunchSettings? settings = null, string stdin = "") =>
        CLI.Run(args, store, Env, T0, settings: () => settings ?? new(), stdin: () => System.Text.Encoding.UTF8.GetBytes(stdin),
            launch: CLI.HostLaunch(Env), currentDirectory: test.Folder("work"), calendar: TimeZoneInfo.Utc);

    private Dictionary<string, string> Env
    {
        get
        {
            var env = test.Env(("CLAUDE_CODE_SESSION_ID", SessionA));
            return env.ToDictionary(x => x.Key, x => x.Value);
        }
    }

    private static ReminderStore With(Reminder r)
    {
        var store = new ReminderStore(null);
        store.Mutate(file => file.Reminders = [r]);
        return store;
    }

    [Fact]
    public void PlanOfASessionNamesTheRealProgramAndArguments()
    {
        var r = Sample(due: T0, action: ReminderAction.Resume, cwd: test.Folder("work"), title: "A \" & calc title");
        var answer = Run(With(r), ["show", r.Id, "--plan", "--json"]);
        Assert.Equal(0, answer.Status);
        var plan = Json.Object(Json.Parse(answer.Output));
        Assert.Equal($"claude --resume {SessionA} <prompt>", Json.Text(plan["command"]));
        Assert.EndsWith($" agent-run {r.Id}-{(long)T0.Unix()}", Json.Text(plan["launch_line"]));
        Assert.DoesNotContain("calc", Json.Text(plan["launch_line"]));
        Assert.Contains("calc title", Json.Text(plan["prompt"]));
        Assert.Equal("powershell", Json.Text(plan["launcher"]));
        Assert.Null(plan["new_session_id"]);
    }

    [Fact]
    public void PlanOfACommandShowsItInClear()
    {
        var r = Sample(due: T0, action: ReminderAction.Command, cwd: test.Folder("work")) with { Command = "echo שלום \"x\"" };
        var answer = Run(With(r), ["show", r.Id, "--plan", "--json"]);
        Assert.Equal(0, answer.Status);
        var plan = Json.Object(Json.Parse(answer.Output));
        Assert.Equal("echo שלום \"x\"", Json.Text(plan["command"]));
        var shell = Json.Texts(plan["shell"]).ToArray();
        if (OperatingSystem.IsWindows())
        {
            Assert.True(Path.IsPathFullyQualified(shell[0]));
            Assert.Equal(["-NoLogo", "-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand"], shell[1..]);
        }
        else Assert.Equal(["/bin/sh", "-c"], shell);
    }

    [Fact]
    public void PlanWithACustomLine()
    {
        var r = Sample(due: T0, action: ReminderAction.New, cwd: test.Folder("work"));
        var program = test.Write("", "tool.exe");
        var answer = Run(With(r), ["show", r.Id, "--plan", "--json"],
            new() { Launcher = Launcher.Custom, CustomCommand = $"\"{program}\" --here {{script}}" });
        Assert.Equal("", answer.Error);
        Assert.Contains(" --here ", Json.Text(Json.Parse(answer.Output).At("launch_line")));
        Assert.True(Guid.TryParse(Json.Text(Json.Parse(answer.Output).At("new_session_id")), out _));
    }

    [Fact]
    public void EveryCommandInTheGuideExists()
    {
        var used = new HashSet<string>();
        foreach (Match m in Commands().Matches(AgentSetup.Guide))
        {
            var command = m.Groups[1].Value;
            Assert.True(CLI.Help.Contains($"  {command} ", StringComparison.Ordinal) || command is "--help" or "setup", $"unknown command {command}");
            used.Add(command);
            foreach (var option in m.Groups[2].Value.Split(' ').Where(x => x.StartsWith("--", StringComparison.Ordinal)))
                Assert.True(CLI.Help.Contains(option, StringComparison.Ordinal), $"agent-reminders {command}: no option {option}");
        }
        Assert.Superset(new HashSet<string> { "add", "list", "show", "snooze", "edit", "done", "dismiss" }, used);
    }

    [Fact]
    public void TheGuidesExampleRunsAsWritten()
    {
        var project = test.Folder("work");
        test.Write(Json.Write(Json.Object(("cwd", project)), JsonStyle.Line) + "\n", ".claude", "projects", "sample", SessionA + ".jsonl");
        string[] example = ["add", "--title", "Check the deploy soak", "--in", "3d", "--resume-self", "--session-name", "deploy-soak",
            "--subject", "Shipping the deploy and watching its soak", "--close-when-done", "--json", "--prompt-file", "-"];
        Assert.Contains(string.Join(' ', example.Select(x => x.Contains(' ') ? $"\"{x}\"" : x)), AgentSetup.Guide);
        var store = new ReminderStore(null);
        var added = Run(store, example, stdin: "Check it.\n");
        Assert.Equal("", added.Error);
        var id = Assert.Single(store.Load().Reminders).Id;
        foreach (var args in new string[][] { ["list", "--session", "self", "--json"], ["show", id, "--json"], ["edit", id, "--in", "2d", "--json"], ["done", id, "--json"] })
            Assert.Equal((0, ""), (Run(store, args).Status, Run(new ReminderStore(null), ["list"]).Error));
        Assert.Equal(ReminderStatus.Done, Assert.Single(store.Load().Reminders).Status);
    }

    [GeneratedRegex("agent-reminders ([a-z-]+)([^`\n#<]*)")]
    private static partial Regex Commands();
}
