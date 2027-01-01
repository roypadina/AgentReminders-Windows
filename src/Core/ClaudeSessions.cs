using System.Text.Json.Nodes;

namespace AgentReminders;

/// <summary>What Claude Code's own files say about its sessions. `env` decides the folders: `CLAUDE_CONFIG_DIR` then `.claude` in the user profile.</summary>
internal static class ClaudeSessions
{
    internal const int MaxBytes = 256 * 1024;
    internal const int MaxLines = 20;

    internal static string? LaunchDirectory(string sessionID, IReadOnlyDictionary<string, string> env)
    {
        if (!LaunchPlanner.IsValidSessionID(sessionID)) return null;
        foreach (var path in TranscriptPaths(sessionID, env))
            if (Head(path).Cwd is { } cwd) return cwd;
        return null;
    }

    internal static string? TranscriptPath(string sessionID, IReadOnlyDictionary<string, string> env) =>
        LaunchPlanner.IsValidSessionID(sessionID) ? TranscriptPaths(sessionID, env).FirstOrDefault(path => File.Exists(path) || Directory.Exists(path)) : null;

    private static IEnumerable<string> TranscriptPaths(string sessionID, IReadOnlyDictionary<string, string> env) =>
        ProjectDirectories(env).SelectMany(projects => Entries(projects).Select(project => Path.Combine(project, sessionID + ".jsonl")));

    internal static ValueList<string> ProjectDirectories(IReadOnlyDictionary<string, string> env)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var projects = new List<string>();
        foreach (var config in DefaultConfigs(env))
        {
            var folder = Path.Combine(config, "projects");
            if (!Directory.Exists(folder)) continue;
            try
            {
                if (seen.Add(Paths.Key(AppHome.Resolved(folder)))) projects.Add(folder);
            }
            catch (Exception e) when (Unreadable(e)) { }
        }
        return projects.ToValueList();
    }

    private static IEnumerable<string> DefaultConfigs(IReadOnlyDictionary<string, string> env)
    {
        if (Paths.Variable(env, "CLAUDE_CONFIG_DIR") is { } config) yield return Paths.FromGitBash(config);
        yield return Path.Combine(AgentHome(env), ".claude");
    }

    internal static string? TranscriptIn(string sessionID, string projects) =>
        LaunchPlanner.IsValidSessionID(sessionID)
            ? Entries(projects).Select(project => Path.Combine(project, sessionID + ".jsonl")).FirstOrDefault(File.Exists)
            : null;

    internal static string AgentHome(IReadOnlyDictionary<string, string> env) =>
        OperatingSystem.IsWindows() ? Paths.Variable(env, "USERPROFILE") ?? Paths.Home(env) : Paths.Home(env);

    internal static string[] Entries(string folder)
    {
        try { return Directory.GetFileSystemEntries(folder); }
        catch (Exception e) when (Unreadable(e)) { return []; }
    }

    private static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException;

    internal sealed record RecentSession(string SessionID, string? Cwd, string? Title, DateTimeOffset ModifiedAt);

    internal static ValueList<RecentSession> Recent(IReadOnlyDictionary<string, string> env, int limit = 15)
    {
        var files = new List<(string Id, string Path, DateTimeOffset At)>();
        foreach (var projects in ProjectDirectories(env))
        foreach (var project in Entries(projects))
        foreach (var path in Entries(project))
        {
            if (!path.EndsWith(".jsonl", StringComparison.Ordinal)) continue;
            var id = Path.GetFileNameWithoutExtension(path);
            if (!LaunchPlanner.IsValidSessionID(id)) continue;
            try
            {
                var file = new FileInfo(path);
                if (file.Exists) files.Add((id, path, file.LastWriteTimeUtc));
            }
            catch (Exception e) when (Unreadable(e)) { }
        }
        return files.OrderByDescending(file => file.At).Take(limit).Select(file =>
        {
            var head = Head(file.Path);
            return new RecentSession(file.Id, head.Cwd, head.Title, file.At);
        }).ToValueList();
    }

    private static (string? Cwd, string? Title) Head(string path)
    {
        string? cwd = null, title = null;
        try
        {
            using var stream = Files.Open(path);
            var bytes = new byte[MaxBytes];
            var data = bytes.AsSpan(0, stream.ReadAtLeast(bytes, bytes.Length, false));
            for (var lines = 0; lines < MaxLines && !data.IsEmpty;)
            {
                var end = data.IndexOf((byte)'\n');
                var line = end < 0 ? data : data[..end];
                data = end < 0 ? [] : data[(end + 1)..];
                if (line.IsEmpty) continue;
                lines++;
                if (Json.TryParse(line) is not JsonObject parsed) continue;
                try
                {
                    var folder = parsed.Read("cwd", Json.Text);
                    var type = parsed.Read("type", Json.Text);
                    var summary = parsed.Read("summary", Json.Text);
                    if (cwd is null && folder is { Length: > 0 }) cwd = Paths.FromGitBash(folder);
                    if (title is null && type == "summary" && summary is { Length: > 0 }) title = PromptTemplate.Clean(summary, 120);
                }
                catch (DecodeException) { }
                if (cwd is not null && title is not null) break;
            }
        }
        catch (Exception e) when (Unreadable(e)) { }
        return (cwd, title);
    }
}
