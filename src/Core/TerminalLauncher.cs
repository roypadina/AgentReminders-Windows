using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AgentReminders;

internal interface ILauncher
{
    bool IsInstalled(Launcher launcher);
    Task<LaunchOutcome> Launch(LaunchPlan plan);
}

internal readonly record struct LaunchOutcome(string? Error, string Note = "", bool Doubt = false)
{
    internal void Deconstruct(out string? error, out string note) => (error, note) = (Error, Note);
}

/// <summary>Writes the run before opening a window. Only agent-run can confirm the agent started.</summary>
internal sealed class TerminalLauncher(string runsDir, string? program = null) : ILauncher
{
    private static readonly TimeSpan Keep = TimeSpan.FromDays(7), KeepWords = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan StartupWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WordsLimit = TimeSpan.FromSeconds(1);
    private static readonly string[] RunFiles = [".json", ".prompt.md", ".claimed", ".started", ".exit", ".error", ".words", ".lock"];
    private const string Unconfirmed = "The agent has not confirmed that it started. Check the terminal before trying again.";
    internal TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(15);
    internal Func<IReadOnlyDictionary<string, string>> UserEnvironment { get; init; } = AgentRun.UserEnvironment;

    public bool IsInstalled(Launcher launcher) => launcher switch
    {
        Launcher.Powershell or Launcher.Custom => true,
        Launcher.WindowsTerminal => WindowsTerminal(UserEnvironment()) is not null,
        Launcher.Vscode => Code(UserEnvironment()) is not null,
        _ => false,
    };

    public Task<LaunchOutcome> Launch(LaunchPlan plan) => Task.Run(async () =>
    {
        var outcome = await Open(plan);
        return outcome.Error is null && plan.Focus == OpenFocus.Keep && plan.Launcher == Launcher.Powershell
            ? outcome with { Note = " (not shown)" } : outcome;
    });

