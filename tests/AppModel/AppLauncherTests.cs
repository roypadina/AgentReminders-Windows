using static AgentReminders.ReminderTestSupport;

namespace AgentReminders.Tests;

/// <summary>From a reminder to the plan a terminal gets, and to the message a phone gets. Nothing starts and nothing is sent.</summary>
public sealed class AppLauncherTests : IDisposable
{
    private readonly TestFolder test = new();
    public void Dispose() => test.Dispose();

    private sealed class Terminal : ILauncher
    {
        internal List<LaunchPlan> Plans { get; } = [];
        internal bool Installed { get; init; } = true;
        public bool IsInstalled(Launcher launcher) => Installed;
        public Task<(string? Error, string Note)> Launch(LaunchPlan plan)
        {
            Plans.Add(plan);
            return Task.FromResult<(string?, string)>((null, ""));
        }
    }

    private Dictionary<string, string> Env(bool agent = true)
    {
        var env = test.Env().ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        env["PATH"] = agent ? Path.GetDirectoryName(test.Write("", "bin", "claude.exe"))! : test.Folder("empty");
        return env;
    }

    private AppLauncher Launcher(Terminal terminal, bool agent = true) => new(terminal, test["runs"], test.Path, new Clock(), () => Env(agent));
    private Reminder Session(ReminderAction action) => Sample(due: TestSupport.T0, action: action, cwd: test.Folder("work"));

    [Fact]
    public async Task ANewSessionGetsItsIdTheFoundProgramAndItsOwnRun()
    {
        var terminal = new Terminal();
        var id = Guid.NewGuid().ToString("D");
        var request = new LaunchRequest(new() { AutoFocus = OpenFocus.Keep }, Automatic: true, Unavailable: "The old one is gone.", NewSessionID: id);
        Assert.Null((await Launcher(terminal).Launch(Session(ReminderAction.New), request)).Error);
        await Launcher(terminal).Launch(Session(ReminderAction.New), request);
        var plan = terminal.Plans[0];
        Assert.Equal(test["bin", "claude.exe"], plan.Command[0]);
        Assert.Equal(["--session-id", id], plan.Arguments);
        Assert.Equal(OpenFocus.Keep, plan.Focus);
        Assert.Contains("The old one is gone.", plan.PromptText);
        Assert.Contains("It started by itself", plan.PromptText);
        Assert.True(AgentRun.IsValidID(plan.RunID));
        Assert.Null(AgentRun.Flaw(plan, plan.RunID, test["runs"]));
        Assert.NotEqual(plan.RunID, terminal.Plans[1].RunID);
    }

    [Fact]
    public async Task PermissionChangedDuringPreflightIsReadBeforeTheTerminalLaunch()
    {
        var clock = new Clock();
        var terminal = new Terminal();
        var prefs = Prefs.File(test["settings.json"]);
        prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
        var file = new ReminderStore(null);
        var r = Session(ReminderAction.New) with { DueAt = clock.Now, Auto = true };
        file.Mutate(data => data.Reminders = [r]);
        var launcher = new AppLauncher(terminal, test["runs"], test.Path, clock, () =>
        {
            prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, false);
            return Env();
        });
        using var store = new Store(file, Store.Mode.App, false, prefs, clock, launcher, home: test.Path);
        store.Start();
        await store.AutomaticDrain;
        Assert.Empty(terminal.Plans);
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder(r.Id)?.Status);
        store.Tick();
        await store.AutomaticDrain;
        Assert.Empty(terminal.Plans);
        Assert.Contains("automatic runs are off", store.LateNote(store.Reminder(r.Id)!));
    }

    [Fact]
    public async Task ARefusalComesBeforeAnyWindow()
    {
        var terminal = new Terminal();
        var request = new LaunchRequest(new(), false, null, null);
        test.Folder(".claude", "projects", "sample");
        Assert.Equal(LaunchError.SessionGone(SessionA), await Assert.ThrowsAsync<LaunchError>(() => Launcher(terminal).Launch(Session(ReminderAction.Resume), request)));
        test.Write("{}", ".claude", "projects", "sample", SessionA + ".jsonl");
        Assert.Equal(LaunchError.Kinds.ProgramNotFound, (await Assert.ThrowsAsync<LaunchError>(() => Launcher(terminal, agent: false).Launch(Session(ReminderAction.Resume), request))).Kind);
        Assert.Equal(LaunchError.Kinds.NotInstalled, (await Assert.ThrowsAsync<LaunchError>(() => Launcher(new() { Installed = false }).Launch(Session(ReminderAction.Resume), request))).Kind);
        Assert.Empty(terminal.Plans);
        await Launcher(terminal).Launch(Session(ReminderAction.Resume), request);
        Assert.Equal(["--resume", SessionA], Assert.Single(terminal.Plans).Arguments);
    }

    private sealed class Web : IHttp
    {
        internal List<HttpCall> Calls { get; } = [];
        public Task<HttpReply> Send(HttpCall call) { Calls.Add(call); return Task.FromResult(new HttpReply(200, [], [])); }
    }

    [Fact]
    public async Task ThePhoneGetsTheEventTheServerAndTheToken()
    {
        var web = new Web();
        var phone = new AppPhone(test.Path, web);
        var settings = new LaunchSettings { NtfyServer = "https://ntfy.example", NtfyTopic = "made-up" };
        foreach (var kind in Enum.GetValues<PhoneKind>())
            Assert.True(await phone.Send(new(kind, Guid.NewGuid(), kind == PhoneKind.Test ? null : Session(ReminderAction.New), settings, "tk_made_up", "")));
        var bodies = web.Calls.Select(x => System.Text.Encoding.UTF8.GetString(x.Body!)).ToArray();
        Assert.Equal(["reminder-due", "automatic-run", "automatic-run", "reminder-expired", "test"],
            bodies.Select(x => x.Split("flow: ")[1].Split("\\n")[0]));
        Assert.Contains("Automatic run failed", bodies[2]);
        Assert.Contains("Phone pushes work.", bodies[4]);
        Assert.All(web.Calls, x => Assert.Equal("https://ntfy.example", x.Url));
        Assert.All(bodies, x => Assert.DoesNotContain("tk_made_up", x));
    }
}
