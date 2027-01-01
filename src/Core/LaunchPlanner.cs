using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentReminders;

internal sealed class LaunchError : Exception, IEquatable<LaunchError>
{
    internal enum Kinds { BadWorkingDirectory, BadSessionID, EmptyCustomCommand, FolderGone, SessionGone, NotInstalled, NothingToLaunch, BadCommand, ClaudeOnly, ProgramNotFound, UnsafeCommand, UnsafeFolder, TooLong }

    internal Kinds Kind { get; }
    internal string Detail { get; }
    internal bool OffersNewSession => Kind is Kinds.FolderGone or Kinds.SessionGone;

    private LaunchError(Kinds kind, string detail, string message) : base(message) => (Kind, Detail) = (kind, detail);

    internal static LaunchError BadWorkingDirectory(string path) => new(Kinds.BadWorkingDirectory, path, $"Working directory is not an existing folder: {path}");
    internal static LaunchError BadSessionID() => new(Kinds.BadSessionID, "", "Session id must start with a letter or digit and may only contain letters, digits, '.', '_' and '-' (at most 128)");
    internal static LaunchError EmptyCustomCommand() => new(Kinds.EmptyCustomCommand, "", "The custom command is empty or has no {script}");
    internal static LaunchError FolderGone(string path) => new(Kinds.FolderGone, path, $"The folder is gone: {path}");
    internal static LaunchError SessionGone(string id) => new(Kinds.SessionGone, id, $"The session's transcript is gone: {id}");
    internal static LaunchError NotInstalled(string app) => new(Kinds.NotInstalled, app, $"{app} is not installed; choose another app in Settings › Sessions");
    internal static LaunchError NothingToLaunch() => new(Kinds.NothingToLaunch, "", "This reminder only reminds; there is nothing to launch");
    internal static LaunchError BadCommand(string problem) => new(Kinds.BadCommand, problem, problem);
    internal static LaunchError ClaudeOnly(string app) => new(Kinds.ClaudeOnly, app, $"{app} opens Claude sessions only; choose a terminal for Codex in Settings › Sessions");

    internal static LaunchError ProgramNotFound(string program) => new(Kinds.ProgramNotFound, program, $"{program} was not found in PATH");
    internal static LaunchError UnsafeCommand(string program, bool shell = false) => new(Kinds.UnsafeCommand, program, $"{program} {(shell ? "hands its arguments to a shell" : "is a script")}: it can't take the prompt safely. Use the program itself (.exe) as the command");
    internal static LaunchError UnsafeFolder(string path) => new(Kinds.UnsafeFolder, path, $"The folder's name can't go into this command line: {path}. A shell would read a part of it as a command. Take {{cwd}} out of the custom command, or open it with another terminal");
    internal static LaunchError TooLong(int length) => new(Kinds.TooLong, length.ToString(CultureInfo.InvariantCulture), $"The command line would have {length} characters; Windows takes {LaunchPlanner.MaxLine}. Shorten the prompt");

    public bool Equals(LaunchError? other) => other is not null && Kind == other.Kind && Detail == other.Detail;
    public override bool Equals(object? obj) => Equals(obj as LaunchError);
    public override int GetHashCode() => HashCode.Combine(Kind, Detail);
}

internal static partial class LaunchPlanner
{
    /// <summary>A leading '-' would make this an agent option.</summary>
    internal static bool IsValidSessionID(string id) => SessionForm().IsMatch(id);

    internal static string Expand(string raw, string home) => Paths.FromGitBash(Paths.Expand(Text.TrimSpaces(raw), home));

