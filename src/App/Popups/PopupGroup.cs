using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace AgentReminders.App;

/// <summary>The kit's popup host with model-controlled group rows. The pinned PDPopupGroup
/// owns its own open/close state, so it cannot render a controlled PopupRow collection.</summary>
internal sealed class PopupGroup : Decorator
{
    private const int MaxRows = 5;
    private readonly Action<AlertItem, ActionButton> press;
    private readonly Action<Guid> toggle;
    private readonly Func<AlertItem, CardContent, FrameworkElement> actions;
    private readonly Border header = new(), more = new(), footer = new();
    private readonly PDStack rows = PD.V(6);
    private readonly List<Slot> slots = [];
    private CardContent? headerContent;
    private int overflow = -1;

    private sealed record Slot(PopupRow Row, Border Container);

    internal PopupGroup(Action<AlertItem, ActionButton> press, Action<Guid> toggle,
        Func<AlertItem, CardContent, FrameworkElement> actions)
    {
        (this.press, this.toggle, this.actions) = (press, toggle, actions);
        var surface = PopupStyles.Surface(PD.V(8, header, rows, more, footer), PDRadius.Window);
        surface.Padding = new Thickness(11);
        Child = surface;
    }

    internal void Show(AlertItem item, CardContent card, IReadOnlyList<PopupRow> all, bool held)
    {
        Tag = item.ID;
        if (card != headerContent)
        {
            headerContent = card;
            header.Child = PD.V(3, PD.Fill(PopupStyles.Source(),
                right: card.Close is { } close ? PopupStyles.Button(item, close, press) : null),
                PopupStyles.State(card));
            footer.Child = card.Primary is { } open ? PopupStyles.Button(item, open, press) : null;
            footer.Visibility = card.Primary is null ? Visibility.Collapsed : Visibility.Visible;
        }

        var wanted = all.Take(MaxRows).ToArray();
        if (!held)
        {
            for (var i = slots.Count - 1; i >= 0; i--)
            {
                if (i < wanted.Length && wanted[i].Item.ID == slots[i].Row.Item.ID) continue;
                slots.RemoveAt(i);
                rows.Children.RemoveAt(i);
            }
        }

        foreach (var (slot, index) in slots.Select((slot, index) => (slot, index)).ToArray())
        {
            var next = wanted.FirstOrDefault(row => row.Item.ID == slot.Row.Item.ID);
            // Keep the vacated space until the pointer leaves. Another row must not take
            // the place of the Dismiss button on which the user just clicked.
            slot.Container.Visibility = next is null ? Visibility.Hidden : Visibility.Visible;
            if (next is null || next == slot.Row) continue;
            slot.Container.Child = MakeRow(next);
            slots[index] = slot with { Row = next };
        }

        foreach (var (row, index) in wanted.Select((row, index) => (row, index)))
        {
            if (slots.Count >= MaxRows || slots.Any(slot => slot.Row.Item.ID == row.Item.ID)) continue;
            var at = held ? slots.Count : index;
            var container = new Border { Tag = row.Item.ID, Child = MakeRow(row) };
            slots.Insert(at, new(row, container));
            rows.Children.Insert(at, container);
        }

        var hidden = all.Count - slots.Count(s => s.Container.Visibility == Visibility.Visible);
        if (hidden == overflow) return;
        overflow = hidden;
        more.Child = hidden > 0 ? PopupStyles.Line($"+{hidden} more") : null;
        more.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border MakeRow(PopupRow row)
    {
        var (item, card, _, open) = row;
        var title = PopupStyles.Title(card.Title, open ? 0 : 2);
        var heading = PD.V(3, title, open ? null : PopupStyles.Line(card.Place ?? card.Quote, 2));
        var glyph = AppLook.Glyph(card.Symbol);
        var show = new PDButton("", () => toggle(item.ID), card.Title, PDButtonKind.Plain)
        {
            Content = PD.Fill(heading,
                left: new PDSign(PopupStyles.Role(card.Tone), glyph, 22).Margin(0, 0, 8),
                right: PD.Icon(open ? PDGlyph.Up : PDGlyph.Down, 10, PDColor.SecondaryInk).Margin(6)),
            Padding = new Thickness(0), Height = double.NaN, MinHeight = 30,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Focusable = false, Cursor = Cursors.Hand,
        }.Named(card.Title, open ? "Hide details" : "Show details");
        var close = PopupStyles.Close(item, card.Close, press);
        if (close is not null) close.VerticalAlignment = VerticalAlignment.Top;
        var details = open ? PD.V(6, PopupStyles.State(card), PopupStyles.Details(card with { Title = "" }), actions(item, card)) : null;
        var surface = PopupStyles.Surface(PD.V(4, PD.Fill(show, right: close), details), PDRadius.Card);
        surface.Padding = new Thickness(8, 5, 5, open ? 8 : 5);
        return surface;
    }
}
