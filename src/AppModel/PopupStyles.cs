using System.Text.Json.Nodes;

namespace AgentReminders;

internal enum PopupCase { Due, Returned, RanAutomatically }
internal enum PopupStyle { Capsule, Hairline }
internal enum GroupRows { Click, Always }

internal static class PopupStyles
{
    internal const double UnhandledAfter = 600;
    internal static PopupCase Of(Reminder r, DateTimeOffset now) =>
        r.SnoozedUntil is not null || now.Since(r.FireAt) >= UnhandledAfter ? PopupCase.Returned : PopupCase.Due;

    internal static string Label(this PopupCase @case) => @case switch
    {
        PopupCase.Due => "When a reminder comes due",
        PopupCase.Returned => "When it comes back",
        _ => "After an automatic run",
    };

    internal static PopupStyle Style(this PopupCase @case, IReadOnlyDictionary<PopupCase, PopupStyle> styles) =>
        styles.GetValueOrDefault(@case, @case == PopupCase.Returned ? PopupStyle.Hairline : PopupStyle.Capsule);

    internal static Dictionary<PopupCase, PopupStyle> Decode(JsonNode? node)
    {
        var styles = new Dictionary<PopupCase, PopupStyle>();
        if (node is JsonObject map)
            foreach (var (key, value) in map)
                if (RawValue.Parse<PopupCase>(key) is { } @case && RawValue.Parse<PopupStyle>(Json.AsText(value) ?? "") is { } style)
                    styles[@case] = style;
        return styles;
    }
}

internal sealed class PopupState(PopupStyle style)
{
    internal PopupStyle Style { get; private set; } = style;
    internal PopupStyle Target { get; private set; } = style;
    internal bool Pinned { get; set; }
    internal bool Held { get; private set; }

    internal void SetTarget(PopupStyle target)
    {
        Target = target;
        if (Held || Style == Target) return;
        Style = Target;
        Pinned = false;
    }

    internal void Hold(bool pointer, bool menu, bool dragging)
    {
        Held = pointer || menu || dragging;
        SetTarget(Target);
    }
}
