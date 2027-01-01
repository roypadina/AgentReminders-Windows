using System.Text;
using static AgentReminders.TestSupport;

namespace AgentReminders;

public sealed partial class CLITests
{
    private static readonly LaunchSettings Allowed = new() { AllowAutomaticRuns = true };

    [Fact]
    public void RunAddsACommandReminderInThisFolder()
    {
        const string command = "Copy-Item ~/Notes/* ~/Backups/";
        var result = Run("add", "--title", "Back up", "--in", "1h", "--run", command, "--json");
        Assert.Equal(0, result.Status);
        var json = Object(result.Output);
        Assert.Equal("command", Get(json, "action"));
        Assert.Equal(other, Get(json, "cwd"));
        Assert.False(Flag(json, "auto"));
        Assert.Null(json["command"]);
        var id = Get(json, "id");
        Assert.Equal(command, Get(Object(Run("show", id, "--json").Output), "command"));
        Assert.Contains("action: run a command in " + Path.Combine("~", "Code", "other") + "\n", Run("show", id).Output);
        Assert.EndsWith("command:\n" + command, Run("show", id).Output);
    }

    [Fact]
    public void RunConflictsAndLimits()
    {
        string[] prefix = ["add", "--title", "x", "--in", "1h"];
        string Error(params string[] args) => Run([.. prefix, .. args]).Error;
        Assert.Contains("use only one of --resume, --run", Error("--run", "true", "--resume", SessionA));
        Assert.Contains("use only one of --run, --run-file", Error("--run", "true", "--run-file", "/x"));
        Assert.Contains("use only one of --new-session, --run", Error("--run", "true", "--new-session"));
        Assert.Contains("--prompt needs --resume-self, --resume or --new-session", Error("--run", "true", "--prompt", "p"));
        Assert.Contains("--close-when-done is for a session", Error("--run", "true", "--close-when-done"));
        Assert.Contains("the command is empty", Error("--run", " "));
        Assert.Contains("the command contains a nul character", Error("--run", "a\0b"));
        Assert.Contains("the command is longer than 8 KB", Error("--run", new string('x', 8 * 1024 + 1)));
        Assert.Equal(0, Run([.. prefix, "--run", new string('x', 8 * 1024)]).Status);
        var big = home.Write(new string('A', 100_000), "big.ps1");
        Assert.Contains("the command is longer than 8 KB", Error("--run-file", big));
        stdin = Encoding.UTF8.GetBytes("make backup\n");
        Assert.Equal(0, Run([.. prefix, "--run-file", "-"]).Status);
        Assert.Equal("make backup\n", store.Load().Reminders.Last().Command);
    }

    [Fact]
    public void AutoNeedsAnActionAndWarnsWhileTheSwitchIsOff()
    {
        Assert.Contains("--auto needs an action", Run("add", "--title", "x", "--in", "1h", "--auto").Error);
        appRunning = true;
        var off = Object(Run("add", "--title", "x", "--in", "1h", "--run", "true", "--auto", "--json").Output);
        Assert.True(Flag(off, "auto"));
        Assert.Equal(CLI.AutomaticOffWarning, Get(off, "warning"));
        Assert.EndsWith("\n" + CLI.AutomaticOffWarning, Run("add", "--title", "x", "--in", "1h", "--run", "true", "--auto").Output);
        var on = Object(Run(["add", "--title", "x", "--in", "1h", "--run", "true", "--auto", "--json"], Allowed).Output);
        Assert.Null(on["warning"]);
        var id = Get(on, "id");
        Assert.Contains("[automatic] x", Run("list").Output);
        Assert.Equal(0, Run("edit", id, "--no-auto").Status);
        Assert.False(store.Load().Reminders.Single(r => r.Id == id).Auto);
        Assert.Contains("use --auto or --no-auto, not both", Run("edit", id, "--auto", "--no-auto").Error);
        Assert.EndsWith(CLI.AutomaticOffWarning, Run("edit", id, "--auto").Output);
        Assert.Equal(0, Run("edit", id, "--remind-only").Status);
        Assert.False(store.Load().Reminders.Single(r => r.Id == id).Auto);
    }

