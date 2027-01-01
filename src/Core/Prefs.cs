using System.Text.Json.Nodes;

namespace AgentReminders;

/// <summary>One saved JSON object with the Mac's keys. Unknown settings survive read-change-write under settings.lock.</summary>
internal sealed class Prefs
{
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);
    private readonly string? path;
    private readonly Lock gate = new();
    private readonly JsonObject memory;

    private Prefs(string? path, JsonObject memory) => (this.path, this.memory) = (path, memory);

    internal static string DefaultPath => Path.Combine(AppHome.Folder, "settings.json");
    internal static Prefs File(string? path = null) => new(Path.GetFullPath(path ?? DefaultPath), []);
    internal static Prefs Memory(params ReadOnlySpan<(string Key, JsonNode? Value)> values)
    {
        var memory = new JsonObject();
        foreach (var (key, value) in values)
            if (value is not null) memory[key] = Json.Copy(value);
        return new(null, memory);
    }

    /// <summary>Files are replaced whole. A snapshot never creates the lock file.</summary>
    internal JsonObject Snapshot(TimeSpan? patience = null, bool strict = false)
    {
        if (path is null)
        {
            lock (gate) return (JsonObject)memory.DeepClone();
        }
        return Load(patience) ?? (strict ? throw new IOException("settings.json is unreadable") : new JsonObject());
    }

    internal JsonNode? Get(string key)
    {
        lock (gate) return Json.Copy(Load()?[key]);
    }

    /// <summary>Null removes the key. A lock or write failure throws. <paramref name="wait"/> is for the lock and the write together.</summary>
    internal void Set(string key, JsonNode? value, TimeSpan? wait = null)
    {
        lock (gate)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var held = path is null ? null : Files.Lock(Path.Combine(Path.GetDirectoryName(path)!, "settings.lock"), wait ?? LockWait);
            var stored = Load(wait is null ? null : TimeSpan.Zero);
            var updated = stored ?? new JsonObject();
            if (value is null) updated.Remove(key);
            else updated[key] = Json.Copy(value);
            if (path is null) return;
            if (stored is null) Files.SetAside(path, "settings");
            Files.Write(path, Json.Bytes(updated, JsonStyle.Pretties), wait - clock.Elapsed);
        }
    }

    internal void Remove(string key) => Set(key, null);

    private JsonObject? Load(TimeSpan? patience = null)
    {
        if (path is null) return memory;
        AppHome.Guard(path);
        return Files.Read(path, patience) is { } data ? Json.TryParse(data) as JsonObject : [];
    }
}