    /// <summary>Absolute, existing, no '..' segment, after '~' expansion.</summary>
    internal static string Directory(string raw, string home, Func<string, bool>? exists = null)
    {
        var path = Expand(raw, home);
        if (!Paths.IsAbsolute(path) || Paths.Parts(path).Contains("..") || !(exists ?? System.IO.Directory.Exists)(path))
            throw LaunchError.BadWorkingDirectory(path);
        return OperatingSystem.IsWindows() ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : path;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SessionForm();
}

/// <summary>A program and its arguments. The full prompt is saved separately; it never goes into a shell line.</summary>
internal sealed record LaunchPlan(string RunID, string Cwd, string Title, string PromptText, string PromptPath, ValueList<string> Command,
    ValueList<string> Arguments, Launcher Launcher, ValueList<string> CustomLine)
{
    internal OpenFocus Focus { get; init; } = OpenFocus.Show;
    internal string? NewSessionID { get; init; }
    internal string? ConfigDir { get; init; }
    internal string? CustomTemplate { get; init; }
    internal string? SessionID { get; init; }
    internal string LaunchLine => Launcher == Launcher.Vscode
        ? "Claude Code extension: " + (SessionID is { } id ? $"resume {id}" : "new session") + ", prompt in the link"
        : CommandLine.Join([.. Command, .. Arguments, "<prompt>"]);

    internal ValueList<string> Line(string prompt)
    {
        var argument = prompt.Replace("\0", "", StringComparison.Ordinal).TrimEnd('\n');
        if (argument.StartsWith('-')) argument = "\n" + argument;
        ValueList<string> line = [.. Command, .. Arguments, argument];
        if (CommandLine.Join(line).Length <= LaunchPlanner.MaxLine) return line;
        line = [.. Command, .. Arguments, $"Agent Reminders: a reminder you set is due. Read {PromptPath} and act on it."];
        var length = CommandLine.Join(line).Length;
        return length <= LaunchPlanner.MaxLine ? line : throw LaunchError.TooLong(length);
    }

    internal JsonObject ToJson() => Json.Object(("runID", RunID), ("cwd", Cwd), ("title", Title), ("promptPath", PromptPath),
        ("command", Json.Array(Command)), ("arguments", Json.Array(Arguments)), ("configDir", ConfigDir));

    internal static LaunchPlan FromJson(JsonNode? node)
    {
        var data = Json.Object(node);
        return new(data.Need("runID", Json.Text), data.Need("cwd", Json.Text), data.Need("title", Json.Text), "",
            data.Need("promptPath", Json.Text), data.Need("command", node => Json.List(node, Json.Text)),
            data.Need("arguments", node => Json.List(node, Json.Text)), Launcher.Powershell, [])
        { ConfigDir = data.Read("configDir", Json.Text) };
    }
}

internal static partial class LaunchPlanner
{
    internal const int MaxLine = 32_000;
    internal const int VscodePromptMax = 8_000;
    internal const int VscodeLinkMax = 30_000;

    private static readonly string[] AgentVariables = ["CLAUDE", "SESSIONHOPPER_", "CODEX_", "AGENTCTL_", "GHOSTEX_", "ZMX_", "CMUX_",
        "AI_AGENT", "GITHUB_", "GH_", "ANTHROPIC_", "OPENAI_", "NPM_CONFIG", "AGENT_REMINDERS_"];
    private static readonly string[] CredentialNames = ["TOKEN", "SECRET", "PASSWORD", "PASSWD", "API_KEY", "APIKEY", "ACCESS_KEY", "CREDENTIAL"];

