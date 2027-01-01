using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace AgentReminders.App;

/// <summary>Fit actions like the kit popup: shorten the last eligible buttons before wrapping.</summary>
internal sealed class PopupActionRow : Decorator
{
    private const double Gap = 6;
    private readonly (FrameworkElement Full, FrameworkElement? Compact, Border Slot)[] parts;
    private readonly bool keepDetailsTogether;

    internal PopupActionRow(IEnumerable<(FrameworkElement Full, FrameworkElement? Compact)> buttons, bool keepDetailsTogether)
    {
        this.keepDetailsTogether = keepDetailsTogether;
        parts = buttons.Select(b => (b.Full, b.Compact, new Border { Child = b.Full })).ToArray();
        Child = new PDFlow(Gap, [.. parts.Select(p => p.Slot)]);
    }

    protected override Size MeasureOverride(Size room)
    {
        static double Width(FrameworkElement part)
        {
            part.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return part.DesiredSize.Width;
        }

        var full = parts.Select(p => Width(p.Full)).ToArray();
        var compact = parts.Select((p, i) => p.Compact is { } small ? Width(small) : full[i]).ToArray();
        var count = parts.Length;
        var wide = full.Sum() + Gap * (count - 1);
        if (keepDetailsTogether && wide > room.Width + 0.5)
        {
            // With the details and copy pair on the next line, fit the controls that precede it.
            count--;
            wide -= full[^1] + Gap;
        }
        var over = wide - room.Width;
        var savings = full.Take(count).Sum() - compact.Take(count).Sum();
        if (over > savings + 0.5) over = 0; // Another line is needed even with icons. Show the full labels.

        for (var i = parts.Length - 1; i >= 0; i--)
        {
            var (words, icon, slot) = parts[i];
            var shrink = i < count && over > 0.5 && compact[i] < full[i];
            var next = shrink ? icon : words;
            if (slot.Child != next) slot.Child = next;
            if (shrink) over -= full[i] - compact[i];
        }
        return base.MeasureOverride(room);
    }
}
