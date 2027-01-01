using System.Text;

namespace AgentReminders;

/// <summary>The guide and instructions signed with this build. Installation is an explicit user action.</summary>
internal static class AgentSetup
{
    internal const string CliPath = @"%LOCALAPPDATA%\Programs\AgentReminders\bin\agent-reminders.exe";

    // The Mac's own words for both systems, so a skill or note is the same whichever computer wrote it.
    private const string MacPath = "/Applications/AgentReminders.app/Contents/MacOS/AgentReminders";

    internal const string Prompt = "Run `agent-reminders setup guide` and use it when I ask you to come back to something later. " +
        $"If the command is not on the PATH, use {MacPath} on a Mac or {CliPath} on Windows, with the same arguments.";

    internal static string Guide { get; } = ReadGuide();

    private static string ReadGuide()
    {
        using var stream = typeof(AgentSetup).Assembly.GetManifestResourceStream("agent-usage.md")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\r', '\n') + "\n\n" + CodexOnWindows;
    }

    /// <summary>Added to the guide that both systems share.</summary>
    internal const string CodexOnWindows = """
        ## Codex on Windows

        Codex's usual sandbox lets a command write only inside the workspace, and `agent-reminders` saves to
        `%LOCALAPPDATA%\AgentReminders`. Unless your permissions already allow that folder, ask the user for approval to run it
        outside the sandbox each time it changes something (every command but `list`, `show`, `setup guide` and `setup status`),
        and say why. After an `access denied` nothing was changed: ask for the approval and run the command again. Never change
        the sandbox settings or Codex's configuration yourself.

        To come back to this same session, use `--resume "$env:CODEX_THREAD_ID" --agent codex` (your own thread id), not
        `--resume-self`, which works only in Claude Code, and not `--new-session`.
        """;

    internal static string Skill { get; } = """
        ---
        name: agent-reminders
        description: Set, list and close reminders that bring this agent session back later, with the agent-reminders command (the Agent Reminders app in the Mac menu bar or the Windows system tray). Use when the user says "remind me", "come back to this in N days", "check again later", "follow up on" something, asks what reminders this session left, or pastes a Copy for Agent prompt.
        ---

        """ + "\n" + Guide + "\n";

    internal const string CodexStart = "<!-- agent-reminders:start -->", CodexEnd = "<!-- agent-reminders:end -->";

    internal static string CodexBlock { get; } = $"""
        {CodexStart}
        ## Agent Reminders reminders
        When the user asks you to come back to something later (remind me, check again in N days, follow up on), use the
        `agent-reminders` command: run `agent-reminders setup guide` first and follow it. Never set a reminder the user did not ask for.
        If `agent-reminders` is not on the PATH, use {MacPath} on a Mac or {CliPath} on Windows.
        On Windows it saves outside the workspace: unless you may write there, ask for approval to run it outside the sandbox when
        it changes a reminder, and never change the sandbox settings yourself. To come back to this session in Codex, use `--resume` with your own thread id
        (`CODEX_THREAD_ID`) and `--agent codex`; `--resume-self` works only in Claude Code.
        {CodexEnd}
        """;

    internal sealed class SetupError(string message) : Exception(message);

    internal static string ClaudeConfig(IReadOnlyDictionary<string, string> env) => Paths.FromGitBash(
        Paths.Variable(env, "CLAUDE_CONFIG_DIR") ?? Path.Combine(ClaudeSessions.AgentHome(env), ".claude"));
    internal static string CodexHome(IReadOnlyDictionary<string, string> env) => Paths.FromGitBash(
        Paths.Variable(env, "CODEX_HOME") ?? Path.Combine(ClaudeSessions.AgentHome(env), ".codex"));

    internal static string SkillFolder(string config) => Path.Combine(config, "skills", "agent-reminders");
    internal static string AgentsFile(string home) => Path.Combine(home, "AGENTS.md");

    internal static bool IsClaudeInstalled(string config) => File.Exists(Path.Combine(SkillFolder(config), "SKILL.md"));

    internal static void InstallClaude(string config)
    {
        RequireFolder(config, "Claude Code");
        var folder = SkillFolder(config);
        Files.MakeFolder(folder);
        Files.Write(Path.Combine(folder, "SKILL.md"), Encoding.UTF8.GetBytes(Skill));
    }

