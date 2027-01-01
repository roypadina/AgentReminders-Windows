using System.Text.RegularExpressions;

namespace AgentReminders;

internal sealed class LaunchError : Exception, IEquatable<LaunchError>
{
    internal enum Kinds { BadWorkingDirectory, BadSessionID, EmptyCustomCommand, FolderGone, SessionGone, NotInstalled, NothingToLaunch, BadCommand, ClaudeOnly }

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

    public bool Equals(LaunchError? other) => other is not null && Kind == other.Kind && Detail == other.Detail;
    public override bool Equals(object? obj) => Equals(obj as LaunchError);
    public override int GetHashCode() => HashCode.Combine(Kind, Detail);
}

internal static partial class LaunchPlanner
{
    /// <summary>A leading '-' would make this an agent option.</summary>
    internal static bool IsValidSessionID(string id) => SessionForm().IsMatch(id);

    internal static string Expand(string raw, string home) => Paths.Expand(Text.TrimSpaces(raw), home);

    /// <summary>Absolute, existing, no '..' segment, after '~' expansion.</summary>
    internal static string Directory(string raw, string home)
    {
        var path = Expand(raw, home);
        if (!Paths.IsAbsolute(path) || Paths.Parts(path).Contains("..") || !System.IO.Directory.Exists(path))
            throw LaunchError.BadWorkingDirectory(path);
        return OperatingSystem.IsWindows() ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : path;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SessionForm();
}
