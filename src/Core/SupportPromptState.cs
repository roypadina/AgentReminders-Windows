using System.Text.Json.Nodes;

namespace AgentReminders;

/// <summary>Bookkeeping for the support prompt, saved under supportPrompt.</summary>
internal sealed record SupportPromptState
{
    internal enum Answer { Support, Snooze, Never }

    internal ValueList<DateTimeOffset> ShownAt { get; init; } = [];
    internal DateTimeOffset? SnoozedUntil { get; init; }
    internal string? NeverVersion { get; init; }
    internal DateTimeOffset? NeverAt { get; init; }
    internal DateTimeOffset? SupportedAt { get; init; }

    internal const double Day = 24 * 3600;
    internal const int ActionsNeeded = 5;

    internal static SupportPromptState FromJson(JsonNode? json)
    {
        var o = Json.Object(json);
        return new()
        {
            ShownAt = o.Read("shownAt", x => Json.List(x, Json.Date2001)) ?? [],
            SnoozedUntil = o.Read("snoozedUntil", Json.Date2001),
            NeverVersion = o.Read("neverVersion", Json.Text),
            NeverAt = o.Read("neverAt", Json.Date2001),
            SupportedAt = o.Read("supportedAt", Json.Date2001),
        };
    }

    internal JsonObject ToJson() => Json.Object(
        ("shownAt", Json.Array(ShownAt.Select(x => (JsonNode?)x.Since2001()))), ("snoozedUntil", SnoozedUntil?.Since2001()),
        ("neverVersion", NeverVersion), ("neverAt", NeverAt?.Since2001()), ("supportedAt", SupportedAt?.Since2001()));

    internal bool MayAsk(DateTimeOffset now, DateTimeOffset installDate, int acted, string appVersion)
    {
        if (now < installDate.Plus(7 * Day) || acted < ActionsNeeded || now < SnoozedUntil) return false;
        if (SupportedAt is { } supported && now < supported.Plus(180 * Day)) return false;
        if (NeverAt is { } never && NeverVersion is { } version && (Major(appVersion) <= Major(version) || now < never.Plus(90 * Day)))
            return false;
        return ShownAt.Count(at => at > now.Plus(-365 * Day)) < 3;
    }

    // A quit with the card open saves no answer, so count it as a snooze.
    internal SupportPromptState RecordShown(DateTimeOffset now) => this with
    {
        ShownAt = [.. ShownAt.Where(at => at > now.Plus(-365 * Day)), now], SnoozedUntil = now.Plus(14 * Day),
    };

    internal SupportPromptState Record(Answer answer, DateTimeOffset now, string appVersion) => answer switch
    {
        Answer.Support => this with { SupportedAt = now },
        Answer.Snooze => this with { SnoozedUntil = now.Plus(14 * Day) },
        _ => this with { NeverVersion = appVersion, NeverAt = now },
    };

    internal static long Major(string version) => Text.Long(version.Split('.', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "") ?? 0;
}
