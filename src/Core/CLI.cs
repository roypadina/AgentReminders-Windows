using PadinaKit;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentReminders;

/// <summary>The launch and setup work the CLI delegates. Plans never write files or start anything.</summary>
internal interface ICliLaunch
{
    CLI.SessionPlan Plan(Reminder reminder, LaunchSettings settings, string runID, string runsDirectory, string home,
        DateTimeOffset now, Func<Launcher, bool> installed, bool automatic);
    CLI.CommandPlan CommandPlan(Reminder reminder, string home);
    void Preflight(Reminder reminder, IReadOnlyDictionary<string, string> env);
    string? TranscriptPath(string sessionID, IReadOnlyDictionary<string, string> env);
    string? LaunchDirectory(string sessionID, IReadOnlyDictionary<string, string> env);
    string? ConfigDir(string raw, string home);
    string Guide { get; }
    string Prompt { get; }
    string Install(AgentKind agent, IReadOnlyDictionary<string, string> env);
    string Uninstall(AgentKind agent, IReadOnlyDictionary<string, string> env);
    (bool ClaudeSkill, bool CodexNote) SetupStatus(IReadOnlyDictionary<string, string> env);
}

/// <summary>The command line edits the shared file directly. A reminder runs only from the app.</summary>
internal static partial class CLI
{
    internal static readonly string Help = """
        Usage: agent-reminders <command> [options]

        Reminders that bring your agent sessions back. An agent (or you) leaves a reminder; when it is due, Agent Reminders
        shows a panel and one click resumes the session, or starts a new one, with the reminder's prompt. Works while
        Agent Reminders is not running; the app picks changes up at once and alerts once it is open.

        Commands:
          add --title <text> (--in <duration> | --at <when> | --from <when> | --every <n>h|d|w | --cron <expr>)
              [--resume-self | --resume <session-id> | --new-session |    none = just remind
               --run <command> | --run-file <path|->]
              [--prompt <text> | --prompt-file <path|->]                   required with resume/new
              [--agent claude|codex] [--cwd <dir>] [--close-when-done] [--auto]
              [--if-late <duration> <then>]...       then: run, remind, expire, prompt=<text>, command=<text>
              [--every <n>h|d|w | --cron "<min hour day month weekday>"] [--until <when>] [--times <n>]
              [--push on|off] [--notes <text>] [--by <text>] [--json]
              [--session-name <text>] [--subject <text>] [--session-id <id>]   name, subject required inside an agent
          list [--state due|upcoming|snoozed|done|dismissed|expired|active|all]   default active
               [--session <id>|self] [--agent claude|codex] [--cwd <dir>] [--json]
          show <id> [--plan] [--json]       changes nothing; --plan shows what a click or automatic run would do
          edit <id> [add options but --by, --session-id] [--remind-only] [--no-close-when-done] [--no-auto] [--clear-late-rules]
               [--no-repeat] [--json]          --until/--times on a repeating one change its end
          snooze <id> (--in <duration> | --at <when>) [--json]    only a due reminder
          seen <id> [--note <text>] [--by <text>] [--json]    a due one, or after a launch: you have it
          done <id> [--note <text>] [--by <text>] [--json]
          dismiss <id> [--by <text>] [--json]    alias: cancel
          reopen <id> [--json]
          rm <id> [--json]
          setup guide | prompt | status [--json] | install (--claude | --codex) | uninstall (--claude | --codex)
          --help | --version

        --in: 90m, 3h, 2d, 1w, 1d12h (1 minute to 366 days). --at: "YYYY-MM-DD HH:MM", YYYY-MM-DD (9:00), HH:MM (the
        next one), or ISO 8601 with an offset. --resume-self: this Claude Code session ($CLAUDE_CODE_SESSION_ID).
        --prompt-file - reads stdin. --by: who set it, shown in the app; default $CLAUDE_CODE_SESSION_ID, else cli.
        Inside an agent session ($CLAUDE_CODE_SESSION_ID or $CODEX_THREAD_ID set), add needs --session-name (the session's
        human name, at most 80 characters) and --subject (one line on what it is working on, at most 160). The session id
        (from that variable, or --session-id) and this folder are recorded on every reminder; the app shows them.
        <id> is the 8-character id, or a unique prefix of at least 4 characters. Agents: start with agent-reminders setup guide.
        A session a reminder started runs seen <id> as soon as it reads the prompt and done <id> when it has finished;
        --note (at most 160 characters) is shown to the user in a small pop-up and on the reminder.

        --run: a shell command, run by PowerShell in --cwd (default: this folder) without the agent's variables, at
        most 8 KB, stopped after 10 minutes; its output stays in runs/ for 7 days. --auto: when it is due, Agent Reminders does
        the action itself, but only while the user has turned on Settings > Agents > Allow automatic runs in the app;
        nothing in this command turns it on. A reminder missed while this PC slept or Agent Reminders was closed fires as soon
        as the app can. --if-late <duration> <then> (repeatable): handled at least that late, the rule with the largest
        duration applies instead: run, remind (a panel, never by itself), expire, prompt=<text> or command=<text>.
        Repeats: --every <n>h|d|w (1 to 999; days and weeks keep the wall-clock time across DST), or --cron with 5 fields
        (minute hour day-of-month month weekday: *, 5, 1-5, 1,3, */15, jan, mon; weekday 0 or 7 = Sunday; when both day
        fields are set either matches) or @hourly, @daily, @weekly, @monthly, @yearly; local time. Start: --from (same
        forms as --at; --at and --in work too), default now; --every starts there (alone: one step from now), --cron at
        its first match at or after it. End: --until <when> (no occurrence after it) and/or --times <n> (n occurrences in
        all). Each occurrence is its own reminder: done (a launch, done) or expired, the next one is set for the first slot
        after its planned time that is still ahead, so after a long sleep it runs once, not once per missed slot. One
        still open when its next slot comes moves to that slot. dismiss ends the series; edit --no-repeat stops it.
        --push on|off: send this reminder to the user's phone (ntfy) or not; default: off, nothing goes to the phone. The
        phone gets the title, the kind of action, the folder's name and how late, never the prompt or the command. Only
        the user sets up the server and topic, in the app.

        Reminders live in %LOCALAPPDATA%\AgentReminders\reminders.json (AGENT_REMINDERS_STORE overrides it).
        Exit status: 0 ok, 1 not found, ambiguous, refused or unreadable, 2 usage error.

        Made by Roy Padina · Support Agent Reminders on Ko-fi: https://ko-fi.com/roypadina
        """.ReplaceLineEndings("\n");

