using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace AgentReminders;

/// <summary>The program in the terminal claims a run exactly once, starts the agent in its console, and leaves a shell open.</summary>
internal static class AgentRun
{
    internal const string Verb = "agent-run";
    internal const int WindowClosed = 129, NotStarted = 127;

    internal static bool IsValidID(string id) => Guid.TryParseExact(id, "D", out var guid) && guid.ToString("D") == id;
    internal static string RecordPath(string runsDir, string id) => Path.Combine(runsDir, id + ".json");
    internal static string PromptPath(string runsDir, string id) => Path.Combine(runsDir, id + ".prompt.md");
    internal static string ClaimedPath(string runsDir, string id) => Path.Combine(runsDir, id + ".claimed");
    internal static string StartedPath(string runsDir, string id) => Path.Combine(runsDir, id + ".started");
    internal static string ExitPath(string runsDir, string id) => Path.Combine(runsDir, id + ".exit");
    internal static string ErrorPath(string runsDir, string id) => Path.Combine(runsDir, id + ".error");
    internal static string WordsPath(string runsDir, string id) => Path.Combine(runsDir, id + ".words");
    internal static string LockPath(string runsDir, string id) => Path.Combine(runsDir, id + ".lock");

    internal static string Program => Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("agent-reminders", StringComparison.OrdinalIgnoreCase)
        ? self : Path.Combine(AppContext.BaseDirectory, "bin", "agent-reminders.exe");

    internal static ValueList<string> Line(string id, string? program = null) => [program ?? Program, Verb, id];

    internal static string? Flaw(LaunchPlan plan, string id, string runsDir) =>
        !IsValidID(id) || plan.RunID != id ? "the run id is wrong"
        : plan.Launcher != Launcher.Vscode && plan.Command.Count == 0 ? "the agent command is missing"
        : !Paths.IsAbsolute(plan.Cwd) || Paths.Parts(plan.Cwd).Contains("..") ? "the folder is missing"
        : !Paths.Same(plan.PromptPath, PromptPath(runsDir, id)) ? "the prompt file is not its own" : null;

