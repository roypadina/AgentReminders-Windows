using System.Diagnostics;
using System.Text;

namespace AgentReminders;

/// <summary>reminders.json, shared by the app and CLI. Read and replace the whole file under reminders.lock.</summary>
internal sealed class ReminderStore
{
    internal static string DefaultPath => Paths.Data(Paths.Environment, "AGENT_REMINDERS_STORE", "reminders.json");

    private readonly Lock gate = new();
    private readonly bool repair;
    private readonly TimeSpan? lockWait;
    private ReminderFile last = new();
    internal string? Path { get; }
    internal string? Failure { get; private set; }
    internal string? Busy { get; private set; }
    /// <summary>Why this program may not write to the reminders' folder. Reading still works, and trying again does not help.</summary>
    internal string? Denied { get; private set; }
    internal bool Repaired { get; set; }
    internal string? RepairedName { get; private set; }
    internal string? RepairMessage => RepairedName is { } name
        ? $"Agent Reminders moved it to {name} beside it and started with an empty list." : null;

    /// <summary>Null path is a memory store.</summary>
    internal ReminderStore(string? path, bool repair = true, TimeSpan? lockWait = null)
    {
        Path = path is null ? null : System.IO.Path.GetFullPath(path);
        this.repair = repair;
        this.lockWait = lockWait;
    }

    private string? Folder => System.IO.Path.GetDirectoryName(Path);
    internal string? RunsDirectory => Folder is { } folder ? System.IO.Path.Combine(folder, "runs") : null;

    internal string? ClaimPath(Reminder r) => RunsDirectory is { } folder &&
        Reminder.LogName(r.Id, r.FireAt) is not null
        ? System.IO.Path.Combine(folder, FormattableString.Invariant($"auto-{System.IO.Path.GetFileName(Path)}-{r.Id}-{r.DueAt.UtcTicks}-{r.FireAt.UtcTicks}.claim"))
        : null;

    private const string ClosedHistoryClaim = "\nclosed-history";

    internal static byte[] ClaimToken(string id, bool fromClosed = false) =>
        Encoding.UTF8.GetBytes(fromClosed ? id + ClosedHistoryClaim : id);

    internal static (string Id, bool FromClosed) ReadClaimToken(byte[] bytes)
    {
        var token = Encoding.UTF8.GetString(bytes);
        return token.EndsWith(ClosedHistoryClaim, StringComparison.Ordinal)
            ? (token[..^ClosedHistoryClaim.Length], true) : (token, false);
    }

    internal static string PlannedTime(string claim) => claim[..claim.LastIndexOf('-')];

    /// <summary>The claims by planned time, whichever snooze of it they were for. Throws when the folder cannot be listed.</summary>
    internal static ILookup<string, string> ClaimsByTime(string folder)
    {
        string[] files;
        try { files = Directory.GetFiles(folder, "auto-*.claim"); }
        catch (DirectoryNotFoundException) { files = []; }
        // An earlier version ended the name with the planned time.
        return files.SelectMany(file => new[] { (Time: PlannedTime(file), file), (Time: file[..^".claim".Length], file) })
            .ToLookup(entry => entry.Time, entry => entry.file, StringComparer.Ordinal);
    }