    internal const string NotRunningWarning = "Agent Reminders is not running: the reminder is saved and will alert once the app is open.";
    internal const string AutomaticOffWarning = "Automatic runs are off in the Agent Reminders app: until the user turns on Settings > Agents > Allow automatic runs, this reminder shows a panel instead of running by itself. Only the user can turn it on.";
    internal const string PhoneOffWarning = "Phone pushes are not set up in the Agent Reminders app: until the user adds an ntfy topic in Settings > Phone, nothing goes to the phone. Only the user can set it up.";

    private const string BusyMessage = "reminders.json is busy; nothing was changed, try again";
    private const string DeniedAdvice = ". If you are an agent in a sandbox, do not try again and do not change the sandbox settings: ask the user for access to this folder, or for approval to run this command outside the sandbox";
    internal static string NormalizeCommand(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
    private static string Blocked(ReminderStore store) => store.Denied is { } denied ? denied + DeniedAdvice : BusyMessage;

    private sealed class Usage(string message) : Exception(message);
    internal sealed class Failure(string message) : Exception(message);

    internal static ICliLaunch? HostLaunch(IReadOnlyDictionary<string, string> env)
    {
        ICliLaunch? launch = null;
        SetHostLaunch(env, ref launch);
        return launch;
    }

    static partial void SetHostLaunch(IReadOnlyDictionary<string, string> env, ref ICliLaunch? launch);

    internal sealed record SessionPlan(string Cwd, string Command, string LaunchLine, string Script,
        string PromptText, string PromptPath, string? NewSessionID, OpenFocus Focus, bool ReuseIfRunning = false);

    internal sealed record CommandPlan(string Cwd, string Command, IReadOnlyList<string> Shell, int TimeoutSeconds);

    internal static (string Output, string Error, int Status) Run(
        IReadOnlyList<string> args, ReminderStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now,
        Func<bool>? appRunning = null, Func<Launcher, bool>? installed = null, Func<LaunchSettings?>? settings = null,
        string version = "", Func<byte[]>? stdin = null, ICliLaunch? launch = null,
        string? currentDirectory = null, TimeZoneInfo? calendar = null, CultureInfo? culture = null, IClock? clock = null)
    {
        var context = new Context(store, env, now, appRunning ?? (() => false), installed ?? (_ => true),
            settings ?? (() => new LaunchSettings()), version, stdin ?? (() => []), launch, currentDirectory ?? Environment.CurrentDirectory,
            calendar ?? TimeZoneInfo.Local, culture ?? CultureInfo.CurrentCulture, clock);
        (string Output, string Error, int Status) result;
        try { result = (context.Dispatch(args), "", 0); }
        catch (Usage e) { result = ("", $"agent-reminders: {e.Message} (see agent-reminders --help)", 2); }
        catch (Exception e) when (e is Failure or LaunchError) { result = ("", $"agent-reminders: {e.Message}", 1); }
        catch (Exception e) { result = ("", $"agent-reminders: {e.GetType().Name}", 1); }

        if (store.Busy is not null)
            return ("", "agent-reminders: " + Blocked(store), 1);
        return store.Failure is { } problem ? ("", $"agent-reminders: {problem}", 1) : result;
    }

    private sealed class Options
    {
        internal Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> Flags { get; } = new(StringComparer.Ordinal);
        internal List<string> Positional { get; } = [];
        internal List<(string Duration, string Then)> LateRules { get; } = [];
        internal string? Value(string name) => Values.GetValueOrDefault(name);
        internal bool Has(string name) => Flags.Contains(name) || Values.ContainsKey(name);
    }

    /// <summary>--name value, --name=value and --flag. An option's value can itself start with '-'.</summary>
    private static Options Parse(IReadOnlyList<string> args, string[] values, string[] flags, int positional, bool lateRules = false)
    {
        var options = new Options();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith('-') || arg == "-") { options.Positional.Add(arg); continue; }
            if (!arg.StartsWith("--", StringComparison.Ordinal)) throw new Usage($"unknown option {arg}");
            var parts = arg[2..].Split('=', 2);
            var name = parts[0];
            if (lateRules && name == "if-late")
            {
                if (parts.Length != 1 || i + 2 >= args.Count) throw new Usage("--if-late needs a duration and what to do");
                options.LateRules.Add((args[++i], args[++i]));
                continue;
            }
            var flag = flags.Contains(name);
            if (!flag && !values.Contains(name)) throw new Usage($"unknown option {arg}");
            if (options.Has(name)) throw new Usage($"--{name} given twice");
            if (flag)
            {
                if (parts.Length != 1) throw new Usage($"--{name} takes no value");
                options.Flags.Add(name);
            }
            else
            {
                if (parts.Length == 1 && ++i >= args.Count) throw new Usage($"--{name} needs a value");
                options.Values.Add(name, parts.Length == 2 ? parts[1] : args[i]);
            }
        }
        if (options.Positional.Count != positional)
            throw new Usage(positional == 1 ? "expected one reminder id" : $"unexpected argument '{options.Positional[positional]}'");
        return options;
    }

    private static readonly string[] AddValues = ["title", "in", "at", "resume", "prompt", "prompt-file", "agent", "cwd", "notes", "run", "run-file", "push",
        "session-name", "subject", "every", "cron", "from", "until", "times"];
    private static readonly string[] AddFlags = ["resume-self", "new-session", "close-when-done", "auto", "json"];

    private sealed partial class Context(ReminderStore store, IReadOnlyDictionary<string, string> env, DateTimeOffset now,
        Func<bool> appRunning, Func<Launcher, bool> installed, Func<LaunchSettings?> settings, string version,
        Func<byte[]> stdin, ICliLaunch? launch, string currentDirectory, TimeZoneInfo calendar, CultureInfo culture, IClock? clock)
    {
        private readonly Lazy<LaunchSettings?> settingsSnapshot = new(settings);
        private bool mutating;
        private LaunchSettings? mutationSettings;
        private LaunchSettings ReadOnlySettings => settingsSnapshot.Value ?? new();
        private LaunchSettings? ReportSettings => mutating ? mutationSettings : ReadOnlySettings;

        private string Home => Paths.Home(env);
        private string Here
        {
            get
            {
                if (Paths.Variable(env, "PWD") is not { } pwd) return currentDirectory;
                var folder = Paths.FromGitBash(pwd);
                return Paths.IsAbsolute(folder) && (!OperatingSystem.IsWindows() || folder != pwd) ? folder : currentDirectory;
            }
        }
        private string? SelfSession => Paths.Variable(env, "CLAUDE_CODE_SESSION_ID");
        private string DefaultBy => Reminder.CleanBy(SelfSession ?? "");
        private (AgentKind Kind, string Id)? AgentSession => SelfSession is { } own ? (AgentKind.Claude, own)
            : Paths.Variable(env, "CODEX_THREAD_ID") is { } thread ? (AgentKind.Codex, thread) : null;
        private ICliLaunch Launch => launch ?? throw new Failure("launch and setup are unavailable in this build");

        internal string Dispatch(IReadOnlyList<string> args)
        {
            var command = args.FirstOrDefault() ?? "--help";
            // Elsewhere --help can be a value, as in --title --help.
            if (command is "--help" or "-h" or "help" || args.ElementAtOrDefault(1) is "--help" or "-h") return Help;
            var rest = args.Skip(1).ToArray();
            return command switch
            {
                "--version" or "version" => version.Length == 0 ? "unknown (a development build)" : version,
                "add" => Add(rest),
                "list" => List(rest),
                "show" => Show(rest),
                "edit" => Edit(rest),
                "snooze" => Snooze(rest),
                "seen" => Mark(rest, seen: true),
                "done" => Mark(rest, seen: false),
                "dismiss" or "cancel" => Close(rest, ReminderStatus.Dismissed),
                "reopen" => Reopen(rest),
                "rm" => Remove(rest),
                "setup" => Setup(rest),
                _ => throw new Usage($"unknown command '{command}'"),
            };
        }

        private string Add(string[] args)
        {
            var o = Parse(args, [.. AddValues, "by", "session-id"], AddFlags, 0, lateRules: true);
            if (!o.Has("title")) throw new Usage("add needs --title");
            if (!new[] { "in", "at", "from", "every", "cron" }.Any(o.Has)) throw new Usage("add needs --in, --at, --from, --every or --cron");
            var agent = AgentSession;
            if (agent is not null)
            {
                var missing = new[] { "session-name", "subject" }
                    .Where(name => o.Value(name) is not { } text || Reminder.CleanOrigin(text, 1) is null)
                    .Select(name => "--" + name).ToArray();
                if (missing.Length > 0)
                    throw new Usage($"inside an agent session, add needs {string.Join(" and ", missing)}: the session's name (its /rename or Ghostex title) and one line on what it is working on");
            }
            var id = o.Value("session-id") ?? agent?.Id;
            if (id is not null && !LaunchPlanner.IsValidSessionID(id))
                throw new Usage(o.Has("session-id") ? LaunchError.BadSessionID().Message : "this session's id is not valid; pass --session-id <id>");
            var r = new Reminder("", "", now, now, Reminder.CleanBy(o.Value("by") ?? SelfSession ?? ""))
            {
                OriginSessionID = id, OriginAgent = agent?.Kind,
                OriginCwd = Reminder.CleanOrigin(AppHome.Resolved(Here), Reminder.OriginCwdMax),
            };
            r = Apply(o, r, adding: true);
            if (r.Problems(now, Home).FirstOrDefault().Message is { } problem) throw new Usage(problem);
            var saved = Mutate(file =>
            {
                if (file.Reminders.Count(x => x.Status == ReminderStatus.Scheduled) >= Reminder.MaxScheduled)
                    throw new Failure($"there are {Reminder.MaxScheduled} scheduled reminders already; close some first");
                var created = r with { Id = Reminder.NewID(file.Reminders.Select(x => x.Id).ToHashSet(StringComparer.Ordinal)) };
                file.Reminders = [.. file.Reminders, created];
                return created;
            });
            var running = appRunning();
            if (o.Has("json")) return Output(Item(saved, running: running));
            var when = Remind.Formatted(saved.DueAt, calendar, culture);
            return string.Join('\n', new[] { $"Reminder {saved.Id} set for {when} (in {When.FiresIn(saved.DueAt, now)}): {Phrase(saved)}." }
                .Concat(Warnings(saved, running)));
        }

        private string List(string[] args)
        {
            var o = Parse(args, ["state", "session", "agent", "cwd"], ["json"], 0);
            var state = o.Value("state") ?? "active";
            if (state is not ("active" or "all") && RawValue.Parse<ReminderState>(state) is null)
                throw new Usage("--state takes due, upcoming, snoozed, done, dismissed, active or all");
            var session = o.Value("session");
            if (session == "self") session = SelfSession ?? throw new Usage("--session self works only inside Claude Code; pass --session <id>");
            var agent = o.Value("agent") is { } raw ? ParseAgent(raw) : (AgentKind?)null;
            var cwd = o.Value("cwd") is { } folder ? LaunchPlanner.Expand(Paths.FromGitBash(folder), Home) : null;
            var rows = Reminder.Sorted(Load().Reminders, now).Where(r =>
                (state == "all" || (state == "active" ? r.Status == ReminderStatus.Scheduled : r.State(now).Raw() == state))
                && (session is null || r.SessionID == session || r.CreatedBy == session || r.OriginSessionID == session)
                && (agent is null || r.Action is ReminderAction.Resume or ReminderAction.New && r.Agent == agent)
                && (cwd is null || r.Cwd is { } path && SameFolder(path, cwd))).ToArray();
            if (o.Has("json")) return Output(Json.Array(rows.Select(r => Item(r))));
            if (rows.Length == 0) return "No reminders.";
            var whens = rows.Select(r => Label(r.Status == ReminderStatus.Scheduled ? r.FireAt : r.ClosedAt ?? r.FireAt)).ToArray();
            var width = whens.Max(Text.Count);
            return string.Join('\n', rows.Zip(whens, (r, when) => string.Join("  ",
                r.Id, r.State(now).Raw().PadRight(9), when + new string(' ', width - Text.Count(when)), r.Action.Raw().PadRight(7),
                (r.Auto ? "[automatic] " : "") + (r.Repeating is { } repeat ? $"[{repeat.Title}] " : "")
                + r.Title + (r.SessionName is { } name ? $"  · {name}" : ""))));
        }

        private string Show(string[] args)
        {
            var o = Parse(args, [], ["plan", "json"], 1);
            var file = Load();
            var r = file.Reminders[Index(o.Positional[0], file)];
            if (o.Has("plan")) return Plan(r, o.Has("json"));
            if (o.Has("json")) return Output(Item(r, full: true));
            var lines = new List<string> { $"{r.Id}  {r.Title}", $"state: {r.State(now).Raw()}",
                $"due: {Label(r.DueAt)}" + (r.SnoozedUntil is { } until ? $", snoozed until {Label(until)}" : ""), $"action: {Phrase(r)}" };
            if (r.Repeating is { } series)
                lines.Add($"repeats: {series.Title}" + (series.Until is { } end ? $", until {Label(end)}" : "")
                    + (series.Left is { } left ? $", {left} more after this one" : ""));
            if (r.Auto) lines.Add($"automatic: yes, it runs by itself when due (automatic runs are {(ReadOnlySettings.AllowAutomaticRuns ? "on" : "off")} in the app)");
            lines.Add($"phone: {(r.Push == true ? "on" : "off")} ({(ReadOnlySettings.Pushes(r) ? "sent to the phone" : "not sent")})");
            if (r.Cwd is { } cwd) lines.Add($"folder: {cwd}");
            if (r.SessionName is { } name) lines.Add($"session: {name}");
            if (r.Action == ReminderAction.Resume && r.SessionID is { } session && session != r.OriginSessionID) lines.Add($"resume session id: {session}");
            if (r.Subject is { } subject) lines.Add($"subject: {subject}");
            if (r.OriginSessionID is { } id) lines.Add($"session id: {id}" + (r.OriginAgent is { } agent ? $" ({agent.Title()})" : ""));
            if (r.OriginCwd is { } origin) lines.Add($"set in folder: {origin}");
            if (r.CloseWhenDone) lines.Add("closes when done");
            foreach (var rule in r.LateRules) lines.Add($"if late {LateRule.DurationText(rule.After)}: {rule.ThenText}");
            if (RuleNow(r) is { } applies) lines.Add($"late rule now: {LateRule.DurationText(applies.After)} {applies.ThenText}");
            if (r.LastRunAt is { } at) lines.Add($"last run: {Label(at)}, exit status {r.ExitStatus?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}"
                + (LogPath(r) is { } log ? $", output {log}" : ""));
            lines.Add($"created: {Label(r.CreatedAt)} by {r.CreatedBy}");
            if (r.ClosedAt is { } closed) lines.Add($"{r.Status.Raw()}: {Label(closed)} by {r.ClosedBy}");
            if (r.LaunchedSessionID is { } launched) lines.Add($"launched session: {launched}");
            if (r.AgentPhase is { } phase) lines.Add($"agent: {phase.Raw()}" + (r.AgentBy is { } by ? $" by {by}" : "")
                + (r.AgentNote is { } note ? $": {note}" : ""));
            if (r.Notes.Length > 0) lines.Add($"notes:\n{r.Notes}");
            if (r.Prompt.Length > 0) lines.Add($"prompt:\n{r.Prompt}");
            if (r.Command.Length > 0) lines.Add($"command:\n{r.Command}");
            return string.Join('\n', lines);
        }

        /// <summary>Dry run. The plan is shown without writing files or starting a process.</summary>
        private string Plan(Reminder original, bool asJson)
        {
            var savedSettings = ReadOnlySettings;
            var rule = RuleNow(original);
            var r = original.Applying(rule);
            var automatic = original.RunsAutomatically(rule);
            var autoLine = automatic
                ? "yes, by itself when due" + (savedSettings.AllowAutomaticRuns ? "" : " (automatic runs are off in the app: a panel instead)")
                : "no, on the user's click";
            var ruleLine = rule is null ? "" : $"\n  late rule: {LateRule.DurationText(rule.After)} {rule.ThenText}";
            var runs = store.RunsDirectory ?? Path.Combine(Path.GetTempPath(), "agent-reminders-runs");
            if (r.Action == ReminderAction.Command)
            {
                var p = Launch.CommandPlan(r, Home);
                var log = Path.Combine(runs, Reminder.LogName(r.Id, now) ?? $"{r.Id}.log");
                if (asJson)
                    return Output(Json.Object(("action", "command"), ("cwd", p.Cwd), ("command", p.Command), ("shell", Json.Array(p.Shell)),
                        ("timeout_seconds", p.TimeoutSeconds), ("output_log", log), ("automatic", automatic),
                        ("automatic_runs_allowed", savedSettings.AllowAutomaticRuns), ("late_rule", LateRuleOutput(rule))));
                return string.Join('\n',
                    $"Run plan for {r.Id} (nothing was run):",
                    $"  runs:      {string.Join(' ', p.Shell)} <the command below>, stopped after 10 minutes",
                    $"  folder:    {p.Cwd}",
                    $"  output:    {log}",
                    $"  automatic: {autoLine}{ruleLine}",
                    "Command:",
                    p.Command);
            }
            Launch.Preflight(r, env);
            var plan = Launch.Plan(r, savedSettings, FormattableString.Invariant($"{r.Id}-{(long)now.Unix()}"), runs, Home, now, installed,
                automatic && savedSettings.AllowAutomaticRuns);
            if (asJson)
                return Output(Json.Object(("launcher", savedSettings.Launcher.Raw()), ("cwd", plan.Cwd), ("command", plan.Command),
                    ("launch_line", plan.LaunchLine), ("script", plan.Script), ("prompt", plan.PromptText), ("prompt_path", plan.PromptPath),
                    ("new_session_id", plan.NewSessionID), ("focus_if_running", plan.ReuseIfRunning && plan.Focus == OpenFocus.Show),
                    ("reuse_if_running", plan.ReuseIfRunning), ("focus", plan.Focus.Raw()), ("automatic", automatic),
                    ("automatic_runs_allowed", savedSettings.AllowAutomaticRuns), ("late_rule", LateRuleOutput(rule))));
            var reuse = !plan.ReuseIfRunning ? "" : plan.Focus == OpenFocus.Show
                ? " (focuses the session when it already runs there)" : " (sends it to the session when it already runs there)";
            return string.Join('\n',
                $"Launch plan for {r.Id} (nothing was started):",
                $"  opens in: {savedSettings.Launcher.Title()}{reuse}",
                $"  shows:    {plan.Focus.Title()}",
                $"  folder:   {plan.Cwd}",
                $"  command:  {plan.Command}",
                $"  launch:   {plan.LaunchLine}",
                $"  automatic: {autoLine}{ruleLine}",
                $"Prompt ({plan.PromptPath}):",
                plan.PromptText);
        }

        private string Edit(string[] args)
        {
            var o = Parse(args, AddValues, [.. AddFlags, "remind-only", "no-close-when-done", "no-auto", "clear-late-rules", "no-repeat"],
                1, lateRules: true);
            if (o.Values.Count == 0 && o.Flags.All(flag => flag == "json") && o.LateRules.Count == 0)
                throw new Usage("edit needs at least one option to change");
            var id = o.Positional[0];
            string? boundID = null;
            Exception? lookupError = null;
            if (o.Value("prompt-file") == "-" || o.Value("run-file") == "-")
            {
                // Resolve the prefix before waiting for input. Input errors still come first.
                try
                {
                    var file = Load();
                    boundID = file.Reminders[Index(id, file)].Id;
                }
                catch (Exception e) when (e is Usage or Failure) { lookupError = e; }
            }
            var prompt = o.Has("prompt-file") ? ReadText(o, "prompt", "prompt-file", Reminder.PromptMaxBytes, "prompt", "32 KB") : null;
            var command = o.Has("run-file") ? ReadText(o, "run", "run-file", Reminder.CommandMaxBytes, "command", "8 KB", command: true) : null;
            if (lookupError is not null) throw lookupError;
            var saved = Mutate(file =>
            {
                var i = boundID is null ? Index(id, file) : file.Reminders.FindIndex(r => r.Id == boundID);
                if (i < 0) throw new Failure($"no reminder {id}");
                var r = file.Reminders[i];
                if (r.Status != ReminderStatus.Scheduled) throw new Failure($"{r.Id}: {Reminder.Refusal.NotScheduled(r.Status).Message}");
                var changed = Apply(o, r, adding: false, prompt, command);
                Reminder edited;
                try { edited = r.Edited(_ => changed, clock?.Now ?? now, Home, hasRunClaim: old => store.HasRunClaim(old)); }
                catch (Reminder.Refusal e) { throw new Usage(e.Message); }
                file.Reminders = file.Reminders.SetItem(i, edited);
                return edited;
            });
            if (o.Has("json")) return Output(Item(saved, warnAutomatic: true));
            return string.Join('\n', new[] { $"Reminder {saved.Id} changed: {Label(saved.FireAt)}, {Phrase(saved)}." }
                .Concat(Warnings(saved, null)));
        }

        private string Snooze(string[] args)
        {
            var o = Parse(args, ["in", "at"], ["json"], 1);
            var until = Time(o) ?? throw new Usage("snooze needs --in or --at");
            var saved = Change(o.Positional[0], r => r.Snoozed(until, now));
            return o.Has("json") ? Output(Item(saved)) : $"Reminder {saved.Id} snoozed until {Label(until)}.";
        }

        private string Close(string[] args, ReminderStatus status)
        {
            var o = Parse(args, ["by"], ["json"], 1);
            var by = o.Value("by") is { } raw ? Reminder.CleanBy(raw) : DefaultBy;
            var saved = Change(o.Positional[0], r => r.Closed(status, by, now));
            return o.Has("json") ? Output(Item(saved)) : $"Reminder {saved.Id} {(status == ReminderStatus.Done ? "marked as done" : "dismissed")}.";
        }

        private string Mark(string[] args, bool seen)
        {
            var o = Parse(args, ["by", "note"], ["json"], 1);
            var by = o.Value("by") is { } raw ? Reminder.CleanBy(raw) : DefaultBy;
            var note = o.Value("note") is { } text ? Reminder.CleanOrigin(text, Reminder.AgentNoteMax) : null;
            var saved = Change(o.Positional[0], r => seen ? r.MarkedSeen(by, note, now) : r.MarkedDone(by, note, now));
            return o.Has("json") ? Output(Item(saved)) : $"Reminder {saved.Id} marked as {(seen ? "seen" : "done")}.";
        }

        private string Reopen(string[] args)
        {
            var o = Parse(args, [], ["json"], 1);
            var saved = Change(o.Positional[0], r => r.Reopened());
            return o.Has("json") ? Output(Item(saved)) : $"Reminder {saved.Id} reopened: {saved.State(now).Raw()}.";
        }

        private string Remove(string[] args)
        {
            var o = Parse(args, [], ["json"], 1);
            var removed = Mutate(file =>
            {
                var i = Index(o.Positional[0], file);
                var r = file.Reminders[i];
                file.Reminders = file.Reminders.RemoveAt(i);
                return r;
            });
            if (ReminderNotices.HistoryPath(store.Path) is { } path)
                try { ReminderNotices.Remove(new NoticeHistory(path), new HashSet<string>(StringComparer.Ordinal) { removed.Id }); }
                catch (NoticeHistoryException) { }
            return o.Has("json") ? Output(Item(removed)) : $"Reminder {removed.Id} deleted.";
        }

        private string Setup(string[] args)
        {
            var command = args.FirstOrDefault() ?? "";
            var o = Parse(args.Skip(1).ToArray(), [], ["json", "claude", "codex"], 0);
            switch (command)
            {
                case "guide": return Launch.Guide;
                case "prompt": return Launch.Prompt;
                case "status": return Status(o.Has("json"));
                case "install":
                case "uninstall":
                    if (o.Has("claude") == o.Has("codex")) throw new Usage($"setup {command} takes --claude or --codex");
                    var agent = o.Has("claude") ? AgentKind.Claude : AgentKind.Codex;
                    return command == "install" ? Launch.Install(agent, env) : Launch.Uninstall(agent, env);
                default: throw new Usage("setup takes guide, prompt, status, install or uninstall");
            }
        }

        private string Status(bool asJson)
        {
            var path = CliOnPath(env);
            var counts = ReminderStates.ToDictionary(state => state.Raw(), _ => 0, StringComparer.Ordinal);
            foreach (var r in Load().Reminders) counts[r.State(now).Raw()]++;
            var running = appRunning();
            var (claude, codex) = Launch.SetupStatus(env);
            var label = version.Length == 0 ? "unknown" : version;
            var storePath = store.Path ?? "(memory)";
            if (asJson)
                return Output(Json.Object(("version", label), ("cli_on_path", path is not null), ("cli_path", path),
                    ("app_running", running), ("store", storePath), ("counts", Json.Map(counts, n => n)),
                    ("claude_skill", claude), ("codex_note", codex)));
            return string.Join('\n',
                $"Agent Reminders {label}",
                $@"agent-reminders on PATH: {path ?? @"no (use %LOCALAPPDATA%\Programs\AgentReminders\bin\agent-reminders.exe)"}",
                $"app running: {(running ? "yes" : "no")}",
                $"store: {storePath}",
                $"reminders: {string.Join(", ", counts.Select(x => $"{x.Value} {x.Key}"))}",
                $"Claude Code skill: {(claude ? "installed" : "not installed")}",
                $"Codex AGENTS.md note: {(codex ? "installed" : "not installed")}");
        }

        private static readonly ReminderState[] ReminderStates =
            [ReminderState.Due, ReminderState.Upcoming, ReminderState.Snoozed, ReminderState.Done, ReminderState.Dismissed, ReminderState.Expired];

        private static string? CliOnPath(IReadOnlyDictionary<string, string> env)
        {
            foreach (var folder in (env.GetValueOrDefault("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var path = Path.Combine(folder, "agent-reminders.exe");
                if (OperatingSystem.IsWindows() ? File.Exists(path) : Executable(path)) return path;
            }
            return null;
        }

        private static bool Executable(string path)
        {
            if (OperatingSystem.IsWindows() || !File.Exists(path)) return false;
            const UnixFileMode executeBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & executeBits) != 0;
        }

        private ReminderFile Load()
        {
            var file = store.Load();
            CheckStore();
            return file;
        }

        private Reminder Mutate(Func<ReminderFile, Reminder> body)
        {
            // Once committed, the response can still identify the change if settings were unreadable.
            mutating = true;
            try { mutationSettings = settingsSnapshot.Value; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecodeException or TimeoutException) { }
            ValueList<Reminder> before = [], after = [];
            var saved = store.Mutate(file =>
            {
                before = file.Reminders;
                var result = body(file);
                after = file.Reminders;
                return result;
            });
            CheckStore();
            if (saved is null) throw new Failure("nothing was changed");
            if (ReminderNotices.HistoryPath(store.Path) is { } path)
            {
                var history = new NoticeHistory(path);
                foreach (var change in ReminderNotices.Steps(before, after, ReminderNotices.Origin.Cli, now, AgentSession?.Kind))
                    ReminderNotices.Record(history, change, synchronously: true);
            }
            return saved;
        }

        private void CheckStore()
        {
            if (store.Busy is not null) throw new Failure(Blocked(store));
            if (store.Failure is { } failure) throw new Failure(failure);
        }

        /// <summary>One operation under the store lock. Refusals use the full reminder id.</summary>
        private Reminder Change(string id, Func<Reminder, Reminder> operation) => Mutate(file =>
        {
            var i = Index(id, file);
            var rows = file.Reminders.ToList();
            try { rows[i] = operation(rows[i]); }
            catch (Reminder.Refusal e) { throw new Failure($"{rows[i].Id}: {e.Message}"); }
            Dictionary<string, string> successors = [];
            Reminder.FollowSeries(rows, now, calendar, successors: successors);
            foreach (var (child, parent) in successors) file.Runs = file.Runs.Follow(child, parent);
            file.Reminders = rows.ToValueList();
            return rows[i];
        });

        private static int Index(string id, ReminderFile file)
        {
            var key = id.ToLowerInvariant();
            if (Text.Count(key) < 4) throw new Usage("an id needs at least 4 characters");
            var matches = new List<int>();
            for (var i = 0; i < file.Reminders.Count; i++)
            {
                var candidate = file.Reminders[i].Id;
                if (candidate == key) return i;
                if (candidate.StartsWith(key, StringComparison.Ordinal)) matches.Add(i);
            }
            if (matches.Count > 1)
                throw new Failure($"id {id} is ambiguous: {string.Join(", ", matches.Select(i => file.Reminders[i].Id))}");
            if (matches.Count == 0) throw new Failure($"no reminder {id}");
            return matches[0];
        }

        private DateTimeOffset? Time(Options o)
        {
            Exclusive(o, "in", "at", "from");
            try
            {
                if (o.Value("in") is { } duration) return now.Plus(When.Duration(duration));
                if (o.Value("at") is { } at) return When.Date(at, now, calendar);
                if (o.Value("from") is { } from) return When.Date(DateAlone().IsMatch(from) ? from + " 00:00" : from, now, calendar);
                return null;
            }
            catch (When.Invalid e) { throw new Usage(e.Message); }
        }

        private static AgentKind ParseAgent(string raw) =>
            RawValue.Parse<AgentKind>(raw) ?? throw new Usage("--agent takes claude or codex");

        private Reminder Apply(Options o, Reminder r, bool adding, string? promptInput = null, string? commandInput = null)
        {
            if (o.Value("title") is { } title)
            {
                r = r with { Title = Reminder.CleanTitle(title) };
                if (r.Title.Length == 0) throw new Usage("--title is empty");
            }
            if (o.Value("notes") is { } notes) r = r with { Notes = Reminder.CleanNotes(notes) };
            foreach (var (name, max) in new[] { ("session-name", Reminder.SessionNameMax), ("subject", Reminder.SubjectMax) })
            {
                if (o.Value(name) is not { } raw) continue;
                var value = Reminder.CleanOrigin(raw, max) ?? throw new Usage($"--{name} is empty");
                r = name == "subject" ? r with { Subject = value } : r with { SessionName = value };
            }
            r = ApplyRepeat(o, r, adding);
            var action = Exclusive(o, "resume-self", "resume", "new-session", "remind-only", "run", "run-file");
            var before = (r.Action, r.Agent, r.SessionID);
            if (o.Value("agent") is { } agent) r = r with { Agent = ParseAgent(agent) };
            switch (action)
            {
                case "resume-self":
                    var own = SelfSession ?? throw new Usage("--resume-self works only inside Claude Code; pass --resume " +
                        (AgentSession is { Kind: AgentKind.Codex, Id: var thread } ? $"{thread} --agent codex to come back to this Codex session" : "<session-id>"));
                    if ((o.Value("agent") ?? "claude") != "claude")
                        throw new Usage("--resume-self resumes this Claude Code session; it takes no --agent codex");
                    CheckSession(own);
                    r = r with { Action = ReminderAction.Resume, Agent = AgentKind.Claude, SessionID = own };
                    break;
                case "resume":
                    var id = o.Value("resume") ?? "";
                    CheckSession(id);
                    r = r with { Action = ReminderAction.Resume, SessionID = id };
                    break;
                case "new-session": r = r with { Action = ReminderAction.New, SessionID = null }; break;
                case "remind-only":
                    r = r with { Action = ReminderAction.Remind, SessionID = null, Prompt = "", CloseWhenDone = false, Auto = false };
                    break;
                case "run":
                case "run-file":
                    var command = commandInput ?? ReadText(o, "run", "run-file", Reminder.CommandMaxBytes, "command", "8 KB", command: true);
                    if (Reminder.CommandProblem(command) is { } problem) throw new Usage(problem.ToLowerInvariant());
                    r = r with { Action = ReminderAction.Command, Command = command, SessionID = null, Prompt = "", CloseWhenDone = false };
                    break;
            }
            if (r.Action != ReminderAction.Command) r = r with { Command = "" };
            if (o.Value("push") is { } push)
            {
                if (push is not ("on" or "off")) throw new Usage($"--push takes on or off, not '{push}'");
                r = r with { Push = push == "on" };
            }
            if (o.Has("prompt") || o.Has("prompt-file"))
            {
                if (r.Action is not (ReminderAction.Resume or ReminderAction.New))
                    throw new Usage("--prompt needs --resume-self, --resume or --new-session");
                r = r with { Prompt = promptInput ?? ReadText(o, "prompt", "prompt-file", Reminder.PromptMaxBytes, "prompt", "32 KB") };
            }
            if (o.Value("cwd") is { } path)
            {
                try { r = r with { Cwd = LaunchPlanner.Directory(Paths.FromGitBash(path), Home) }; }
                catch (LaunchError) { throw new Usage(LaunchError.BadWorkingDirectory(path).Message); }
            }
            var actionChanged = adding || before != (r.Action, r.Agent, r.SessionID);
            if (actionChanged) r = r with { ConfigDir = null };
            if (r.Action == ReminderAction.Resume && r.Agent == AgentKind.Claude && actionChanged && r.SessionID is { } session)
            {
                // Claude resumes from the launch folder and config folder recorded by the transcript.
                var transcript = Launch.TranscriptPath(session, env)
                    ?? throw new Failure($"no Claude Code transcript for session {session}; check the id, or use --new-session");
                if (env.GetValueOrDefault("CLAUDE_CONFIG_DIR") is { } config && Launch.ConfigDir(config, Home) is { } dir
                    && !SameFolder(dir, Path.Combine(Home, ".claude")) && InsideFolder(transcript, Path.Combine(dir, "projects")))
                    r = r with { ConfigDir = dir };
                if (!o.Has("cwd") && Launch.LaunchDirectory(session, env) is { } launched) r = r with { Cwd = launched };
            }
            if (o.Has("auto") && o.Has("no-auto")) throw new Usage("use --auto or --no-auto, not both");
            if (o.Has("auto")) r = r with { Auto = true };
            if (o.Has("no-auto")) r = r with { Auto = false };
            if (r.Auto && r.Action == ReminderAction.Remind)
                throw new Usage("--auto needs an action: --resume-self, --resume, --new-session or --run");
            if (o.Has("clear-late-rules")) r = r with { LateRules = [] };
            LateRule[] rules;
            try
            {
                rules = o.LateRules.Select(pair =>
                {
                    var rule = LateRule.Parse(pair.Duration, pair.Then);
                    return rule.Then == LateRule.Kind.Command ? rule with { Text = NormalizeCommand(rule.Text) } : rule;
                }).ToArray();
            }
            catch (When.Invalid e) { throw new Usage(e.Message); }
            var durations = rules.Select(rule => rule.After).ToHashSet();
            if (durations.Count != rules.Length) throw new Usage("two --if-late rules have the same duration");
            r = r with { LateRules = r.LateRules.Where(rule => !durations.Contains(rule.After)).Concat(rules).OrderBy(rule => rule.After).ToValueList() };
            var needsFolder = r.Action != ReminderAction.Remind || r.LateRules.Any(rule => rule.Then == LateRule.Kind.Command);
            if (needsFolder && r.Cwd is null) r = r with { Cwd = Here };
            if (o.Has("close-when-done") && o.Has("no-close-when-done"))
                throw new Usage("use --close-when-done or --no-close-when-done, not both");
            if (o.Has("close-when-done"))
            {
                if (r.Action == ReminderAction.Command) throw new Usage("--close-when-done is for a session; a command ends by itself");
                r = r with { CloseWhenDone = true };
            }
            if (o.Has("no-close-when-done")) r = r with { CloseWhenDone = false };
            return r;
        }

        private Reminder ApplyRepeat(Options o, Reminder r, bool adding)
        {
            Exclusive(o, "every", "cron", "no-repeat");
            var series = r.Repeating;
            try
            {
                if (o.Value("every") is { } every) series = new Repeat(Repeat.Every(every), series?.Until, series?.Left);
                if (o.Value("cron") is { } cron) series = new Repeat(new Repeat.Rule.Cron(new Cron(cron)), series?.Until, series?.Left);
            }
            catch (When.Invalid e) { throw new Usage(e.Message); }
            if (o.Has("no-repeat")) series = null;
            if (o.Has("until") || o.Has("times"))
            {
                if (series is null) throw new Usage("--until and --times need --every or --cron");
                if (o.Value("until") is { } until)
                {
                    try { series = series with { Until = When.Date(DateAlone().IsMatch(until) ? until + " 23:59" : until, now, calendar) }; }
                    catch (When.Invalid e) { throw new Usage("--until: " + e.Message); }
                }
                if (o.Value("times") is { } times)
                {
                    if (!int.TryParse(times, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
                        || times.Contains('\0') || n is < 1 or > Repeat.MaxTimes)
                        throw new Usage($"--times takes 1 to {Repeat.MaxTimes}, not '{times}'");
                    series = series with { Left = n - 1 };
                }
            }
            var start = Time(o);
            var due = r.DueAt;
            if (series?.Schedule is Repeat.Rule.Cron rule && (o.Has("cron") || start is not null))
                due = rule.Schedule.Next(start?.Plus(-1) ?? now, calendar) ?? throw new Usage($"--cron {rule.Schedule.Text} never matches");
            else if (start is { } at) due = at;
            else if (adding && series?.Next(now, now, calendar) is { } first) due = first;
            if (series?.Until is { } end && (adding ? due : due.WholeSecond()) > end)
                throw new Usage("the first one is after --until");
            return r with { Repeating = series, DueAt = due };
        }

        private static string? Exclusive(Options o, params string[] names)
        {
            var used = names.Where(o.Has).ToArray();
            if (used.Length > 1) throw new Usage($"use only one of --{string.Join(", --", used)}");
            return used.FirstOrDefault();
        }

        private static void CheckSession(string session)
        {
            if (!LaunchPlanner.IsValidSessionID(session)) throw new Usage(LaunchError.BadSessionID().Message);
        }

        private static readonly UTF8Encoding Utf8 = new(false, true);
        private static readonly UnicodeEncoding Utf16LE = new(false, false, true);
        private static readonly UnicodeEncoding Utf16BE = new(true, false, true);

        /// <summary>Text bounded by the number of bytes it takes in UTF-8. Only commands normalize line endings.</summary>
        private string ReadText(Options o, string inline, string file, int maxBytes, string what, string size, bool command = false)
        {
            if (o.Has(inline) && o.Has(file)) throw new Usage($"use --{inline} or --{file}, not both");
            var text = o.Value(inline);
            if (text is null)
            {
                var path = o.Value(file)!;
                // In the largest Windows encoding, a single normalized newline takes four input bytes.
                var rawLimit = command ? maxBytes * 2 : maxBytes;
                var buffer = path == "-" ? stdin() : ReadInputFile(path, file, rawLimit * 2 + 3);
                ReadOnlySpan<byte> data = buffer;
                if (data.StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 }) || data.StartsWith(new byte[] { 0, 0, 0xFE, 0xFF }))
                    throw new Usage($"the {what} is not UTF-8 text");
                Encoding encoding = Utf8;
                if (data.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) data = data[3..];
                else if (data.StartsWith(new byte[] { 0xFF, 0xFE })) { encoding = Utf16LE; data = data[2..]; }
                else if (data.StartsWith(new byte[] { 0xFE, 0xFF })) { encoding = Utf16BE; data = data[2..]; }
                if (data.Length > (encoding == Utf8 ? rawLimit : rawLimit * 2)) throw new Usage($"the {what} is longer than {size}");
                try { text = encoding.GetString(data); }
                catch (DecoderFallbackException) { throw new Usage($"the {what} is not UTF-8 text"); }
            }
            if (command) text = NormalizeCommand(text);
            if (Utf8.GetByteCount(text) > maxBytes) throw new Usage($"the {what} is longer than {size}");
            if (Text.Trim(text).Length == 0) throw new Usage($"the {what} is empty");
            return text;
        }

        private byte[] ReadInputFile(string path, string option, int limit)
        {
            try
            {
                using var stream = Files.Open(LaunchPlanner.Expand(Paths.FromGitBash(path), Home));
                var data = new byte[limit];
                var count = stream.ReadAtLeast(data, limit, false);
                return data[..count];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new Usage($"can't read --{option} {path}");
            }
        }

        private LateRule? RuleNow(Reminder r)
        {
            if (r.Status != ReminderStatus.Scheduled) return null;
            if (r.Lateness is { } lateness) return r.LateRule(lateness);
            return r.State(now) == ReminderState.Due ? r.LateRule(now.Since(r.FireAt)) : null;
        }

        private IEnumerable<string> Warnings(Reminder r, bool? running)
        {
            if (running == false) yield return NotRunningWarning;
            if (ReportSettings is not { } saved) yield break;
            if (r.Auto && !saved.AllowAutomaticRuns) yield return AutomaticOffWarning;
            if (r.Push == true && !saved.PhoneReady) yield return PhoneOffWarning;
        }

        private string? LogPath(Reminder r) =>
            r.LastLogName is { } name && store.RunsDirectory is { } runs ? Path.Combine(runs, name) : null;

        private string Phrase(Reminder r) => r.Action switch
        {
            ReminderAction.Resume => r.SessionID == SelfSession ? "resume this session" : $"resume {r.Agent.Title()} session {Text.Prefix(r.SessionID ?? "", 8)}",
            ReminderAction.New => $"start a new {r.Agent.Title()} session in {ShortFolder(r.Cwd ?? "")}",
            ReminderAction.Command => $"run a command in {ShortFolder(r.Cwd ?? "")}",
            _ => "remind you",
        };

        private string ShortFolder(string folder)
        {
            var home = Path.TrimEndingDirectorySeparator(Home);
            if (!InsideFolder(folder, home)) return folder;
            var start = Path.EndsInDirectorySeparator(home) ? home.Length - 1 : home.Length;
            return "~" + folder[start..];
        }

        private static bool SameFolder(string a, string b) => OperatingSystem.IsWindows()
            ? Paths.Same(a, b) : Path.TrimEndingDirectorySeparator(a) == Path.TrimEndingDirectorySeparator(b);

        private static bool InsideFolder(string path, string folder) => OperatingSystem.IsWindows()
            ? !Paths.Same(path, folder) && Paths.Inside(path, folder)
            : path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + "/", StringComparison.Ordinal);

        private string Label(DateTimeOffset date) => Remind.Label(date, now, calendar, culture);

        private JsonObject Item(Reminder r, bool full = false, bool? running = null, bool warnAutomatic = false)
        {
            var warnings = string.Join(' ', Warnings(r, running).Where(w => running is not null || warnAutomatic || w == NotRunningWarning));
            return Json.Object(
                ("id", r.Id), ("title", r.Title), ("state", r.State(now).Raw()), ("due_at", r.DueAt.Iso()), ("snoozed_until", r.SnoozedUntil?.Iso()),
                ("fires_in", r.Status == ReminderStatus.Scheduled ? When.FiresIn(r.FireAt, now) : null),
                ("action", r.Action.Raw()), ("agent", r.Agent.Raw()), ("session", r.SessionID), ("cwd", r.Cwd),
                ("close_when_done", r.CloseWhenDone), ("notes", Present(r.Notes)), ("prompt", full ? Present(r.Prompt) : null),
                ("created_at", r.CreatedAt.Iso()), ("created_by", r.CreatedBy), ("closed_at", r.ClosedAt?.Iso()),
                ("closed_by", r.ClosedAt is null ? null : r.ClosedBy), ("launched_at", r.LaunchedAt?.Iso()),
                ("launched_session", r.LaunchedSessionID), ("app_running", running), ("warning", Present(warnings)), ("auto", r.Auto),
                ("command", full ? Present(r.Command) : null), ("late_rules", r.LateRules.Count == 0 ? null : Json.Array(r.LateRules.Select(LateRuleOutput))),
                ("late_rule_now", LateRuleOutput(RuleNow(r))), ("last_run_at", r.LastRunAt?.Iso()), ("exit_status", r.ExitStatus), ("output_log", LogPath(r)),
                ("push", r.Push == true), ("sends_to_phone", ReportSettings?.Pushes(r)), ("session_name", r.SessionName), ("subject", r.Subject),
                ("session_id", r.OriginSessionID), ("origin_cwd", r.OriginCwd), ("origin_agent", r.OriginAgent?.Raw()),
                ("agent_state", r.AgentPhase?.Raw()), ("automatic_run_at", r.AutomaticRunAt?.Iso()), ("seen_at", r.SeenAt?.Iso()),
                ("agent_done_at", r.AgentDoneAt?.Iso()), ("agent_by", r.AgentBy), ("agent_note", r.AgentNote),
                ("repeat_every", r.Repeating?.EveryText), ("repeat_cron", r.Repeating?.CronText), ("repeat_until", r.Repeating?.Until?.Iso()),
                ("repeat_left", r.Repeating?.Left));
        }

        private static string? Present(string text) => text.Length == 0 ? null : text;

        private static JsonObject? LateRuleOutput(LateRule? rule) => rule is null ? null
            : Json.Object(("after", LateRule.DurationText(rule.After)), ("after_seconds", (long)rule.After), ("then", rule.ThenText));

        private static string Output(JsonNode value) => Json.Write(value, JsonStyle.Live);

        [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant)]
        private static partial Regex DateAlone();
    }
}

internal static class AppPresence
{
    internal static string Name(string folder)
    {
        var key = Paths.Key(AppHome.Resolved(folder));
        return "AgentReminders-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    internal static bool Running(string folder)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            if (!Mutex.TryOpenExisting(Shared(folder), out var mutex)) return false;
            mutex.Dispose();
        }
        catch (UnauthorizedAccessException) { }  // It is there, but a sandbox may not open it.
        return true;
    }

    /// <summary>For every Windows session of this user: a command can come from another one (ssh, a service).</summary>
    internal static string Shared(string folder) => @"Global\" + Name(folder);

    /// <summary>Held while the app runs. Null: another session's copy holds it, and this one has no right to it.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static Mutex? Show(string folder)
    {
        try { return new Mutex(false, Shared(folder)); }
        catch (UnauthorizedAccessException) { return null; }
    }
}
