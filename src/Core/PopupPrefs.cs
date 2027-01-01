using System.Text.Json.Nodes;

namespace AgentReminders;

/// <summary>Sparse switches for every agent, with per-agent overrides. Missing means on, or no override.</summary>
internal sealed record PopupPrefs
{
    internal enum Kind { Due, Ran, Marks }

    internal static string Title(Kind kind) => kind switch
    {
        Kind.Due => "When a reminder comes due",
        Kind.Ran => "After an automatic run",
        _ => "When an agent marks it seen or done",
    };

    internal const double MarkSeconds = 5;
    internal ValueMap<string, bool> Values { get; init; } = [];

    internal PopupPrefs() { }
    internal PopupPrefs(ValueMap<string, bool> values) => Values = values;

    internal static PopupPrefs FromJson(JsonNode? raw) => new(raw is JsonObject o
        ? o.Where(x => Json.AsFlag(x.Value) is not null).ToValueMap(x => x.Key, x => Json.AsFlag(x.Value)!.Value)
        : []);

    internal JsonObject ToJson() => Json.Map(Values, on => on);

    internal static string Key(Kind kind, AgentKind? agent) => agent is { } a ? $"{a.Raw()}.{kind.Raw()}" : kind.Raw();
    internal bool All(Kind kind) => Values.Find(Key(kind, null)) ?? true;
    internal bool? Override(Kind kind, AgentKind agent) => Values.Find(Key(kind, agent));

    internal PopupPrefs Set(Kind kind, AgentKind? agent, bool? on)
    {
        var key = Key(kind, agent);
        return this with
        {
            Values = on is null || agent is null && on == true ? Values.Remove(key) : Values.SetItem(key, on.Value),
        };
    }

    internal static AgentKind? Agent(Reminder r) =>
        r.OriginAgent ?? (r.Action is ReminderAction.Resume or ReminderAction.New ? r.Agent : null);

    internal bool Shows(Kind kind, Reminder r) => (Agent(r) is { } agent ? Override(kind, agent) : null) ?? All(kind);
    internal static bool MarkExpired(DateTimeOffset shownAt, DateTimeOffset now, bool held) => !held && now.Since(shownAt) >= MarkSeconds;
}