    [Fact]
    public void IfLateRules()
    {
        var result = Run("add", "--title", "x", "--in", "1h", "--new-session", "--prompt", "Go", "--json",
            "--if-late", "5d", "expire", "--if-late", "1h", "remind", "--if-late", "1d", "prompt=The window passed; report instead");
        Assert.Equal(0, result.Status);
        var json = Object(result.Output);
        var rules = Json.Array(json["late_rules"]);
        Assert.Equal(new[] { "1h", "1d", "5d" }, rules.Select(r => Json.Text(r.At("after"))));
        Assert.Equal(new[] { "remind", "prompt=The window passed; report instead", "expire" }, rules.Select(r => Json.Text(r.At("then"))));
        Assert.Null(json["late_rule_now"]);
        var id = Get(json, "id");
        Assert.Contains("if late 1d: prompt=The window passed; report instead", Run("show", id).Output);
        Assert.Equal(0, Run("edit", id, "--if-late", "1h", "run", "--if-late", "2h", "remind").Status);
        Assert.Equal(new[] { "run", "remind", "prompt=The window passed; report instead", "expire" }, store.Load().Reminders[0].LateRules.Select(r => r.ThenText));
        Assert.Equal(0, Run("edit", id, "--clear-late-rules", "--if-late", "3d", "expire").Status);
        Assert.Equal(new LateRule(3 * 86_400, LateRule.Kind.Expire), Assert.Single(store.Load().Reminders[0].LateRules));
        var late = Run(["show", id, "--json"], new(), T0.Plus(4 * 86_400));
        Assert.Equal(0, late.Status);
        Assert.Equal("expire", Json.Text(Object(late.Output)["late_rule_now"].At("then")));
    }

    [Fact]
    public void IfLateErrors()
    {
        string Error(params string[] args) => Run(["add", "--title", "x", "--in", "1h", "--run", "true", .. args]).Error;
        Assert.Contains("takes run, remind, expire, prompt=<text> or command=<text>", Error("--if-late", "1h", "later"));
        Assert.Contains("--if-late takes a duration", Error("--if-late", "soon", "remind"));
        Assert.Contains("--if-late needs a duration and what to do", Error("--if-late", "1h"));
        Assert.Contains("two --if-late rules have the same duration", Error("--if-late", "1h", "remind", "--if-late", "60m", "expire"));
        Assert.Contains("gives a prompt, which needs a session", Error("--if-late", "1h", "prompt=Go"));
        Assert.Contains("the command is empty", Error("--if-late", "1h", "command="));
        var many = Enumerable.Range(1, 11).SelectMany(n => new[] { "--if-late", $"{n}h", "remind" });
        Assert.Contains("At most 10 late rules", Run(["add", "--title", "x", "--in", "1h", .. many]).Error);
        Assert.Equal(0, Run("add", "--title", "x", "--in", "1h", "--if-late", "1d", "command=echo late").Status);
        Assert.Equal(other, store.Load().Reminders.Last().Cwd);
    }

    [Fact]
    public void ExpiredIsListed()
    {
        var expired = Row("aaaa0001").Closed(ReminderStatus.Expired, "rule", T0);
        store.Mutate(file => file.Reminders = [expired, Row("aaaa0002")]);
        var rows = Json.Array(Json.Parse(Run("list", "--state", "expired", "--json").Output));
        Assert.Equal("aaaa0001", Json.Text(Assert.Single(rows).At("id")));
        Assert.DoesNotContain("aaaa0001", Run("list").Output);
        Assert.Equal(0, Run("reopen", "aaaa0001").Status);
    }

    [Fact]
    public void ShowPlanForACommand()
    {
        var r = Row("abcd3333", -7200, ReminderAction.Resume) with
        {
            Auto = true, LateRules = [new LateRule(3600, LateRule.Kind.Command, "echo late")],
        };
        store.Mutate(file => file.Reminders = [r]);
        var plan = Run("show", "abcd3333", "--plan");
        Assert.Equal(0, plan.Status);
        Assert.StartsWith("Run plan for abcd3333 (nothing was run):", plan.Output);
        Assert.Contains("automatic: yes, by itself when due (automatic runs are off in the app: a panel instead)", plan.Output);
        Assert.Contains("late rule: 1h command=echo late", plan.Output);
        Assert.EndsWith("Command:\necho late", plan.Output);
        var json = Object(Run(["show", "abcd3333", "--plan", "--json"], Allowed).Output);
        Assert.Equal(new[] { "command", "echo late", app }, new[] { Get(json, "action"), Get(json, "command"), Get(json, "cwd") });
        Assert.True(Flag(json, "automatic_runs_allowed"));
        Assert.Equal(CLIFakeLaunch.Shell, Json.Texts(json["shell"]).ToArray());
    }
}