    private async Task<LaunchOutcome> Open(LaunchPlan plan)
    {
        if (AgentRun.Flaw(plan, plan.RunID, runsDir) is { } flaw) return new($"Couldn't write the run files: {flaw}");
        var env = new Dictionary<string, string>(UserEnvironment(), StringComparer.OrdinalIgnoreCase);
        ValueList<string> line;
        try
        {
            line = Line(plan, env);
            if (plan.Launcher != Launcher.Vscode) _ = plan.Line(plan.PromptText);
        }
        catch (Exception e) when (e is LaunchError or IOException or UnauthorizedAccessException or ArgumentException) { return new(e.Message); }

        try
        {
            Files.MakeFolder(runsDir);
            RemoveOldRuns(runsDir, DateTimeOffset.UtcNow);
            // Publish the record last. An incomplete run is never started, even if a window is already open.
            if (!Files.Claim(plan.PromptPath, Encoding.UTF8.GetBytes(plan.PromptText))
                || !Files.Claim(AgentRun.RecordPath(runsDir, plan.RunID), Json.Bytes(plan.ToJson(), JsonStyle.Pretties)))
                return new("Couldn't write the run files: this run was launched already");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new($"Couldn't write the run files: {e.Message}"); }

        var dispatched = false;
        try
        {
            if (plan.Launcher == Launcher.Vscode)
            {
                // The extension owns this session and does not run agent-run. The link fills in the prompt without submitting it.
                using var folder = Process.Start(StartedProgram.Info(line, runsDir, env))!;
                await Task.Delay(StartupWindow);
                if (folder.HasExited && folder.ExitCode != 0) return new($"VS Code could not open the folder (status {folder.ExitCode})");
                using var link = Process.Start(StartedProgram.Info([line[0], "--open-url",
                    LaunchPlanner.VscodeLink(plan.SessionID, plan.PromptText, plan.PromptPath)], runsDir, env))!;
                try { await link.WaitForExitAsync().WaitAsync(StartupWindow); }
                catch (TimeoutException) { return new(null); }
                return new(link.ExitCode != 0 ? $"VS Code could not open the session (status {link.ExitCode})" : null);
            }

            // Only the terminal's own CLI lookup needs these. AgentRun never passes them to the agent or shell.
            var inherited = Paths.Environment;
            foreach (var key in new[] { AppHome.Variable, "AGENT_REMINDERS_STORE" })
                if (Paths.Variable(inherited, key) is { } value) env[key] = value;
            using var starter = StartedProgram.Start(line, plan.Launcher == Launcher.Custom ? plan.Cwd : runsDir, env,
                plan.Launcher == Launcher.Powershell && plan.Focus == OpenFocus.Keep);
            dispatched = true;
            return await Follow(plan.RunID, starter);
        }
        catch (Exception e) when (e is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or TimeoutException)
        {
            if (dispatched) return new($"{Unconfirmed} {e.Message}", Doubt: true);
            try
            {
                if (Files.Claim(AgentRun.ClaimedPath(runsDir, plan.RunID)))
                    return new($"Couldn't start the launcher: {e.Message}");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return new($"{Unconfirmed} {e.Message}", Doubt: true);
        }
    }

    private async Task<LaunchOutcome> Follow(string id, StartedProgram starter)
    {
        var started = AgentRun.StartedPath(runsDir, id);
        var claimed = AgentRun.ClaimedPath(runsDir, id);
        var clock = Stopwatch.StartNew();
        TimeSpan? heldSince = null;
        while (!File.Exists(started))
        {
            if (Exit(id) is { } beforeStart)
            {
                // The agent may have written .started while we were reading .exit.
                if (File.Exists(started)) break;
                return beforeStart.Status == AgentRun.NotStarted
                    ? new(StartError(id, beforeStart.Status)) : new(Unconfirmed, Doubt: true);
            }
            var failed = starter.Wait(TimeSpan.Zero) && starter.ExitCode != 0;
            if (failed || clock.Elapsed >= Limit)
            {
                using var starting = Files.TryLock(AgentRun.LockPath(runsDir, id), TimeSpan.Zero);
                if (File.Exists(started)) break;
                if (Exit(id) is { } afterLock)
                {
                    if (File.Exists(started)) break;
                    return afterLock.Status == AgentRun.NotStarted
                        ? new(StartError(id, afterLock.Status)) : new(Unconfirmed, Doubt: true);
                }
                if (starting is null)
                {
                    // agent-run is already starting the agent. Wait for its answer before inviting a second launch.
                    heldSince ??= clock.Elapsed;
                    if (clock.Elapsed - heldSince >= Limit)
                        return new(Unconfirmed, Doubt: true);
                }
                else
                {
                    // Only our own claim blocks a terminal that has not yet reached agent-run.
                    if (!Files.Claim(claimed)) return new(Unconfirmed, Doubt: true);
                    if (failed) return new($"The launcher exited with status {starter.ExitCode} before the agent started");
                    return new($"The agent did not start within {Limit.TotalSeconds:0} seconds. Check the terminal and try again.");
                }
            }
            await Task.Delay(50);
        }

        clock.Restart();
        while (true)
        {
            if (Exit(id) is { } exit)
            {
                if (exit.Status == 0 || exit.Seconds >= StartupWindow.TotalSeconds) return new(null);
                return new(await Words(id) is { Length: > 0 } words ? $"The agent ended at once (status {exit.Status}): {words}"
                    : $"The agent exited with status {exit.Status}. Check the terminal for details.", Doubt: true);
            }
            if (clock.Elapsed >= StartupWindow) return new(null);
            await Task.Delay(50);
        }
    }

    /// <summary>What the agent said last. The file goes once it is read.</summary>
    private async Task<string?> Words(string id)
    {
        var path = AgentRun.WordsPath(runsDir, id);
        string? said = null;
        for (var clock = Stopwatch.StartNew(); said is null && clock.Elapsed < WordsLimit; await Task.Delay(20))
            try { said = Files.Read(path, TimeSpan.Zero) is { } words ? Encoding.UTF8.GetString(words).TrimEnd() : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (said is null || !Forget(path)) _ = Task.Delay(KeepWords).ContinueWith(_ => Forget(path), TaskScheduler.Default); // came late, or is held
        return said;
    }

    private static bool Forget(string path)
    {
        try { return Files.Delete(path, TimeSpan.Zero); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private (int Status, long Seconds)? Exit(string id)
    {
        var path = AgentRun.ExitPath(runsDir, id);
        if (!File.Exists(path) || Files.Read(path) is not { } record) return null;
        var parts = Encoding.UTF8.GetString(record).TrimEnd().Split(' ');
        return parts.Length == 2 && int.TryParse(parts[0], CultureInfo.InvariantCulture, out var status)
            && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 ? (status, seconds) : null;
    }

    private string StartError(string id, int status)
    {
        var error = AgentRun.ErrorPath(runsDir, id);
        var report = Files.Read(error);
        return report is null ? $"The agent did not start (status {status}). Check the terminal and try again."
            : $"{Encoding.UTF8.GetString(report).TrimEnd()} (status {status}; {error})";
    }

    /// <summary>The program itself and arguments, even when a custom command names a shell.</summary>
    internal ValueList<string> Line(LaunchPlan plan, IReadOnlyDictionary<string, string> env)
    {
        var run = AgentRun.Line(plan.RunID, program);
        switch (plan.Launcher)
        {
            case Launcher.Powershell: return run;
            case Launcher.WindowsTerminal when WindowsTerminal(env, plan.Cwd) is { } terminal:
                return [terminal, "-w", "new", "new-tab", "--title", Escaped(plan.Title), "-d", Escaped(plan.Cwd), .. run.Select(Escaped)];
            case Launcher.Vscode when Code(env, plan.Cwd) is { } code:
                return [code, plan.Cwd];
            case Launcher.Custom:
                var line = plan.CustomTemplate is { } custom
                    ? LaunchPlanner.Custom(custom, plan.RunID, plan.Cwd, plan.Title, plan.PromptPath, env, program) : plan.CustomLine;
                if (line.Count == 0) throw LaunchError.EmptyCustomCommand();
                var found = AgentProgram.Locate(line[0], env, plan.Cwd) ?? throw LaunchError.ProgramNotFound(line[0]);
                return AgentProgram.IsProgram(found) && AgentProgram.IsProgram(AppHome.Resolved(found))
                    ? [found, .. line.Skip(1)] : throw LaunchError.UnsafeCommand(line[0]);
            default: throw LaunchError.NotInstalled(plan.Launcher.Title());
        }
    }

    /// <summary>wt.exe reads semicolons even inside a single Windows argument.</summary>
    internal static string Escaped(string argument) => argument.Replace(";", "\\;", StringComparison.Ordinal);

    private static string? WindowsTerminal(IReadOnlyDictionary<string, string> env, string? cwd = null)
    {
        if (AgentProgram.Locate("wt.exe", env, cwd) is { } found
            && !AgentProgram.IsShell(AppHome.Resolved(found))) return found;
        return OperatingSystem.IsWindows() ? Existing(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe")) : null;
    }

    internal static string? Code(IReadOnlyDictionary<string, string> env, string? cwd = null)
    {
        if (AgentProgram.Locate("Code.exe", env, cwd) is { } exe && ExistingCode(exe) is not null) return exe;
        if (AgentProgram.Locate("code.cmd", env, cwd) is { } shim
            && ExistingCode(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(shim)!, "..", "Code.exe"))) is { } sibling) return sibling;
        if (Paths.Variable(env, "LOCALAPPDATA") is { } local && ExistingCode(Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe")) is { } user)
            return user;
        foreach (var key in new[] { "ProgramW6432", "ProgramFiles", "ProgramFiles(x86)" })
            if (Paths.Variable(env, key) is { } root && ExistingCode(Path.Combine(root, "Microsoft VS Code", "Code.exe")) is { } machine)
                return machine;
        return null;
    }

    private static string? ExistingCode(string file) => Existing(file) is { } exe && !AgentProgram.HandsOn(exe, AppHome.Resolved(exe)) ? exe : null;

    private static string? Existing(string file) =>
        Path.IsPathFullyQualified(file) && File.Exists(file) && AgentProgram.IsProgram(AppHome.Resolved(file)) ? file : null;

    internal static void RemoveOldRuns(string runsDir, DateTimeOffset now)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runsDir));
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        AppHome.Guard(runsDir);
        var entries = ClaudeSessions.Entries(runsDir);
        HashSet<string>? legacyTokens = null;
        foreach (var path in entries)
        {
            // Only files this launcher made. Logs and anything another feature keeps are its own to prune.
            var name = Path.GetFileName(path);
            var id = name.Split('.')[0];
            if (!AgentRun.IsValidID(id) || !RunFiles.Contains(name[id.Length..])) continue;
            try
            {
                if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                    now - File.GetLastWriteTimeUtc(path) <= (name.EndsWith(".words", StringComparison.Ordinal) ? KeepWords : Keep)) continue;
                if (name.EndsWith(".started", StringComparison.Ordinal) && (legacyTokens ??= LegacyTokens(entries)).Contains(id)) continue;
                Files.Delete(path, TimeSpan.Zero);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static HashSet<string> LegacyTokens(string[] files)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in files)
        {
            if (ReminderStore.ParseClaim(Path.GetFileName(path)) is null ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
            if (Files.Read(path, TimeSpan.Zero) is { } bytes) tokens.Add(ReminderStore.ClaimToken(bytes));
        }
        return tokens;
    }
}
