using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentReminders;

/// <summary>reminders.json, shared by the app and CLI. Read and replace the whole file under reminders.lock.</summary>
internal sealed class ReminderStore
{
    internal static string DefaultPath => Paths.Data(Paths.Environment, "AGENT_REMINDERS_STORE", "reminders.json");

    private readonly Lock gate = new();
    private readonly bool repair;
    private readonly TimeSpan? lockWait;
    private ReminderFile last = new();
    private byte[]? cachedRecordBytes;
    private RunRecord? cachedRecord;
    private (byte[]? Previous, byte[]? Written, string? Backup)? pendingRestore;
    internal string? LostRuns { get; set; }
    internal bool NeedsRunRecovery { get; private set; }
    internal Action? BeforeWritingRunRecord { get; set; }
    internal Action? BeforeReplacingReminders { get; set; }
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
    internal string? RunRecordPath => Folder is { } folder
        ? System.IO.Path.Combine(folder, System.IO.Path.GetFileNameWithoutExtension(Path) + "-runs.json") : null;

    internal string? RunsDirectory => Folder is { } folder ? System.IO.Path.Combine(folder, "runs") : null;

    private enum RecordStatus { Missing, Ready, Damaged, Refused }

    internal ReminderFile Load()
    {
        lock (gate)
        {
            Busy = null;
            if (Path is null) return last with { };
            var started = Stopwatch.GetTimestamp();
            using var held = TakeLock();
            // Every save replaces the whole file, so reading needs no lock when there is no right to take it.
            if (held is null && Denied is null || !RestoreRecord(started, held is not null)) return last with { };
            if (ReadFiles(started, repair && held is not null, out _, out _, out _, out var broken) is { } file)
            {
                if (broken && Failure is null && Busy is null && !MoveAsideReminders(started)) return last with { };
                last = file;
            }
            return last with { };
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
                var memory = last with { };
                var result = body(memory);
                last = memory;
                return result;
            }

            var started = Stopwatch.GetTimestamp();
            using var held = TakeLock();
            if (held is null)
            {
                Busy ??= Denied;
                return default;
            }

            if (!RestoreRecord(started, locked: true) || ReadFiles(started, repair, out var status, out var previous, out var claims, out var broken) is not { } loaded ||
                Failure is not null || Busy is not null) return default;
            var file = loaded with { };
            var value = body(file);
            var marked = loaded.RunRecordVersion == RunRecord.CurrentVersion;
            var lost = NeedsRunRecovery;
            var changed = file.Version != loaded.Version || file.Reminders != loaded.Reminders;
            var saveRuns = (repair || !(marked && lost)) &&
                (file.Runs != loaded.Runs || changed && (!marked || status != RecordStatus.Ready) || repair && lost);
            var path = RunRecordPath!;
            string? moved = null;
            byte[]? written = null;
            var saved = false;
            try
            {
                if (saveRuns)
                {
                    var bytes = Json.Bytes(file.Runs.ToJson(), JsonStyle.Pretties);
                    if (status == RecordStatus.Damaged)
                    {
                        VerifyRecord(path, previous);
                        moved = Files.SetAside(path, System.IO.Path.GetFileNameWithoutExtension(path), Remaining(started), numbered: true);
                    }
                    SaveRecord(path, bytes, moved is null ? previous : null, started);
                    written = bytes;
                }
                if (broken && !MoveAsideReminders(started)) return default;
                // A crash before the second write leaves an unmarked list. Migration then keeps the record as evidence.
                if (changed || saveRuns && !marked)
                {
                    file.RunRecordVersion = RunRecord.CurrentVersion;
                    BeforeReplacingReminders?.Invoke();
                    if (!Write(file, Path, started)) return value;
                }
                saved = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                SaveProblem(path, e);
                return default;
            }
            finally
            {
                if (!saved && (written is not null || moved is not null))
                {
                    pendingRestore = (previous, written, moved);
                    RestoreRecord(started, locked: true);
                }
            }
            if (saveRuns)
            {
                NeedsRunRecovery = false;
                if (repair && lost && loaded.Reminders.Count != 0)
                    LostRuns = (moved is null ? "" : $"Agent Reminders moved it to {moved} beside it. ") +
                        "Each automatic reminder waits for your click once, for it may have run already.";
                foreach (var claim in claims) DeleteOldClaim(claim);
                cachedRecordBytes = written;
                cachedRecord = file.Runs;
            }
            if (!saveRuns && marked && lost) file.Runs = loaded.Runs; // CLI leaves a lost record to the app.
            last = file;
            return value;
        }
    }

    internal void Mutate(Action<ReminderFile> body) => Mutate(file => { body(file); return true; });

    private ReminderFile? ReadFiles(long started, bool mayRepair, out RecordStatus status, out byte[]? previous,
        out string[] claims, out bool broken)
    {
        status = RecordStatus.Refused;
        previous = null;
        claims = [];
        var file = Read(Path!, mayRepair, started, out var source, out broken);
        if (file is null) return null;
        var path = RunRecordPath!;
        status = ReadRecord(path, started, out var record, out previous);
        file.Runs = record;
        var marked = file.RunRecordVersion == RunRecord.CurrentVersion;
        NeedsRunRecovery = marked ? status is RecordStatus.Missing or RecordStatus.Damaged : status == RecordStatus.Ready;
        if (status == RecordStatus.Damaged && !marked) Failure ??= Unreadable(path);
        if (Failure is not null || Busy is not null) return file;
        if (!marked)
        {
            file.Runs = record.MovedOver(source);
            try { (file.Runs, claims) = MoveClaims(file.Runs); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { ReadProblem(RunsDirectory!, e); }
        }
        if (NeedsRunRecovery && (repair || !marked)) file.Runs = file.Runs.Lost(file.Reminders);
        return file;
    }

    private RecordStatus ReadRecord(string path, long started, out RunRecord record, out byte[]? data)
    {
        record = new();
        data = null;
        try
        {
            var info = RecordInfo(path);
            if (info is null) return RecordStatus.Missing;
            if (info.Length > 128 * 1024 * 1024) throw new IOException("the run record is too large");
            data = Files.Read(path, Remaining(started));
            if (data is null) return RecordStatus.Missing;
            var decoded = cachedRecordBytes is not null && data.AsSpan().SequenceEqual(cachedRecordBytes)
                ? cachedRecord! : RunRecord.FromJson(Json.Parse(data));
            if (decoded.Version == 0) return RecordStatus.Missing;
            cachedRecordBytes = data;
            cachedRecord = record = decoded;
            return RecordStatus.Ready;
        }
        catch (ReminderFile.ForeignFile) { Failure ??= Unreadable(path); }
        catch (ReminderFile.TooNew newer) { ReportNewer(path, newer); }
        catch (DecodeException) { return RecordStatus.Damaged; }
        catch (FileNotFoundException) { return RecordStatus.Missing; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { ReadProblem(path, e); }
        return RecordStatus.Refused;
    }

    private static FileInfo? RecordInfo(string path)
    {
        FileAttributes attributes;
        try { attributes = System.IO.File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
            throw new IOException("the run record is not a regular file");
        AppHome.Guard(path);
        return new(path);
    }

    private static bool RecordMatches(string path, byte[]? original)
    {
        var current = RecordInfo(path) is null ? null : Files.Read(path, TimeSpan.Zero);
        return original is null ? current is null : current is not null && original.AsSpan().SequenceEqual(current);
    }

    private static void VerifyRecord(string path, byte[]? original)
    {
        if (!RecordMatches(path, original)) throw new IOException("the run record changed while it was open");
    }

    private bool RestoreRecord(long started, bool locked)
    {
        if (pendingRestore is not { } restore) return true;
        if (!locked) { Busy ??= Denied; return false; }
        var path = RunRecordPath!;
        try
        {
            // Another copy may have saved since the failed put-back. Keep its newer record.
            if (RecordMatches(path, restore.Written))
            {
                if (restore.Backup is { } name)
                {
                    var backup = System.IO.Path.Combine(Folder!, name);
                    if (restore.Written is null) System.IO.File.Move(backup, path);
                    else Files.Replace(backup, path, Remaining(started));
                }
                else if (restore.Previous is { } previous) SaveRecord(path, previous, restore.Written, started);
                else System.IO.File.Delete(path);
            }
            pendingRestore = null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SaveProblem(path, e, restoring: true);
            return false;
        }
    }

    private void SaveRecord(string path, byte[] bytes, byte[]? original, long started)
    {
        BeforeWritingRunRecord?.Invoke();
        Files.Write(path, bytes, Remaining(started), verify: () => VerifyRecord(path, original), create: original is null);
    }

    private (RunRecord, string[]) MoveClaims(RunRecord record)
    {
        var folder = RunsDirectory!;
        var paths = new List<string>();
        foreach (var (path, id, due, fire) in OldClaims())
        {
            paths.Add(path);
            var result = RunRecord.Result.Started;
            try
            {
                if (RecordInfo(path) is not null && Files.Read(path, TimeSpan.Zero) is { } bytes)
                {
                    var token = ClaimToken(bytes);
                    if (!AgentRun.IsValidID(token) || !System.IO.File.Exists(AgentRun.StartedPath(folder, token)))
                        result = RunRecord.Result.Waiting;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // It may have started.
            var r = new Reminder(id, "", due, due, "") { SnoozedUntil = fire };
            record = record.Begin(r, RunRecord.Actor.App, result, fire, out _);
        }
        return (record, paths.ToArray());
    }

    private IEnumerable<(string Path, string Id, DateTimeOffset Due, DateTimeOffset Fire)> OldClaims()
    {
        var folder = RunsDirectory!;
        var store = System.IO.Path.GetFileName(Path)!;
        string[] files;
        try
        {
            if ((System.IO.File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) yield break;
            files = Directory.GetFiles(folder);
        }
        catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException) { yield break; }
        foreach (var path in files)
            if (ParseClaim(System.IO.Path.GetFileName(path), store) is { } claim)
                yield return (path, claim.Id, claim.Due, claim.Fire);
    }

    internal static (string Id, DateTimeOffset Due, DateTimeOffset Fire)? ParseClaim(string name, string? store = null)
    {
        const string prefix = "auto-", suffix = ".claim";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        var stem = name[prefix.Length..^suffix.Length];
        var parts = stem.Split('-');
        // An earlier version ended the name with the planned time.
        for (var count = 2; count <= 3 && count < parts.Length; count++)
        {
            var index = parts.Length - count;
            var id = parts[index];
            if (Reminder.LogName(id, DateTimeOffset.UnixEpoch) is null || !TryClaimTime(parts[index + 1], out var due)) continue;
            var ownerLength = parts.Take(index).Sum(part => part.Length + 1) - 1;
            if (ownerLength == 0 || store is not null && !stem.AsSpan(0, ownerLength).Equals(store, StringComparison.OrdinalIgnoreCase)) continue;
            var fire = due;
            if (count == 2 || TryClaimTime(parts[^1], out fire)) return (id, due, fire);
        }
        return null;
    }

    internal static string ClaimToken(byte[] bytes)
    {
        const string closedHistory = "\nclosed-history";
        var token = Encoding.UTF8.GetString(bytes);
        return token.EndsWith(closedHistory, StringComparison.Ordinal) ? token[..^closedHistory.Length] : token;
    }

    private static bool TryClaimTime(string text, out DateTimeOffset time)
    {
        time = default;
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks > DateTimeOffset.MaxValue.Ticks)
            return false;
        time = new(ticks, TimeSpan.Zero);
        return true;
    }

    internal void RemoveOldClaims(DateTimeOffset now)
    {
        if (last.RunRecordVersion != RunRecord.CurrentVersion || RunsDirectory is null) return;
        foreach (var (path, _, _, _) in OldClaims())
            if (now - System.IO.File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(7)) DeleteOldClaim(path);
    }

    private static void DeleteOldClaim(string path)
    {
        try { Files.Delete(path, TimeSpan.Zero); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static string Unreadable(string path) => $"{path} is unreadable; nothing was changed (fix the file or move it aside)";

    private void ReportNewer(string path, ReminderFile.TooNew newer) =>
        Failure ??= FormattableString.Invariant($"{path} is from a newer version of Agent Reminders (file version {newer.Version}); update Agent Reminders. Nothing was changed");

    private void ReadProblem(string path, Exception e)
    {
        var problem = $"{path} could not be read ({e.Message}); nothing was changed";
        // Access denied on the data file is permanent. Sharing violations can be retried.
        if (e is IOException && Files.IsBusy(e)) Busy = problem;
        else Failure ??= problem;
    }

    private void SaveProblem(string path, Exception e, bool restoring = false)
    {
        Busy = $"could not {(restoring ? "restore" : "save")} {path}: {e.Message}; nothing was changed";
        if (e is UnauthorizedAccessException && !Files.CanCreateIn(Folder!)) Denied = DeniedText;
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

    private ReminderFile? Read(string path, bool repair, long started, out JsonNode? source, out bool broken)
    {
        AppHome.Guard(path);
        source = null;
        broken = false;
        byte[]? data;
        try { data = Files.Read(path, Remaining(started)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ReadProblem(path, e);
            return null;
        }

        if (data is null or { Length: 0 }) return new();
        try
        {
            CheckVersion(data);
            source = Json.Parse(data);
            return ReminderFile.FromJson(source);
        }
        catch (ReminderFile.TooNew newer)
        {
            ReportNewer(path, newer);
            return null;
        }
        catch (ReminderFile.ForeignFile)
        {
            Failure ??= Unreadable(path);
            return null;
        }
        catch (DecodeException)
        {
            if (!repair)
            {
                Failure ??= Unreadable(path);
                return null;
            }

            source = null;
            broken = true;
            return new();
        }
    }

    private bool MoveAsideReminders(long started)
    {
        try
        {
            RepairedName = Files.SetAside(Path!, "reminders", Remaining(started));
            Repaired = true;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var problem = $"{Path} is unreadable and could not be moved to a recovery file ({e.Message}); nothing was changed";
            if (e is IOException && Files.IsBusy(e)) Busy = problem;
            else Failure ??= problem;
            return false;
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
            SaveProblem(path, e);
            return false;
        }
    }

    internal static byte[] Encode(ReminderFile file) => Json.Bytes(file.ToJson(), JsonStyle.Pretties);
    internal static ReminderFile Decode(ReadOnlySpan<byte> data)
    {
        CheckVersion(data);
        return ReminderFile.FromJson(Json.Parse(data));
    }

    private static void CheckVersion(ReadOnlySpan<byte> data)
    {
        // Future fields may be unreadable to this build. Inspect the version before decoding any of them.
        var version = Json.TopLevelProperty(data, "version"u8) is { } value ? Json.Long(value) : ReminderFile.CurrentVersion;
        if (version > ReminderFile.CurrentVersion) throw new ReminderFile.TooNew(version);
    }
}