    internal static int Run(string id, bool shell = true, string? runsDir = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        if (!IsValidID(id)) return Refuse("this is no run id");
        runsDir ??= new ReminderStore(ReminderStore.DefaultPath, repair: false).RunsDirectory!;
        LaunchPlan plan;
        string prompt;
        try
        {
            AppHome.Guard(runsDir);
            plan = LaunchPlan.FromJson(Json.Parse(Files.Read(RecordPath(runsDir, id)) ?? throw new DecodeException("there is no such run")));
            if (Flaw(plan, id, runsDir) is { } flaw) throw new DecodeException(flaw);
            prompt = Encoding.UTF8.GetString(Files.Read(PromptPath(runsDir, id)) ?? throw new DecodeException("the prompt file is missing"));
        }
        catch (Exception e) when (e is DecodeException or IOException or UnauthorizedAccessException) { return Refuse($"this run can't start: {e.Message}"); }

        var env = environment is null ? UserEnvironment() : LaunchPlanner.LaunchEnvironment(environment);
        var end = new End(ExitPath(runsDir, id));
        Process? agent = null;
        Signals? signals = null;
        int? row = null;
        try
        {
            // The launcher takes this same lock before cancelling. An expired run cannot start in a late terminal window.
            using var starting = Files.Lock(LockPath(runsDir, id), Files.Patience);
            if (!Files.Claim(ClaimedPath(runsDir, id))) return Refuse("this run was started already");
            signals = new Signals(end);
            try
            {
                if (OperatingSystem.IsWindows()) Console.Title = plan.Title;
            }
            catch (IOException) { }  // No console.
            try
            {
                if (!Directory.Exists(plan.Cwd)) throw LaunchError.BadWorkingDirectory(plan.Cwd);
                plan = plan with { Command = AgentProgram.Find(plan.Command, env, plan.Cwd) };
                var child = StartedProgram.Info(plan.Line(prompt), plan.Cwd, env);
                if (plan.ConfigDir is { } config) child.Environment["CLAUDE_CONFIG_DIR"] = LaunchPlanner.Directory(config, Paths.Home(env));
                row = LastWords.Row();
                agent = Process.Start(child)!;
                end.Started();
                Files.Claim(StartedPath(runsDir, id));
            }
            catch (Exception e) when (e is LaunchError or Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
            {
                var message = $"Agent Reminders: the agent did not start: {e.Message}";
                var started = agent is not null;
                if (agent is not null)
                {
                    // An unconfirmed run must not keep an agent running after the launcher reports failure.
                    try { agent.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception) { }
                    agent.Dispose();
                    agent = null;
                }
                WriteError(runsDir, id, message);
                end.Write(started ? WindowClosed : NotStarted);
                Console.Error.WriteLine(message);
            }
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            signals?.Dispose();
            return Refuse($"this run can't start: {e.Message}");
        }

        using (signals)
        {
            if (agent is not null)
            {
                using (agent)
                {
                    agent.WaitForExit();
                    var status = agent.ExitCode;
                    var early = status != 0 && end.Early;
                    end.Write(status);
                    // After the end: reading the console must not make a quick failure look like a long run.
                    if (early) Save(WordsPath(runsDir, id), LastWords.Since(row) ?? "");
                    if (status == NotStarted) WriteError(runsDir, id, "Agent Reminders: the agent exited with status 127. Check the terminal for details.");
                }
            }
            if (shell && OperatingSystem.IsWindows())
            {
                var cwd = Directory.Exists(plan.Cwd) ? plan.Cwd : Paths.Home(env);
                var own = CommandRunner.PowerShell(env, cwd);
                try
                {
                    using var open = Process.Start(StartedProgram.Info([own, "-NoLogo"], cwd, env))!;
                    open.WaitForExit();
                }
                catch (Win32Exception e) { Console.Error.WriteLine($"Agent Reminders: {e.Message}"); }
            }
        }
        return end.Code;
    }

    private static void WriteError(string runsDir, string id, string message) => Save(ErrorPath(runsDir, id), message);

    private static void Save(string path, string text)
    {
        try { Files.Write(path, Encoding.UTF8.GetBytes(text + "\n")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static int Refuse(string why)
    {
        Console.Error.WriteLine($"Agent Reminders: {why}");
        return 1;
    }

    /// <summary>Saved settings are the Windows equivalent of a login profile. They also have the current PATH.</summary>
    internal static Dictionary<string, string> UserEnvironment() =>
        UserEnvironment(Paths.Environment, OperatingSystem.IsWindows() ? Saved() : ValueMap<string, string>.Empty);

    internal static Dictionary<string, string> UserEnvironment(IReadOnlyDictionary<string, string> inherited, IReadOnlyDictionary<string, string> saved)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in LaunchPlanner.LaunchEnvironment(inherited)) env[name] = value;
        foreach (var (name, value) in saved)
            if (!name.StartsWith("AGENT_REMINDERS_", StringComparison.OrdinalIgnoreCase)) env[name] = value;
        return env;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe Dictionary<string, string> Saved()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var user = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        if (!CreateEnvironmentBlock(out var block, user.AccessToken.DangerousGetHandle(), false)) return found;
        try
        {
            for (var at = block; *at != 0;)
            {
                var line = new string(at);
                at += line.Length + 1;
                if (line.IndexOf('=', 1) is > 0 and var i && line[0] != '=') found[line[..i]] = line[(i + 1)..];
            }
        }
        finally { _ = DestroyEnvironmentBlock(block); }
        return found;
    }

    private sealed class End(string path)
    {
        private readonly Lock gate = new();
        private long began = Stopwatch.GetTimestamp();
        private bool written;
        internal int Code { get; private set; }
        internal bool Early { get { lock (gate) return Stopwatch.GetElapsedTime(began) < TerminalLauncher.StartupWindow; } }

        internal void Started()
        {
            lock (gate) began = Stopwatch.GetTimestamp();
        }

        internal void Write(int code)
        {
            lock (gate)
            {
                if (written) return;
                (written, Code) = (true, code);
                var seconds = (long)Stopwatch.GetElapsedTime(began).TotalSeconds;
                try { Files.Write(path, Encoding.UTF8.GetBytes(FormattableString.Invariant($"{code} {seconds}\n"))); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"Agent Reminders: {e.Message}"); }
            }
        }
    }

    /// <summary>Ctrl+C and Ctrl+Break go to the agent and shell too. A closing console gives us one chance to write the result.</summary>
    private sealed unsafe class Signals : IDisposable
    {
        // A native CLI invocation owns one console. Parallel in-process tests use no console handler.
        private static End? current;
        private readonly PosixSignalRegistration[] all = [];
        private readonly bool registered;

        internal Signals(End end)
        {
            if (OperatingSystem.IsWindows())
            {
                if (Interlocked.CompareExchange(ref current, end, null) is not null) return;
                registered = SetConsoleCtrlHandler(&OnConsole, true);
                if (!registered) Interlocked.CompareExchange(ref current, null, end);
            }
            else all =
            [
                PosixSignalRegistration.Create(PosixSignal.SIGINT, x => x.Cancel = true),
                PosixSignalRegistration.Create(PosixSignal.SIGQUIT, x => x.Cancel = true),
                PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => end.Write(WindowClosed)),
                PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => end.Write(WindowClosed)),
            ];
        }

        [UnmanagedCallersOnly]
        private static int OnConsole(uint what)
        {
            if (what is 0 or 1) return 1;
            if (what is 2 or 5 or 6) Volatile.Read(ref current)?.Write(WindowClosed);
            return 0;
        }

        public void Dispose()
        {
            if (registered)
            {
                _ = SetConsoleCtrlHandler(&OnConsole, false);
                Volatile.Write(ref current, null);
            }
            foreach (var one in all) one.Dispose();
        }
    }

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool SetConsoleCtrlHandler(delegate* unmanaged<uint, int> handler, [MarshalAs(UnmanagedType.Bool)] bool add);

    [DllImport("userenv")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool CreateEnvironmentBlock(out char* block, nint token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv")]
    private static extern unsafe int DestroyEnvironmentBlock(char* block);
}
