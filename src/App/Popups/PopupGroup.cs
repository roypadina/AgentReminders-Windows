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
    private readonly Action<AlertItem> toggle;
    private readonly Func<AlertItem, CardContent, FrameworkElement?> actions;
    private readonly Border header = new(), more = new(), footer = new();
    private readonly PDStack rows = PD.V(6);
    private readonly List<Slot> slots = [];
    private readonly ScrollViewer scroll;
    private CardContent? headerContent;
    private bool rowHasMainAction;
    private int overflow = -1;

    private sealed record Slot(PopupRow Row, Border Container);

    internal PopupGroup(Action<AlertItem, ActionButton> press, Action<AlertItem> toggle,
        Func<AlertItem, CardContent, FrameworkElement?> actions)
    {
        (this.press, this.toggle, this.actions) = (press, toggle, actions);
        scroll = new ScrollViewer
        {
            Content = rows, Focusable = false, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        // The kit's height, fixed: a changed count moves no row under the pointer.
        header.Height = 43;
        var bottom = PD.Fill(more, right: footer).Margin(0, 8);
        var surface = PopupStyles.Surface(PD.Fill(scroll, top: header, bottom: bottom),
            PDRadius.Group + PDRadius.Window).Color(Border.BackgroundProperty, PDColor.Hero);
        surface.Padding = new Thickness(11);
        Child = surface;
    }

    internal void Show(AlertItem item, CardContent card, IReadOnlyList<PopupRow> all, bool held)
    {
        Tag = item.ID;
        var rowMain = all.Any(row => row.Content.Primary?.Short is not null);
        if (card != headerContent || rowMain != rowHasMainAction)
        {
            (headerContent, rowHasMainAction) = (card, rowMain);
            // Without room for both, the app's name is cut, never the count.
            var top = PD.Fill(PopupStyles.Source(), right: PD.H(6, PopupStyles.Dot(),
                PD.Icon(AppLook.Glyph(card.Symbol), 12, PDColor.RoleInk(PopupStyles.Role(card.Tone))), PopupStyles.Title(card.State, 1)).Margin(6));
            top.HorizontalAlignment = HorizontalAlignment.Left;
            header.Child = PD.Fill(top,
                right: card.Close is { } close ? PopupStyles.Button(close, () => press(item, close)).Margin(6) : null);
            header.Margin = new Thickness(0, 0, 0, 8);
            if (card.Primary is { } open)
            {
                var button = PopupStyles.Button(open with { Prominent = open.Prominent && !rowMain }, () => press(item, open));
                footer.Child = button;
            }
            else footer.Child = null;
            footer.Visibility = card.Primary is null ? Visibility.Collapsed : Visibility.Visible;
        }

        var wanted = held && slots.Count > 0 ? all : all.Take(MaxRows).ToArray();
        var keepSlots = held && slots.Count > 0;
        if (!held)
        {
            for (var i = slots.Count - 1; i >= 0; i--)
            {
                if (i < wanted.Count && wanted[i].Item.ID == slots[i].Row.Item.ID) continue;
                slots.RemoveAt(i);
                rows.Children.RemoveAt(i);
            }
        }

        foreach (var (slot, index) in slots.Select((slot, index) => (slot, index)).ToArray())
        {
            var next = wanted.FirstOrDefault(row => keepSlots ? NotificationPanels.SameFire(row.Item, slot.Row.Item)
                : row.Item.ID == slot.Row.Item.ID);
            // Keep the vacated space until the pointer leaves. Another row must not take
            // the place of the Dismiss button on which the user just clicked.
            slot.Container.Visibility = next is null ? Visibility.Hidden : Visibility.Visible;
            if (next is null || next == slot.Row || keepSlots && next.Expanded == slot.Row.Expanded) continue;
            slot.Container.Child = MakeRow(next);
            slots[index] = slot with { Row = next };
        }

        if (!keepSlots)
            foreach (var (row, index) in wanted.Select((row, index) => (row, index)))
            {
                if (slots.Count >= MaxRows || slots.Any(slot => slot.Row.Item.ID == row.Item.ID)) continue;
                var container = new Border { Tag = row.Item.ID, Child = MakeRow(row) };
                slots.Insert(index, new(row, container));
                rows.Children.Insert(index, container);
            }

        var hidden = all.Count - slots.Count(s => s.Container.Visibility == Visibility.Visible);
        if (hidden == overflow) return;
        overflow = hidden;
        more.Child = hidden > 0 ? PopupStyles.Line($"+{hidden} more") : null;
        more.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal IEnumerable<PopupRow> DrawnRows() =>
        slots.Where(slot => slot.Container.IsVisible).Select(slot => slot.Row);

    internal IEnumerable<PopupRow> VisibleRows()
    {
        if (scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) is not ScrollContentPresenter viewport ||
            !viewport.IsArrangeValid || !viewport.IsVisible) yield break;

        var clip = new Rect(viewport.RenderSize);
        foreach (var slot in slots)
        {
            if (!slot.Container.IsVisible || !slot.Container.IsArrangeValid) continue;
            var bounds = slot.Container.TransformToVisual(viewport).TransformBounds(new Rect(slot.Container.RenderSize));
            bounds.Intersect(clip);
            if (bounds.Width > 0 && bounds.Height > 0) yield return slot.Row;
        }
    }

    private Border MakeRow(PopupRow row)
    {
        var (item, card, _, open) = row;
        var direction = open ? "Hide details" : "Show details";
        var chevron = PopupStyles.Icon(open ? PDGlyph.Up : PDGlyph.Down, direction, () => toggle(item));
        var close = PopupStyles.Close(item, card.Close, press);
        var top = PD.Fill(PopupStyles.State(card), right: PD.H(0, chevron, close));
        var title = string.IsNullOrEmpty(card.Title) ? null :
            new PDButton("", () => toggle(item), card.Title, PDButtonKind.Plain)
            {
                Content = PopupStyles.Title(card.Title, open ? 0 : 2), Padding = new Thickness(0), Height = double.NaN,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Focusable = false, Cursor = Cursors.Hand,
            }.Named(card.Title, direction);
        var sign = new Border { Child = PopupStyles.Sign(card, 28), VerticalAlignment = VerticalAlignment.Top }.Margin(0, 4, 10);
        var header = PD.Fill(PD.V(1, top, title,
            open ? PopupStyles.Details(card with { Title = "" }) : null), left: sign);

        var surface = PopupStyles.Surface(PD.V(6, header, open ? actions(item, card) : null), PDRadius.Card);
        surface.Padding = new Thickness(8, 5, 5, 8);
        return surface;
    }
}