    /// <summary>For a move before its time, a claim may belong to a run that is still starting or was cut off.</summary>
    internal bool HasRunClaim(Reminder r, IReadOnlySet<string>? spent = null)
    {
        if (ClaimPath(r) is not { } path) return false;
        try { return ClaimsByTime(System.IO.Path.GetDirectoryName(path)!)[PlannedTime(path)].Any(file => spent?.Contains(file) != true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
    }

    internal ReminderFile Load()
    {
        lock (gate)
        {
            Busy = null;
            if (Path is null) return last with { };
            var started = Stopwatch.GetTimestamp();
            using var held = TakeLock();
            // Every save replaces the whole file, so reading needs no lock when there is no right to take it.
            if (held is null && Denied is null) return last with { };
            if (Read(Path, repair && held is not null, started) is { } file)
            {
                last = file;
                return last with { };
            }
            return Busy is null ? new() : last with { };
        }
    }

    /// <summary>A throwing callback saves nothing. On lock failure the callback is never called.
    /// Check Failure and Busy before acting on the result.</summary>
    internal T? Mutate<T>(Func<ReminderFile, T> body)
    {
        lock (gate)
        {
            Busy = null;
            if (Path is null)
            {
                var copy = last with { };
                var result = body(copy);
                last = copy with { };
                return result;
            }

            var started = Stopwatch.GetTimestamp();
            using var held = TakeLock();
            if (held is null)
            {
                Busy ??= Denied;
                return default;
            }
            if (Read(Path, repair, started) is not { } loaded) return default;
            last = loaded;
            var file = loaded with { };
            var value = body(file);
            if (file != loaded && Write(file, Path, started)) last = file with { };
            return value;
        }
    }

    internal void Mutate(Action<ReminderFile> body) => Mutate(file => { body(file); return true; });

    /// <summary>Saves the file as it is: the only sure answer to whether a change could be saved now.</summary>
    internal bool CanSave()
    {
        lock (gate)
        {
            Busy = null;
            if (Path is null) return true;
            var started = Stopwatch.GetTimestamp();
            using var held = TakeLock();
            if (held is not null) return Read(Path, repair, started) is { } file && Write(file, Path, started);
            Busy ??= Denied;
            return false;
        }
    }

    private string DeniedText => $"access denied: this program may not write to {Folder}; nothing was changed";

    private IDisposable? TakeLock()
    {
        Denied = null;
        try { return Files.Lock(System.IO.Path.Combine(Folder!, "reminders.lock"), lockWait ?? TimeSpan.FromSeconds(10)); }
        catch (UnauthorizedAccessException)
        {
            Denied = DeniedText;
            return null;
        }
        catch (Exception e) when (e is IOException or TimeoutException)
        {
            Busy = $"reminders.lock could not be acquired ({e.Message}); nothing was changed";
            return null;
        }
    }

    private TimeSpan? Remaining(long started) => lockWait is { } wait
        ? TimeSpan.FromTicks(Math.Max(0, (wait - Stopwatch.GetElapsedTime(started)).Ticks)) : null;

    private ReminderFile? Read(string path, bool repair, long started)
    {
        AppHome.Guard(path);
        byte[]? data;
        try { data = Files.Read(path, Remaining(started)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var problem = $"{path} could not be read ({e.Message}); nothing was changed";
            // Access denied on the data file is permanent. Sharing violations can be retried.
            if (e is UnauthorizedAccessException || !Files.IsBusy(e)) Failure ??= problem;
            else Busy = problem;
            return null;
        }

        if (data is null or { Length: 0 }) return new();
        try { return Decode(data); }
        catch (ReminderFile.TooNew newer)
        {
            Failure ??= FormattableString.Invariant($"{path} is from a newer version of Agent Reminders (file version {newer.Version}); update Agent Reminders. Nothing was changed");
            return null;
        }
        catch (DecodeException)
        {
            if (!repair)
            {
                Failure ??= $"{path} is unreadable; nothing was changed (fix the file or move it aside)";
                return null;
            }

            try
            {
                RepairedName = Files.SetAside(path, "reminders", Remaining(started));
                Repaired = true;
                return new();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var problem = $"{path} is unreadable and could not be moved to a recovery file ({e.Message}); nothing was changed";
                if (e is IOException && Files.IsBusy(e)) Busy = problem;
                else Failure ??= problem;
                return null;
            }
        }
    }

    private bool Write(ReminderFile file, string path, long started)
    {
        try
        {
            Files.Write(path, Encode(file), Remaining(started));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Busy = $"could not save {path}: {e.Message}; nothing was changed";
            if (e is UnauthorizedAccessException && !Files.CanCreateIn(Folder!)) Denied = DeniedText;
            return false;
        }
    }

    internal static byte[] Encode(ReminderFile file) => Json.Bytes(file.ToJson(), JsonStyle.Pretties);
    internal static ReminderFile Decode(ReadOnlySpan<byte> data)
    {
        // Future fields may be unreadable to this build. Inspect the version before decoding any of them.
        var version = Json.TopLevelProperty(data, "version"u8) is { } value ? Json.Long(value) : ReminderFile.CurrentVersion;
        if (version > ReminderFile.CurrentVersion) throw new ReminderFile.TooNew(version);
        return ReminderFile.FromJson(Json.Parse(data));
    }
}