    internal static Dictionary<string, string> LaunchEnvironment(IReadOnlyDictionary<string, string> env) => env
        .Where(x => !AgentVariables.Any(prefix => x.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            && !CredentialNames.Any(part => x.Key.Contains(part, StringComparison.OrdinalIgnoreCase)))
        .ToDictionary(x => x.Key, x => x.Value, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static string? NewSessionID(Reminder r) =>
        r.Action == ReminderAction.New && r.Agent == AgentKind.Claude ? Guid.NewGuid().ToString("D") : null;

    internal static void Preflight(Reminder r, IReadOnlyDictionary<string, string> env)
    {
        if (r.Action != ReminderAction.Resume || r.Agent != AgentKind.Claude || r.SessionID is not { } session) return;
        if (r.ConfigDir is { } raw)
        {
            var dir = ConfigDir(raw, Paths.Home(env));
            if (dir is null || ClaudeSessions.TranscriptIn(session, Path.Combine(dir, "projects")) is null)
                throw LaunchError.SessionGone(session);
        }
        else if (ClaudeSessions.ProjectDirectories(env).Count > 0 && ClaudeSessions.TranscriptPath(session, env) is null)
            throw LaunchError.SessionGone(session);
    }

    internal static string? ConfigDir(string raw, string home)
    {
        try { return Directory(raw, home); }
        catch (LaunchError) { return null; }
    }

    internal static (Reminder Reminder, string Unavailable)? Fallback(Reminder r, LaunchError after, string home) => after.Kind switch
    {
        LaunchError.Kinds.SessionGone => (r with { Action = ReminderAction.New },
            $"The session that set this reminder ({after.Detail}) was no longer available, so this is a new session."),
        LaunchError.Kinds.FolderGone => (r with { Action = ReminderAction.New, Cwd = home },
            $"The folder this reminder was for ({after.Detail}) no longer exists, so this session started in the home folder."),
        _ => null,
    };

    internal static (string Cwd, string Command) CommandPlan(Reminder r, string home)
    {
        if (Reminder.CommandProblem(r.Command) is { } problem) throw LaunchError.BadCommand(problem);
        return (Directory(r.Cwd ?? "", home), r.Command);
    }

    internal static LaunchPlan Plan(Reminder r, LaunchSettings settings, string runID, string runsDir, string home,
        string? newSessionID, DateTimeOffset now, Func<Launcher, bool>? installed = null, string? unavailable = null,
        bool automatic = false, TimeZoneInfo? timeZone = null, IReadOnlyDictionary<string, string>? env = null)
    {
        if (r.Action is not (ReminderAction.Resume or ReminderAction.New)) throw LaunchError.NothingToLaunch();
        var launcher = settings.Launcher;
        if (installed?.Invoke(launcher) == false) throw LaunchError.NotInstalled(launcher.Title());
        if (launcher == Launcher.Vscode && r.Agent != AgentKind.Claude) throw LaunchError.ClaudeOnly("VS Code");
        var session = r.Action == ReminderAction.Resume ? r.SessionID ?? "" : null;
        if (session is not null && !IsValidSessionID(session)) throw LaunchError.BadSessionID();
        var newSession = r.Action == ReminderAction.New && r.Agent == AgentKind.Claude && launcher != Launcher.Vscode ? newSessionID : null;
        if (newSession is not null && !Guid.TryParseExact(newSession, "D", out _)) throw LaunchError.BadSessionID();
        var cwd = ConfigDir(r.Cwd ?? "", home) ?? throw LaunchError.FolderGone(r.Cwd ?? "");
        // Preview IDs do not have to be UUIDs. The actual runner accepts only its generated UUIDs.
        if (!IsValidSessionID(runID)) throw LaunchError.BadSessionID();
        var title = PromptTemplate.Clean($"Agent Reminders: {r.Title}", 200);
        var promptPath = AgentRun.PromptPath(runsDir, runID);
        var text = PromptText(r, settings, now, unavailable, automatic, timeZone);
        var config = session is not null && r.Agent == AgentKind.Claude && r.ConfigDir is { } raw ? ConfigDir(raw, home) : null;
        var (command, arguments) = AgentCommand(r, settings, session, newSession);
        if (launcher == Launcher.Vscode) (command, arguments) = ([], []);
        else if (env is not null) command = AgentProgram.Find(command, env, cwd);
        var custom = launcher == Launcher.Custom ? Custom(settings.CustomCommand, runID, cwd, title, promptPath, env) : [];
        var plan = new LaunchPlan(runID, cwd, title, text, promptPath, command, arguments, launcher, custom)
        {
            Focus = settings.Focus(automatic), NewSessionID = newSession, ConfigDir = config, SessionID = session,
            CustomTemplate = launcher == Launcher.Custom ? settings.CustomCommand : null,
        };
        if (launcher != Launcher.Vscode) _ = plan.Line(text);
        return plan;
    }

    internal static ValueList<string> Custom(string template, string runID, string cwd, string title, string promptPath,
        IReadOnlyDictionary<string, string>? env, string? program = null)
    {
        const string scriptKey = "{script}";
        if (!template.Contains(scriptKey, StringComparison.Ordinal)) throw LaunchError.EmptyCustomCommand();
        var words = CommandLine.Split(Text.Trim(template));
        if (words[0] != scriptKey && words[0].Contains('{') && words[0].Contains('}'))
            throw LaunchError.UnsafeCommand(words[0]);
        // These read their arguments once more. A shell can stand inside a word: conhost.exe "cmd.exe /k …".
        var first = env is not null ? AgentProgram.Locate(words[0], env, cwd) : null;
        var real = first is null ? "" : AppHome.Resolved(first);
        var names = words.SelectMany(x => x.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Append(x))
            .Select(x => x.Trim('"', '\'')).Append(real);
        var shell = names.Any(x => AgentProgram.IsShell(x) || Path.GetFileNameWithoutExtension(x).Equals("ssh", StringComparison.OrdinalIgnoreCase));
        var script = AgentRun.Line(runID, program);
        if (shell)
        {
            if (template.Contains("{cwd}", StringComparison.Ordinal) && !SafeShellPath(cwd)) throw LaunchError.UnsafeFolder(cwd);
            if (!SafeShellPath(script[0])) throw LaunchError.UnsafeCommand(script[0], shell: true);
            if (template.Contains("{prompt_file}", StringComparison.Ordinal) && !SafeShellPath(promptPath))
                throw LaunchError.UnsafeCommand(promptPath, shell: true);
            title = string.Concat(title.EnumerateRunes().Where(rune => System.Text.Rune.IsLetterOrDigit(rune)
                || (rune.IsAscii && " -_.:".Contains((char)rune.Value))));
        }
        var values = new Dictionary<string, string> { ["script"] = CommandLine.Join(script), ["cwd"] = cwd, ["title"] = title, ["prompt_file"] = promptPath };
        if (AgentProgram.IsWindowsTerminal(real) || words.Any(AgentProgram.IsWindowsTerminal))
        {
            script = script.Select(TerminalLauncher.Escaped).ToValueList();
            foreach (var key in values.Keys.ToArray()) values[key] = TerminalLauncher.Escaped(values[key]);
        }
        return words.SelectMany(x => x == scriptKey ? script : [PromptTemplate.Render(x, values)]).ToValueList();
    }

    private static bool SafeShellPath(string path) => path.All(c => char.IsLetterOrDigit(c) || " \\/:._-".Contains(c));

    internal static string VscodeLink(string? session, string prompt, string promptPath)
    {
        var prefix = "vscode://anthropic.claude-code/open?" + (session is null ? "" : $"session={Uri.EscapeDataString(session)}&") + "prompt=";
        if (Text.Count(prompt) <= VscodePromptMax)
        {
            var full = prefix + Uri.EscapeDataString(prompt);
            if (full.Length < VscodeLinkMax) return full;
        }
        var note = $"\n\n[Cut here. The whole reminder is in {promptPath}]";
        var suffix = Uri.EscapeDataString(note);
        if (prefix.Length + suffix.Length >= VscodeLinkMax) suffix = Uri.EscapeDataString("\n\n[Cut here. Read the prompt file.]");
        var max = Math.Max(0, VscodePromptMax - Text.Count(note));
        // Size the encoded text, including the marker, without cutting a Unicode character or a percent escape.
        var low = 0;
        var high = max;
        while (low < high)
        {
            var mid = low + (high - low + 1) / 2;
            if (prefix.Length + Uri.EscapeDataString(Text.Prefix(prompt, mid)).Length + suffix.Length < VscodeLinkMax) low = mid;
            else high = mid - 1;
        }
        return prefix + Uri.EscapeDataString(Text.Prefix(prompt, low)) + suffix;
    }

    internal static string PromptText(Reminder r, LaunchSettings settings, DateTimeOffset now, string? unavailable = null,
        bool automatic = false, TimeZoneInfo? timeZone = null)
    {
        string Date(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, timeZone ?? TimeZoneInfo.Local).ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture);
        var parts = new List<string>
        {
            $"This is a reminder from Agent Reminders (a reminder app on this PC). {Who(r)} set it on {Date(r.CreatedAt)}\n" +
            $"for {Date(r.DueAt)}. It is now {Date(now)}." +
            (automatic ? "\nIt started by itself (set to run automatically): the user did not click it." : ""),
        };
        if (unavailable is not null) parts.Add(unavailable);
        parts.Add($"Reminder: {r.Title}" + (r.Notes.Length == 0 ? "" : $"\n{r.Notes}"));
        parts.Add($"What to do:\n{r.Prompt}");
        parts.Add($"First, as soon as you read this, run `agent-reminders seen {r.Id} --note \"<a few words on what you will do>\"`: the user " +
            $"sees that you have it. When the work is finished, run `agent-reminders done {r.Id} --note \"<one line on the result>\"`.");
        parts.Add($"If this cannot be finished now, set a new reminder with `agent-reminders add` (see `agent-reminders setup guide`) instead of waiting, then run `agent-reminders done {r.Id}`.");
        if (r.CloseWhenDone) parts.Add(Text.Trim(settings.CloseInstruction) is { Length: > 0 } custom ? custom : BuiltInClose(settings.Launcher));
        return string.Join("\n\n", parts) + "\n";
    }

    internal static string BuiltInClose(Launcher launcher) =>
        "When you have finished, write a short summary of what you did, say that this window can be closed, and stop. Do not start other work.";

    private static string Who(Reminder r) => r.CreatedBy == "user" ? "The user"
        : r.Action == ReminderAction.Resume && r.CreatedBy == r.SessionID ? "You (this session)"
        : r.CreatedBy.Length > 8 && IsValidSessionID(r.CreatedBy) ? $"Agent session {r.CreatedBy[..8]}…"
        : $"An agent ({r.CreatedBy})";

    internal static (ValueList<string> Command, ValueList<string> Arguments) AgentCommand(Reminder r, LaunchSettings settings, string? session, string? newSession)
    {
        var own = Text.Trim(settings.Command(r.Agent));
        return (own.Length == 0 ? [r.Agent.Raw()] : CommandLine.Split(own).ToValueList(),
            newSession is not null ? ["--session-id", newSession] : session is null ? []
            : r.Agent == AgentKind.Claude ? ["--resume", session] : ["resume", session]);
    }
}