    internal static void UninstallClaude(string config)
    {
        var folder = SkillFolder(config);
        AppHome.Guard(folder);
        // A link to the user's own folder: only the link goes.
        if (new DirectoryInfo(folder).LinkTarget is not null)
        {
            Directory.Delete(folder);
            return;
        }
        if (!Files.Delete(Path.Combine(folder, "SKILL.md")))
            throw new SetupError($"The Claude Code skill in {folder} could not be removed");
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            Directory.Delete(folder);
    }

    internal static bool IsCodexInstalled(string home)
    {
        try { return BlockRange(ReadAgents(AgentsFile(home)), AgentsFile(home)) is not null; }
        catch (SetupError) { return false; }
    }

    internal static void InstallCodex(string home)
    {
        RequireFolder(home, "Codex");
        var original = AgentsFile(home);
        var file = AppHome.Resolved(original);
        if (new FileInfo(original).LinkTarget is not null && !File.Exists(file) && !Directory.Exists(file))
            throw new SetupError($"{original} is a symlink to a missing file; nothing was changed");
        var text = ReadAgents(file);
        var existing = BlockRange(text, file);
        RequireWritable(file);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var block = CodexBlock.Replace("\n", newline, StringComparison.Ordinal);
        var updated = existing is { } range
            ? text[..range.Start] + block + text[range.End..]
            : text + (text.Length == 0 || text.EndsWith(newline + newline, StringComparison.Ordinal) ? ""
                : text.EndsWith(newline, StringComparison.Ordinal) ? newline : newline + newline) + block + newline;
        Files.Write(file, Encoding.UTF8.GetBytes(updated));
    }

    internal static void UninstallCodex(string home)
    {
        var file = AppHome.Resolved(AgentsFile(home));
        var text = ReadAgents(file);
        if (BlockRange(text, file) is not { } range) return;
        RequireWritable(file);
        var after = NewlineAfter(text.AsSpan(range.End));
        var before = NewlineBefore(text.AsSpan(0, range.Start));
        var start = range.Start - before;
        if (before == 0 || NewlineBefore(text.AsSpan(0, start)) == 0) start = range.Start;
        var rest = text[..start] + text[(range.End + after)..];
        // Nothing else in it: it was made for this note. A link's target stays.
        if (rest.Length == 0 && Paths.Same(file, AgentsFile(home)) && Files.Delete(file)) return;
        Files.Write(file, Encoding.UTF8.GetBytes(rest));
    }

    private static int NewlineAfter(ReadOnlySpan<char> text) => text.StartsWith("\r\n", StringComparison.Ordinal) ? 2 : text.StartsWith("\n", StringComparison.Ordinal) ? 1 : 0;
    private static int NewlineBefore(ReadOnlySpan<char> text) => text.EndsWith("\r\n", StringComparison.Ordinal) ? 2 : text.EndsWith("\n", StringComparison.Ordinal) ? 1 : 0;

    private static string ReadAgents(string file)
    {
        try { return Files.Read(file) is { } bytes ? new UTF8Encoding(false, true).GetString(bytes) : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new SetupError($"{file} can't be read as UTF-8 text; nothing was changed");
        }
    }

    private static void RequireWritable(string file)
    {
        if (!File.Exists(file)) return;
        const UnixFileMode write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        if (File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly) ||
            (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & write) == 0))
            throw new SetupError($"{file} is read-only; nothing was changed");
        try { using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
        catch (UnauthorizedAccessException) { throw new SetupError($"{file} is read-only; nothing was changed"); }
    }

    private static (int Start, int End)? BlockRange(string text, string file)
    {
        var start = text.IndexOf(CodexStart, StringComparison.Ordinal);
        var end = text.IndexOf(CodexEnd, StringComparison.Ordinal);
        if (start < 0 && end < 0) return null;
        if (start < 0 || end < start + CodexStart.Length ||
            start != text.LastIndexOf(CodexStart, StringComparison.Ordinal) ||
            end != text.LastIndexOf(CodexEnd, StringComparison.Ordinal))
            throw new SetupError($"{file} has incomplete, duplicate or out-of-order Agent Reminders markers; nothing was changed");
        return (start, end + CodexEnd.Length);
    }

    private static void RequireFolder(string folder, string name)
    {
        if (!Directory.Exists(folder)) throw new SetupError($"{name}'s folder {folder} does not exist; is {name} installed?");
    }
}
