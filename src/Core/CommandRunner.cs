using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AgentReminders;

internal readonly record struct CommandResult(int Status, bool TimedOut, string? OutputWarning = null);

internal interface ICommandRunner
{
    /// <summary><paramref name="started"/> is called once the program exists, from any thread.</summary>
    Task<CommandResult> Run(string command, string cwd, string log, Action? started = null);
}

internal sealed class CommandRunner : ICommandRunner
{
    internal const int OutputMax = 1 << 20;
    internal const string TimeoutMessage = "The command did not finish within 10 minutes and was stopped";
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(10);
    internal TimeSpan Timeout { get; init; } = Longest;
    internal Func<IReadOnlyDictionary<string, string>> UserEnvironment { get; init; } = AgentRun.UserEnvironment;

    public Task<CommandResult> Run(string command, string cwd, string log, Action? started = null) =>
        Task.Run(() => RunCommand(command, cwd, log, started));

    internal static string PowerShell(IReadOnlyDictionary<string, string> env, string cwd) =>
        AgentProgram.Locate("pwsh.exe", env, cwd, strict: true)
        ?? Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    internal static ValueList<string> Line(string command, string cwd, IReadOnlyDictionary<string, string> env)
    {
        if (!OperatingSystem.IsWindows()) return ["/bin/sh", "-c", command];
        // Not -EncodedCommand: Windows PowerShell 5.1 then writes its errors as XML, whatever -OutputFormat says.
        return [PowerShell(env, cwd), "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", Bootstrap(command)];
    }

    /// <summary>One line without a double quote, a line break or a character of the command itself: nothing on the way can read it as its own.</summary>
    internal static string Bootstrap(string command)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(command));
        var script = $$"""
            $ProgressPreference = 'SilentlyContinue'
            if ($PSStyle) { $PSStyle.OutputRendering = 'PlainText' }
            [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
            $OutputEncoding = [Console]::OutputEncoding
            $code = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{encoded}}'))
            try {
                $null = [scriptblock]::Create($code)
                $tail = @'

            if ($?) { exit 0 }
            if ($LASTEXITCODE) { exit $LASTEXITCODE }
            exit 1
            '@
                $global:LASTEXITCODE = 0
                & ([scriptblock]::Create($code + "`n`n" + $tail))
                exit $LASTEXITCODE
            } catch {
                [Console]::Error.WriteLine($_.ToString())
                exit 1
            }
            """;
        return $"& ([scriptblock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{Convert.ToBase64String(Encoding.UTF8.GetBytes(script))}'))))";
    }

    private CommandResult RunCommand(string command, string cwd, string log, Action? started)
    {
        var env = UserEnvironment();
        cwd = LaunchPlanner.Directory(cwd, Paths.Home(env));
        AppHome.Guard(log);
        RemoveOldLogs(Path.GetDirectoryName(Path.GetFullPath(log))!, DateTimeOffset.UtcNow);
        using var program = ProcessTree.Start(Line(command, cwd, env), cwd, env);
        started?.Invoke();
        using var data = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var clock = Stopwatch.StartNew();
        var endedAt = TimeSpan.Zero;
        var ended = false;
        var cut = false;
        var timedOut = false;
        var eof = false;
        try
        {
            while (true)
            {
                if (!ended && program.Exited)
                {
                    ended = true;
                    endedAt = clock.Elapsed;
                }
                if (!ended && clock.Elapsed >= Timeout)
                {
                    timedOut = ended = true;
                    endedAt = clock.Elapsed;
                    program.Stop();
                }
                if (ended && (eof || clock.Elapsed - endedAt >= TimeSpan.FromSeconds(1))) break;
                var count = eof ? -1 : program.Read(buffer);
                if (count > 0)
                {
                    var keep = Math.Min(count, OutputMax - (int)data.Length);
                    data.Write(buffer, 0, keep);
                    cut |= keep < count;
                }
                else
                {
                    eof = count < 0;
                    Thread.Sleep(5);
                }
            }
        }
        catch
        {
            if (!ended) program.Stop();
            throw;
        }

        var timeoutNote = timedOut ? $"\n[Agent Reminders: {TimeoutMessage}]\n" : "";
        var output = Encoding.UTF8.GetString(data.GetBuffer(), 0, (int)data.Length);
        cut |= Encoding.UTF8.GetByteCount(output) + timeoutNote.Length > OutputMax;
        var note = (cut ? $"\n[Agent Reminders: output cut at {OutputMax.ToString(CultureInfo.InvariantCulture)} bytes]\n" : "") + timeoutNote;
        var bytes = new byte[OutputMax];
        Encoding.UTF8.GetEncoder().Convert(output, bytes.AsSpan(0, bytes.Length - note.Length), true, out _, out var used, out _);
        used += Encoding.UTF8.GetBytes(note, bytes.AsSpan(used));
        var status = timedOut ? 128 + 9 : program.ExitCode;
        if (!timedOut) program.CommandFinished();
        try { Files.Write(log, bytes.AsSpan(0, used)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(status, timedOut, $"Couldn't save the command output ({log}): {e.Message}");
        }
        return new(status, timedOut);
    }

    /// <summary>
    /// The last run's output. A run that started before its time and was still running then is recorded at that time,
    /// while its output is named by the real start: at most the longest run earlier.
    /// </summary>
    internal static string? FindLog(string runsDirectory, Reminder r)
    {
        if (r.LastRunAt is not { } at || r.LastLogName is not { } name) return null;
        var path = Path.Combine(runsDirectory, name);
        if (File.Exists(path)) return path;
        var last = (long)at.Unix();
        return ClaudeSessions.Entries(runsDirectory)
            .Select(file => (Path: file, Name: Path.GetFileName(file)))
            .Where(file => file.Name.Length > 13 && file.Name.StartsWith(r.Id + "-", StringComparison.Ordinal) && file.Name.EndsWith(".log", StringComparison.Ordinal))
            .Select(file => (file.Path, At: long.TryParse(file.Name.AsSpan(9, file.Name.Length - 13), NumberStyles.None, CultureInfo.InvariantCulture, out var second) ? second : 0))
            .Where(file => file.At < last && file.At >= last - (long)Longest.TotalSeconds)
            .OrderByDescending(file => file.At).FirstOrDefault().Path;
    }

    /// <summary>For command start and daily app maintenance. Prune only names produced by Reminder.LogName.</summary>
    internal static void RemoveOldLogs(string runsDirectory, DateTimeOffset now)
    {
        AppHome.Guard(runsDirectory);
        var keep = TimeSpan.FromDays(7);
        foreach (var path in ClaudeSessions.Entries(runsDirectory))
        {
            var name = Path.GetFileName(path);
            if (name.Length < 14 || name[8] != '-' || !name.EndsWith(".log", StringComparison.Ordinal)
                || !long.TryParse(name.AsSpan(9, name.Length - 13), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds)
                || seconds is < -62135596800 or > 253402300799
                || Reminder.LogName(name[..8], DateTimeOffset.FromUnixTimeSeconds(seconds)) != name)
                continue;
            try
            {
                if (File.Exists(path) && now - File.GetLastWriteTimeUtc(path) >= keep) Files.Delete(path, TimeSpan.Zero);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
