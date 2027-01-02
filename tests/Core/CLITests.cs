using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using static AgentReminders.TestSupport;

namespace AgentReminders;

// The Windows CLI has its own executable. Swift's AppKit invocation flags and Ghostex session reuse do not apply.
public sealed partial class CLITests : IDisposable
{
    private const string SessionA = "example-session-001", SessionB = "example-session-002";
    private readonly TestFolder home = new();
    private readonly CLIFakeLaunch launch = new();
    private ReminderStore store = new(null);
    private readonly Dictionary<string, string> env;
    private readonly string app, other;
    private string[] named = [];
    private byte[] stdin = [];
    private bool appRunning;

    public CLITests()
    {
        app = home.Folder("Code", "app");
        other = home.Folder("Code", "other");
        env = home.Env(("PWD", other));
    }

    public void Dispose() => home.Dispose();

    private (string Output, string Error, int Status) Run(params string[] args) =>
        Run(args.FirstOrDefault() == "add" ? [.. args, .. named] : args, new());

    private (string Output, string Error, int Status) Run(string[] args, LaunchSettings settings, DateTimeOffset? now = null) =>
        CLI.Run(args, store, env, now ?? T0, () => appRunning, settings: () => settings, version: "0.1.0",
            stdin: () => stdin, launch: launch, currentDirectory: other, calendar: TimeZoneInfo.Utc, culture: CultureInfo.GetCultureInfo("en-US"));

    private static JsonObject Object(string output) => Json.Object(Json.Parse(output));
    private static string Get(JsonObject o, string key) => o.Need(key, Json.Text);
    private static bool Flag(JsonObject o, string key) => o.Need(key, Json.Flag);

    private string Add(params string[] extra)
    {
        var added = Run(["add", "--title", "Check the soak", "--in", "1h", "--json", .. extra], new());
        Assert.Equal(0, added.Status);
        return Get(Object(added.Output), "id");
    }

    private void InSession(string id = SessionA)
    {
        env["CLAUDE_CODE_SESSION_ID"] = id;
        named = ["--session-name", "deploy-check", "--subject", "Watching the staging deploy"];
    }

    private string Transcript(string id = SessionA, string config = ".claude", bool summary = false)
    {
        var line = Json.Write(Json.Object(("type", "user"), ("cwd", app), ("sessionId", id)), JsonStyle.Line);
        return home.Write((summary ? "{\"type\":\"summary\"}\n" : "") + line + "\n", config, "projects", "example", id + ".jsonl");
    }

    private Reminder Row(string id, double due = 3600, ReminderAction action = ReminderAction.Remind) =>
        new(id, "Check the soak", T0.Plus(due), T0, "cli")
        {
            Action = action, Cwd = action == ReminderAction.Remind ? null : app,
            Prompt = action == ReminderAction.Remind ? "" : "Look at the dashboard.",
            SessionID = action == ReminderAction.Resume ? SessionA : null,
        };

    [Theory]
    [InlineData("readable")]
    [InlineData("blocked")]
    [InlineData("invalid JSON")]
    public void SavedChangesUseOneSettingsReadBeforeMutation(string state)
    {
        var reads = 0;
        var settingsPath = state switch
        {
            "blocked" => home.Folder("settings.json"),
            "invalid JSON" => home.Write("broken", "settings.json"),
            _ => home.Write("""{"ntfyTopic":"sample"}""", "settings.json"),
        };
        void Check(string[] args, string? before, string? after, string? id = null)
        {
            var calls = reads;
            var result = CLI.Run(args, store, env, T0, settings: () =>
            {
                reads++;
                Assert.Equal(before, store.Load().Reminders.SingleOrDefault()?.Title);
                return LaunchSettings.CliSnapshot(settingsPath);
            }, currentDirectory: other);
            Assert.Equal(0, result.Status);
            Assert.Empty(result.Error);
            var item = Object(result.Output);
            Assert.Equal(calls + 1, reads);
            Assert.NotEmpty(Get(item, "id"));
            if (id is not null) Assert.Equal(id, Get(item, "id"));
            Assert.Equal(after, store.Load().Reminders.SingleOrDefault()?.Title);
            if (state != "readable") Assert.False(item.ContainsKey("sends_to_phone"));
            else Assert.True(Flag(item, "sends_to_phone"));
        }

        Check(["add", "--title", "Added", "--in", "1h", "--push", "on", "--json"], null, "Added");
        var id = Assert.Single(store.Load().Reminders).Id;
        Check(["edit", id, "--title", "Edited", "--json"], "Added", "Edited", id);
        Check(["rm", id, "--json"], "Edited", null, id);
    }

    [Fact]
    public void EditReadsPromptBeforeLockAndRechecksTheReminder()
    {
        var path = home.Write("", "reminders.json");
        store = new(path, lockWait: TimeSpan.Zero);
        var id = Add("--new-session", "--prompt", "old");
        var result = CLI.Run(["edit", id, "--prompt-file", "-"], store, env, T0, stdin: () =>
        {
            using var held = Files.TryLock(home["reminders.lock"], TimeSpan.Zero);
            Assert.NotNull(held);
            Files.Write(path, ReminderStore.Encode(new()));
            return Encoding.UTF8.GetBytes("new");
        }, currentDirectory: other);

        Assert.Equal(1, result.Status);
        Assert.Contains(id, result.Error);
        Assert.Empty(store.Load().Reminders);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommandInputNormalizesCrLfAndRefusesLoneCarriageReturns(bool fromFile)
    {
        (string Output, string Error, int Status) AddCommand(string text)
        {
            var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text)).ToArray();
            var path = fromFile ? home.Write(bytes, "command.txt") : text;
            return Run("add", "--title", "Sample", "--in", "1h", fromFile ? "--run-file" : "--run", path);
        }

        Assert.Equal(0, AddCommand("echo one\r\necho two\r\n").Status);
        Assert.Equal("echo one\necho two\n", Assert.Single(store.Load().Reminders).Command);
        Assert.Equal(2, AddCommand("echo one\recho two").Status);
        Assert.Single(store.Load().Reminders);
    }

    [Fact]
    public void CommandLengthAndLateRulesUseNormalizedLineEndings()
    {
        var command = "echo " + new string('a', Reminder.CommandMaxBytes - 7) + "\r\n\r\n";
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(command)).ToArray();
        var path = home.Write(bytes, "command.txt");
        Assert.Equal(0, Run("add", "--title", "Exact limit", "--in", "1h", "--run-file", path).Status);
        Assert.Equal(Reminder.CommandMaxBytes, Encoding.UTF8.GetByteCount(Assert.Single(store.Load().Reminders).Command));
        Assert.Equal(0, Run("add", "--title", "Late", "--in", "1h", "--if-late", "1h", "command=echo one\r\necho two").Status);
        Assert.Equal("echo one\necho two", Assert.Single(store.Load().Reminders.Single(r => r.Title == "Late").LateRules).Text);
        Assert.Equal(2, Run("add", "--title", "Late", "--in", "1h", "--if-late", "1h", "command=echo one\recho two").Status);
    }

    [Fact]
    public void HelpOnlyAsTheCommandOrRightAfterIt()
    {
        Assert.Equal(CLI.Help, Run("help").Output);
        Assert.Equal(CLI.Help, Run("-h").Output);
        Assert.Equal(CLI.Help, Run("list", "-h").Output);
        Assert.Equal("--help", Get(Object(Run("add", "--title", "--help", "--in", "1h", "--json").Output), "title"));
        Assert.Equal(2, Run("list", "--state", "all", "--help").Status);
    }

    [Fact]
    public void EmptyInlineValueDoesNotTakeTheNextArgument()
    {
        Assert.Equal(2, Run("add", "--title=", "--in", "1h").Status);
        Assert.Equal(2, Run("list", "--json=").Status);
        Assert.Empty(store.Load().Reminders);
        Assert.Null(Object(Run("add", "--title=x", "--in=1h", "--notes=", "--json").Output)["notes"]);
    }

    [Fact]
    public void HelpVersionAndUsageErrors()
    {
        Assert.Equal(CLI.Help, Run("--help").Output);
        Assert.Equal(0, Run("add", "--help").Status);
        Assert.Contains("Made by Roy Padina", CLI.Help);
        Assert.Contains("ko-fi.com/roypadina", CLI.Help);
        Assert.Equal("0.1.0", Run("--version").Output);
        string[][] cases = [["frobnicate"], ["run", "aaaa"], ["add", "--title", "x"], ["add", "--in", "1h"],
            ["add", "--title", "x", "--in", "1h", "--at", "10:00"], ["add", "--title", "x", "--in", "1h", "--bogus"],
            ["add", "--title", "x", "--title", "y", "--in", "1h"], ["add", "--title", "x", "--in"],
            ["add", "--title", "\a\u200B", "--in", "1h"], ["list", "--state", "late"], ["show"], ["show", "a", "b"],
            ["setup"], ["setup", "install"], ["setup", "install", "--claude", "--codex"]];
        foreach (var args in cases)
        {
            var result = Run(args);
            Assert.Equal(2, result.Status);
            Assert.StartsWith("agent-reminders: ", result.Error);
            Assert.DoesNotContain('\n', result.Error);
        }
        Assert.Empty(store.Load().Reminders);
    }

    [Fact]
    public void AddRemindOnlyJSONShape()
    {
        var result = Run("add", "--title", "Check\nthe\u200B soak", "--in", "2d23h", "--notes", "first\nsecond", "--json");
        Assert.Equal(0, result.Status);
        var json = Object(result.Output);
        Assert.Equal("Check the soak", Get(json, "title"));
        Assert.Equal("upcoming", Get(json, "state"));
        Assert.Equal("2027-01-18T07:00:00Z", Get(json, "due_at"));
        Assert.Equal("2d 23h", Get(json, "fires_in"));
        Assert.Equal("remind", Get(json, "action"));
        Assert.Equal("cli", Get(json, "created_by"));
        Assert.Equal("first\nsecond", Get(json, "notes"));
        Assert.False(Flag(json, "close_when_done"));
        Assert.False(Flag(json, "app_running"));
        Assert.Equal(CLI.NotRunningWarning, Get(json, "warning"));
        Assert.Null(json["session"]);
        Assert.Matches("^[0-9a-f]{8}$", Get(json, "id"));
        var row = Assert.Single(store.Load().Reminders);
        Assert.Equal(T0, row.CreatedAt);
        Assert.Equal(T0.Plus(2 * 86400 + 23 * 3600), row.DueAt);
        Assert.Null(row.Cwd);
    }

    [Fact]
    public void AddPlainAndAppRunning()
    {
        appRunning = true;
        var plain = Run("add", "--title", "x", "--in", "90m").Output;
        Assert.StartsWith("Reminder ", plain);
        Assert.EndsWith("(in 1h 30m): remind you.", plain);
        appRunning = false;
        Assert.EndsWith("\n" + CLI.NotRunningWarning, Run("add", "--title", "x", "--in", "90m").Output);
        appRunning = true;
        var json = Run("add", "--title", "x", "--in", "90m", "--json").Output;
        Assert.DoesNotContain("warning", json);
        Assert.Contains("\"app_running\" : true", json);
    }

    [Fact]
    public void ResumeSelfUsesTheTranscriptsLaunchFolder()
    {
        string[] start = ["add", "--title", "x", "--in", "1h", "--resume-self", "--prompt", "Go"];
        Assert.Equal("agent-reminders: --resume-self works only inside Claude Code; pass --resume <session-id> (see agent-reminders --help)", Run(start).Error);
        env["CODEX_THREAD_ID"] = "example-thread-1";
        Assert.Contains("pass --resume example-thread-1 --agent codex", Run([.. start, "--session-name", "sample", "--subject", "Sample work"]).Error);
        env.Remove("CODEX_THREAD_ID");
        InSession();
        Assert.Equal(1, Run(start).Status);
        Transcript(summary: true);
        var result = Run([.. start, "--json"]);
        Assert.Equal(0, result.Status);
        var json = Object(result.Output);
        Assert.Equal(SessionA, Get(json, "session"));
        Assert.Equal(app, Get(json, "cwd"));
        Assert.Equal(SessionA, Get(json, "created_by"));
        Assert.Equal("resume", Get(json, "action"));
        Assert.Contains(": resume this session.", Run(start).Output);
        Assert.Equal(other, Get(Object(Run([.. start, "--cwd", "~/Code/other", "--json"]).Output), "cwd"));
        Assert.Equal(2, Run([.. start, "--agent", "codex"]).Status);
        env["CLAUDE_CODE_SESSION_ID"] = "";
        Assert.Equal(2, Run(start).Status);
    }

    [Fact]
    public void ByCannotPoseAsTheApp()
    {
        var json = Object(Run("add", "--title", "x", "--in", "1h", "--by", "user", "--json").Output);
        Assert.Equal("cli", Get(json, "created_by"));
        Assert.Equal("cli", Get(Object(Run("done", Get(json, "id"), "--by", "launch", "--json").Output), "closed_by"));
    }

    [Fact]
    public void ResumeRecordsANonDefaultConfigDir()
    {
        InSession();
        Transcript(config: "profile2");
        env["CLAUDE_CONFIG_DIR"] = home["profile2"];
        Assert.Equal(0, Run("add", "--title", "x", "--in", "1h", "--resume-self", "--prompt", "Go").Status);
        Assert.Equal(home["profile2"], store.Load().Reminders.Last().ConfigDir);
        Transcript(SessionB);
        string[] resume = ["add", "--title", "x", "--in", "1h", "--resume", SessionB, "--prompt", "Go"];
        Assert.Equal(0, Run(resume).Status);
        Assert.Null(store.Load().Reminders.Last().ConfigDir);
        env["CLAUDE_CONFIG_DIR"] = home[".claude"];
        Assert.Equal(0, Run(resume).Status);
        Assert.Null(store.Load().Reminders.Last().ConfigDir);
        Assert.Equal(0, Run("edit", store.Load().Reminders[0].Id, "--new-session").Status);
        Assert.Null(store.Load().Reminders[0].ConfigDir);
    }

    [Fact]
    public void ResumeOtherAndCodex()
    {
        Transcript(SessionB);
        var claude = Object(Run("add", "--title", "x", "--in", "1h", "--resume", SessionB, "--prompt", "Go", "--by", "planner", "--json").Output);
        Assert.Equal(new[] { SessionB, app, "planner" }, new[] { Get(claude, "session"), Get(claude, "cwd"), Get(claude, "created_by") });
        Assert.Equal(2, Run("add", "--title", "x", "--in", "1h", "--resume", "../etc", "--prompt", "Go").Status);
        Assert.Equal(1, Run("add", "--title", "x", "--in", "1h", "--resume", "no-such-session", "--prompt", "Go").Status);
        var codex = Object(Run("add", "--title", "x", "--in", "1h", "--resume", "thread.7", "--agent", "codex", "--prompt", "Go", "--json").Output);
        Assert.Equal(new[] { "codex", "thread.7", other }, new[] { Get(codex, "agent"), Get(codex, "session"), Get(codex, "cwd") });
    }

    [Fact]
    public void NewSession()
    {
        const string prompt = "Line one\n--not-an-option \"$(x)\"\n";
        stdin = Encoding.UTF8.GetBytes(prompt);
        var result = Run("add", "--title", "x", "--at", "2027-01-16", "--new-session", "--cwd", app, "--prompt-file", "-", "--close-when-done", "--json");
        Assert.Equal(0, result.Status);
        var json = Object(result.Output);
        Assert.Equal(new[] { "new", "claude", app }, new[] { Get(json, "action"), Get(json, "agent"), Get(json, "cwd") });
        Assert.True(Flag(json, "close_when_done"));
        Assert.Equal(prompt, store.Load().Reminders[0].Prompt);
        var file = home.Write("From a file", "prompt.md");
        Assert.Equal(0, Run("add", "--title", "x", "--in", "1h", "--new-session", "--prompt-file", file).Status);
        Assert.Equal("From a file", store.Load().Reminders.Last().Prompt);
        Assert.Equal(other, store.Load().Reminders.Last().Cwd);
        Assert.Contains("start a new Codex session in " + Path.Combine("~", "Code", "other"),
            Run("add", "--title", "x", "--in", "1h", "--new-session", "--agent", "codex", "--prompt", "Go").Output);
    }

    [Fact]
    public void AddValidation()
    {
        string[][] cases = [["--new-session"], ["--new-session", "--prompt", "  \n"], ["--resume-self", "--new-session", "--prompt", "x"],
            ["--new-session", "--prompt", "x", "--prompt-file", "-"], ["--prompt", "x"], ["--new-session", "--prompt", "x", "--cwd", home["absent"]],
            ["--new-session", "--prompt", "x", "--cwd", app + "/../other"], ["--new-session", "--prompt", "x", "--cwd", "Code/app"],
            ["--new-session", "--prompt", "x", "--agent", "gpt"], ["--new-session", "--prompt-file", home["absent", "file"]]];
        foreach (var args in cases) Assert.Equal(2, Run(["add", "--title", "x", "--in", "1h", .. args]).Status);
        Assert.Equal(2, Run("add", "--title", "x", "--at", "2027-01-15 07:00").Status);
        Assert.Equal(2, Run("add", "--title", "x", "--in", "400d").Status);
        Assert.Empty(store.Load().Reminders);
    }

    [Fact]
    public void PromptCapIs32KB()
    {
        stdin = Encoding.UTF8.GetBytes(new string('x', 32 * 1024));
        string[] args = ["add", "--title", "x", "--in", "1h", "--new-session", "--prompt-file", "-"];
        Assert.Equal(0, Run(args).Status);
        stdin = [.. stdin, (byte)'y'];
        var over = Run(args);
        Assert.Equal(2, over.Status);
        Assert.Contains("32 KB", over.Error);
    }

    [Fact]
    public void AtMost500Scheduled()
    {
        store.Mutate(file => file.Reminders = Enumerable.Range(0, 500).Select(i => Row(i.ToString("x8")) with
            { Status = i == 0 ? ReminderStatus.Done : ReminderStatus.Scheduled }).ToValueList());
        Assert.Equal(0, Run("add", "--title", "x", "--in", "1h").Status);
        Assert.Equal(1, Run("add", "--title", "x", "--in", "1h").Status);
        Assert.Equal(501, store.Load().Reminders.Count);
    }

    [Fact]
    public void ListFiltersAndOrder()
    {
        store.Mutate(file => file.Reminders =
        [
            Row("aaaa0001", 7200) with { CreatedBy = SessionA }, Row("aaaa0002", -60) with { CreatedBy = SessionA },
            Row("aaaa0003", 600, ReminderAction.New) with { Agent = AgentKind.Codex, CreatedBy = SessionB },
            Row("aaaa0004", -600) with { SnoozedUntil = T0.Plus(300), CreatedBy = SessionA },
            Row("aaaa0005").Closed(ReminderStatus.Done, "user", T0),
        ]);
        string[] Ids(params string[] args)
        {
            var result = Run(["list", "--json", .. args]);
            Assert.Equal(0, result.Status);
            return Json.Array(Json.Parse(result.Output)).Select(row => Json.Text(row.At("id"))).ToArray();
        }
        Assert.Equal(new[] { "aaaa0002", "aaaa0004", "aaaa0003", "aaaa0001" }, Ids());
        Assert.Equal("aaaa0005", Ids("--state", "all").Last());
        Assert.Equal("aaaa0002", Assert.Single(Ids("--state", "due")));
        Assert.Equal("aaaa0004", Assert.Single(Ids("--state", "snoozed")));
        Assert.Equal(new[] { "aaaa0003", "aaaa0001" }, Ids("--state", "upcoming"));
        Assert.Equal("aaaa0005", Assert.Single(Ids("--state", "done")));
        Assert.Equal("aaaa0003", Assert.Single(Ids("--agent", "codex")));
        Assert.Equal("aaaa0003", Assert.Single(Ids("--cwd", "~/Code/app/")));
        Assert.Equal("aaaa0003", Assert.Single(Ids("--session", SessionB)));
        Assert.Equal(2, Run("list", "--session", "self").Status);
        InSession();
        Assert.Equal(new[] { "aaaa0002", "aaaa0004", "aaaa0001" }, Ids("--session", "self"));
        var plain = Run("list").Output.Split('\n');
        Assert.Equal(4, plain.Length);
        Assert.StartsWith("aaaa0002  due        ", plain[0]);
        Assert.EndsWith("  remind   Check the soak", plain[0]);
        Assert.Equal("No reminders.", Run("list", "--state", "dismissed").Output);
    }

    [Fact]
    public void ShowAndIDPrefixes()
    {
        store.Mutate(file => file.Reminders = [Row("abcd1111", action: ReminderAction.New), Row("abcd2222")]);
        var json = Object(Run("show", "abcd1", "--json").Output);
        Assert.Equal("abcd1111", Get(json, "id"));
        Assert.Equal("Look at the dashboard.", Get(json, "prompt"));
        var rows = Json.Array(Json.Parse(Run("list", "--json").Output));
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Null(row.At("prompt")));
        Assert.StartsWith("abcd2222  Check the soak\nstate: upcoming", Run("show", "ABCD2222").Output);
        Assert.Equal(1, Run("show", "abcd").Status);
        Assert.Contains("ambiguous: abcd1111, abcd2222", Run("show", "abcd").Error);
        Assert.Equal(2, Run("show", "abc").Status);
        Assert.Equal(1, Run("show", "ffff").Status);
    }

    [Fact]
    public void ShowPlanStartsNothing()
    {
        store = new(home["state", "reminders.json"]);
        store.Mutate(file => file.Reminders = [Row("abcd1111", action: ReminderAction.Resume), Row("abcd2222")]);
        var transcript = Transcript();
        var plain = Run("show", "abcd1111", "--plan");
        Assert.Equal(0, plain.Status);
        Assert.Contains("opens in: PowerShell\n  shows:    Open & Show\n", plain.Output);
        Assert.Contains($"command:  claude --resume {SessionA}", plain.Output);
        Assert.Contains("launch:   powershell.exe -NoExit -Command agent-reminders.exe agent-run abcd1111-", plain.Output);
        Assert.Contains("Look at the dashboard.", plain.Output);
        var json = Object(Run("show", "abcd1111", "--plan", "--json").Output);
        Assert.Equal("powershell", Get(json, "launcher"));
        Assert.Equal(app, Get(json, "cwd"));
        Assert.False(Flag(json, "focus_if_running"));
        store.Mutate(file => file.Reminders = file.Reminders.SetItem(0, file.Reminders[0] with { Auto = true }));
        var allowed = new LaunchSettings { AllowAutomaticRuns = true };
        var automatic = Object(Run(["show", "abcd1111", "--plan", "--json"], allowed).Output);
        Assert.Equal("keep", Get(automatic, "focus"));
        Assert.False(Flag(automatic, "focus_if_running"));
        Assert.False(Flag(automatic, "reuse_if_running"));
        Assert.Contains("PowerShell\n  shows:    Open Without Showing\n", Run(["show", "abcd1111", "--plan"], allowed).Output);
        Assert.False(Directory.Exists(home["state", "runs"]));
        Assert.Equal(1, Run("show", "abcd2222", "--plan").Status);
        File.Delete(transcript);
        Transcript(SessionB);
        Assert.Equal($"agent-reminders: The session's transcript is gone: {SessionA}", Run("show", "abcd1111", "--plan").Error);
    }

    [Fact]
    public void SnoozeDoneDismissReopenRm()
    {
        var id = Add();
        Assert.Equal(1, Run("snooze", id, "--in", "10m").Status);
        Assert.Contains("not due yet", Run("snooze", id, "--in", "10m").Error);
        var due = Run(["snooze", id, "--in", "10m", "--json"], new(), T0.Plus(3600));
        Assert.Equal("snoozed", Get(Object(due.Output), "state"));
        Assert.Equal(T0.Plus(4200), store.Load().Reminders[0].SnoozedUntil);
        Assert.Equal(2, Run("snooze", id).Status);
        InSession();
        Assert.Equal($"Reminder {id} marked as done.", Run("done", id).Output);
        Assert.Equal(SessionA, store.Load().Reminders[0].ClosedBy);
        Assert.Equal(1, Run("done", id).Status);
        Assert.Equal(1, Run("dismiss", id).Status);
        Assert.Equal($"Reminder {id} reopened: upcoming.", Run("reopen", id).Output);
        Assert.Null(store.Load().Reminders[0].SnoozedUntil);
        Assert.Equal(1, Run("reopen", id).Status);
        Assert.Equal("tidy up", Get(Object(Run("cancel", id, "--by", "tidy\aup", "--json").Output), "closed_by"));
        Assert.Equal(ReminderStatus.Dismissed, store.Load().Reminders[0].Status);
        Assert.Equal($"Reminder {id} deleted.", Run("rm", id).Output);
        Assert.Empty(store.Load().Reminders);
        Assert.Equal(1, Run("rm", id).Status);
    }

    [Fact]
    public void Edit()
    {
        var id = Add();
        store.Mutate(file => file.Reminders = file.Reminders.SetItem(0, file.Reminders[0] with { SnoozedUntil = T0.Plus(86_400) }));
        Assert.Equal(2, Run("edit", id).Status);
        Assert.Equal(2, Run("edit", id, "--json").Status);
        Assert.Equal(0, Run("edit", id, "--title", "Renamed").Status);
        Assert.Equal(T0.Plus(86_400), store.Load().Reminders[0].SnoozedUntil);
        Assert.Equal(0, Run("edit", id, "--in", "2d").Status);
        Assert.Null(store.Load().Reminders[0].SnoozedUntil);
        Assert.Equal(2, Run("edit", id, "--new-session").Status);
        var created = Object(Run("edit", id, "--new-session", "--prompt", "Go", "--close-when-done", "--json").Output);
        Assert.Equal("new", Get(created, "action"));
        Assert.Equal(other, Get(created, "cwd"));
        Assert.Equal(2, Run("edit", id, "--no-close-when-done", "--close-when-done").Status);
        Assert.Equal(0, Run("edit", id, "--no-close-when-done").Status);
        Assert.False(store.Load().Reminders[0].CloseWhenDone);
        Assert.Equal(2, Run("edit", id, "--by", "x").Status);
        Assert.Equal("remind", Get(Object(Run("edit", id, "--remind-only", "--json").Output), "action"));
        Assert.Empty(store.Load().Reminders[0].Prompt);
        Assert.Equal(2, Run("edit", id, "--at", "2027-01-15 07:00").Status);
        Assert.Equal(0, Run("done", id).Status);
        Assert.Equal(1, Run("edit", id, "--title", "x").Status);
    }

    [Fact]
    public void EditToResumeChecksTheTranscript()
    {
        var id = Add();
        InSession();
        Assert.Equal(1, Run("edit", id, "--resume-self", "--prompt", "Go").Status);
        Transcript();
        var json = Object(Run("edit", id, "--resume-self", "--prompt", "Go", "--json").Output);
        Assert.Equal(SessionA, Get(json, "session"));
        Assert.Equal(app, Get(json, "cwd"));
    }

    [Fact]
    public void SessionIDMustStartWithALetterOrDigit()
    {
        var id = Add();
        foreach (var bad in new[] { "--dangerously-bypass-approvals-and-sandbox", "-x", ".hidden", "_x" })
        {
            Assert.Equal(2, Run(["add", "--title", "x", "--in", "1h", "--resume", bad, "--agent", "codex", "--prompt", "Go"], new()).Status);
            Assert.Equal(2, Run(["add", "--title", "x", "--in", "1h", "--resume=" + bad, "--prompt", "Go"], new()).Status);
            Assert.Equal(2, Run("edit", id, "--resume", bad, "--agent", "codex", "--prompt", "Go").Status);
            InSession(bad);
            Assert.Equal(2, Run("add", "--title", "x", "--in", "1h", "--resume-self", "--prompt", "Go").Status);
            Assert.Equal(2, Run("edit", id, "--resume-self", "--prompt", "Go").Status);
            env.Remove("CLAUDE_CODE_SESSION_ID");
        }
        Assert.Equal(ReminderAction.Remind, Assert.Single(store.Load().Reminders).Action);
        named = [];
        Assert.Equal(0, Run("add", "--title", "x", "--in", "1h", "--resume", "thread.2", "--agent", "codex", "--prompt", "Go").Status);
    }

    [Fact]
    public void Setup()
    {
        Assert.Equal(launch.Guide, Run("setup", "guide").Output);
        Assert.Equal(launch.Prompt, Run("setup", "prompt").Output);
        home.Folder(".claude");
        Assert.Equal(0, Run("setup", "install", "--claude").Status);
        Assert.Equal(1, Run("setup", "install", "--codex").Status);
        var executable = home.Write("", "bin", "agent-reminders.exe");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        env["PATH"] = home["absent"] + Path.PathSeparator + home["bin"];
        Add();
        var output = Object(Run("setup", "status", "--json").Output);
        Assert.Equal("0.1.0", Get(output, "version"));
        Assert.True(Flag(output, "cli_on_path"));
        Assert.Equal(executable, Get(output, "cli_path"));
        Assert.True(Flag(output, "claude_skill"));
        Assert.False(Flag(output, "codex_note"));
        Assert.False(Flag(output, "app_running"));
        Assert.Equal(1, Json.Int(output["counts"].At("upcoming")));
        Assert.Contains("Claude Code skill: installed", Run("setup", "status").Output);
        Assert.Equal(0, Run("setup", "uninstall", "--claude").Status);
        Assert.False(launch.SetupStatus(env).ClaudeSkill);
    }

    [Fact]
    public void UnreadableStoreExitsOneAndChangesNothing()
    {
        var path = home.Write("{", "reminders.json");
        store = new(path, repair: false);
        var result = Run("add", "--title", "x", "--in", "1h");
        Assert.Equal(1, result.Status);
        Assert.StartsWith($"agent-reminders: {path} is unreadable", result.Error);
        Assert.Equal("{", home.Text("reminders.json"));
    }

    [Fact]
    public void NewerStoreVersionExitsOneAndChangesNothing()
    {
        const string newer = """{"version":99,"reminders":[]}""";
        var path = home.Write(newer, "reminders.json");
        foreach (var args in new[] { new[] { "add", "--title", "x", "--in", "1h" }, new[] { "list" } })
        {
            store = new(path, repair: false);
            var result = Run(args);
            Assert.Equal(1, result.Status);
            Assert.Equal($"agent-reminders: {path} is from a newer version of Agent Reminders (file version 99); update Agent Reminders. Nothing was changed", result.Error);
        }
        Assert.Equal(newer, home.Text("reminders.json"));
    }

    [Fact]
    public void BusyStoreExitsOneAndCanRetry()
    {
        store = new(home["reminders.json"], repair: false, lockWait: TimeSpan.Zero);
        using (Files.Lock(home["reminders.lock"], TimeSpan.Zero))
        {
            foreach (var args in new[] { new[] { "list", "--json" }, new[] { "add", "--title", "x", "--in", "1h" } })
            {
                var result = Run(args);
                Assert.Equal(1, result.Status);
                Assert.Empty(result.Output);
                Assert.Equal("agent-reminders: reminders.json is busy; nothing was changed, try again", result.Error);
            }
            Assert.False(home.Has("reminders.json"));
        }
        Assert.Equal(0, Run("add", "--title", "x", "--in", "1h").Status);
        Assert.Single(store.Load().Reminders);
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf16le")]
    [InlineData("utf16be")]
    public void PromptAndCommandReadMarkedTextFromFilesAndStdin(string kind)
    {
        var encoding = kind switch
        {
            "utf8" => (Encoding)new UTF8Encoding(true),
            "utf16le" => Encoding.Unicode,
            _ => Encoding.BigEndianUnicode,
        };
        const string text = "Write-Output 'café'\n";
        stdin = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
        var path = home.Write(stdin, "input.txt");
        foreach (var source in new[] { path, "-" })
        {
            Assert.Equal(0, Run("add", "--title", "p", "--in", "1h", "--new-session", "--prompt-file", source).Status);
            Assert.Equal(text, store.Load().Reminders.Last().Prompt);
            Assert.Equal(0, Run("add", "--title", "c", "--in", "1h", "--run-file", source).Status);
            Assert.Equal(text, store.Load().Reminders.Last().Command);
        }
    }

    [Theory]
    [InlineData("--prompt-file", false)]
    [InlineData("--run-file", false)]
    [InlineData("--prompt-file", true)]
    [InlineData("--run-file", true)]
    public void ShortEditIdStaysBoundWhileReadingStdin(string option, bool originalRemains)
    {
        var original = new Reminder("abcd0001", "Original", T0.Plus(3600), T0, "user")
        {
            Action = option == "--run-file" ? ReminderAction.Command : ReminderAction.New,
            Cwd = home.Path, Prompt = "Original prompt", Command = "echo original",
        };
        var replacement = original with { Id = "abcd0002", Title = "Other reminder" };
        store = new(home["reminders.json"]);
        store.Mutate(data => data.Reminders = [original]);
        var reads = 0;
        var result = CLI.Run(["edit", "abcd", option, "-"], store, env, T0, stdin: () =>
        {
            reads++;
            new ReminderStore(store.Path, lockWait: TimeSpan.Zero).Mutate(data =>
                data.Reminders = originalRemains ? [original with { Title = "Updated title" }, replacement] : [replacement]);
            return Encoding.UTF8.GetBytes("Updated text");
        }, currentDirectory: home.Path);
        var saved = store.Load().Reminders;
        Assert.Equal(1, reads);
        Assert.Equal(replacement, Assert.Single(saved, r => r.Id == replacement.Id));
        Assert.Equal(originalRemains ? 0 : 1, result.Status);
        if (!originalRemains) Assert.DoesNotContain(saved, r => r.Id == original.Id);
        else
        {
            var edited = Assert.Single(saved, r => r.Id == original.Id);
            Assert.Equal("Updated title", edited.Title);
            Assert.Equal("Updated text", option == "--run-file" ? edited.Command : edited.Prompt);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DelayedEditRefusesADestinationThatPassedWhileReadingInput(bool cron)
    {
        var clock = new Clock();
        var due = clock.Now.Plus(60);
        var original = new Reminder("abcd0001", "Original", due, clock.Now, "user")
            { Action = ReminderAction.New, Cwd = home.Path, Prompt = "Original", Auto = true };
        var moved = original with { DueAt = due.Plus(540) };
        store = new(home["reminders.json"]);
        store.Mutate(data => data.Reminders = [original]);

        string[] schedule = cron ? ["--cron", "* * * * *"] : ["--at", due.Iso()];
        var result = CLI.Run(["edit", original.Id, .. schedule, "--prompt-file", "-"], store, env, clock.Now, stdin: () =>
        {
            clock.Now = due.Plus(5);
            new ReminderStore(store.Path, lockWait: TimeSpan.Zero).Mutate(data => data.Reminders = [moved]);
            return Encoding.UTF8.GetBytes("Updated text");
        }, currentDirectory: home.Path, clock: clock, calendar: TimeZoneInfo.Utc);

        Assert.Equal(2, result.Status);
        Assert.Contains("time is in the past", result.Error);
        Assert.Equal(moved, Assert.Single(store.Load().Reminders));
    }

    [Fact]
    public void EditReportsAStdinInputErrorBeforeAMissingId()
    {
        var result = CLI.Run(["edit", "abcd", "--prompt-file", "-"], store, env, T0,
            stdin: () => [], currentDirectory: home.Path);
        Assert.Equal(2, result.Status);
        Assert.Contains("the prompt is empty", result.Error);
    }

}
