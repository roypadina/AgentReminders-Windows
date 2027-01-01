using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;

namespace AgentReminders.App;

/// <summary>The popup contents shared by the live PDPopup and the offscreen pictures.</summary>
internal sealed class AlertPanel : ContentControl
{
    private const double CardWidth = 420;
    private readonly Action<AlertItem, ActionButton> press;
    private readonly Action<AlertItem> toggle, pin;
    private readonly Action<AlertItem, ActionButton, FrameworkElement> menu;
    private PopupGroup? group;
    private bool pinned;
    private Size room = new(CardWidth, 580);

    internal PopupView View { get; private set; } = PopupView.Empty;

    internal AlertPanel(Action<AlertItem, ActionButton> press, Action<AlertItem> toggle, Action<AlertItem> pin,
        Action<AlertItem, ActionButton, FrameworkElement> menu)
    {
        (this.press, this.toggle, this.pin, this.menu) = (press, toggle, pin, menu);
        (Focusable, HorizontalContentAlignment, VerticalContentAlignment) = (false, HorizontalAlignment.Stretch, VerticalAlignment.Stretch);
        Content = single;
    }

    private readonly ScrollViewer single = new()
    {
        Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    internal void Fit(Size area)
    {
        room = area;
        Resize();
    }

    internal IEnumerable<PopupRow> DrawnRows() => group?.DrawnRows() ?? [];

    internal IEnumerable<PopupRow> VisibleRows() => group?.VisibleRows() ?? [];

    private void Resize()
    {
        Width = Math.Min(room.Width, View.Item?.Kind == NoticeKind.Mark ? MarkToast.Width : CardWidth);
        MaxHeight = room.Height;
    }

    internal void Show(PopupView view, bool held = false, bool keptOpen = false)
    {
        var previous = View;
        View = view;
        Resize();
        if (view.Item is not { } item || view.Content is not { } card)
        {
            group = null;
            single.Content = null;
            Content = single;
            return;
        }

        if (item.Kind == NoticeKind.Block)
        {
            if (group is null || previous.Item?.ID != item.ID)
            {
                group = new PopupGroup(press, toggle, (row, content) => Actions(row, content, group: true));
                single.Content = null;
                Content = group;
            }
            group.Show(item, card, view.Rows, held);
        }
        else if (previous != view || pinned != keptOpen)
        {
            group = null;
            pinned = keptOpen;
            single.Content = item.Kind == NoticeKind.Mark ? MarkToast.Make(item, card, press) : Card(item, card, view, keptOpen);
            Content = single;
        }
    }

    private Border Card(AlertItem item, CardContent card, PopupView view, bool keptOpen)
    {
        var capsule = view.Style == PopupStyle.Capsule;
        var closed = capsule && !view.Expanded;
        var close = PopupStyles.Close(item, card.Close, press);
        var keep = capsule
            ? PopupStyles.Icon(keptOpen ? "\uE77A" : "\uE718", keptOpen ? "Unpin" : "Keep open", () => pin(item))
            : null;
        var text = card.Headline ?? card.State;
        var state = text == card.State ? null : PopupStyles.State(card);
        var source = PD.Fill(PopupStyles.SourceLine(state), right: PD.H(4, keep, close));
        var title = string.IsNullOrEmpty(text) ? null : PopupStyles.Title(text, closed ? 2 : 0);
        var surface = capsule ? Capsule() : Hairline();
        if (closed) surface.MouseLeftButtonUp += (_, _) => pin(item);
        surface.Tag = item.ID;
        return surface;

        Border Capsule()
        {
            FrameworkElement headline = new Border();
            if (title is not null)
                headline = new PDButton("", () => pin(item), "Keep open", PDButtonKind.Plain)
                {
                    Content = title, Focusable = false, Height = double.NaN, Padding = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                }.Named(text);

            var primary = card.Primary is { } step ? Button(item, step, useShort: true).Margin(8) : null;
            if (primary is not null) primary.VerticalAlignment = VerticalAlignment.Top;
            var titleLine = PD.Fill(headline, right: primary);
            var header = PD.V(2, source, titleLine);
            var sign = AtTop(PopupStyles.Sign(card, 32)).Margin(0, 6, 10);
            var top = PD.Fill(header, left: sign).Margin(0, 6, 0, 6);
            var details = closed ? null : PD.V(6, PopupStyles.Details(card with { When = null }),
                Actions(item, card, includePrimary: false)).Margin(42, 0, 0, 10);
            var surface = PopupStyles.Surface(PD.V(0, top, details), 2 * PDRadius.Card);
            surface.Padding = new Thickness(15, 0, 13, 0);
            surface.MinHeight = 56;
            return surface;
        }

        Border Hairline()
        {
            var sign = AtTop(PopupStyles.Sign(card, 28)).Margin(0, 0, 12);
            var body = PD.Fill(PD.V(2, title, PopupStyles.Details(card)), left: sign).Margin(0, 9);
            var surface = PopupStyles.Surface(PD.V(0, source, body,
                Actions(item, card, plain: true)?.Margin(0, 11)), 2 * PDRadius.Window);
            surface.Padding = new Thickness(13, 9, 11, 12);
            return surface;
        }

        static Border AtTop(UIElement icon) => new() { Child = icon, VerticalAlignment = VerticalAlignment.Top };
    }

    private FrameworkElement? Actions(AlertItem item, CardContent card, bool includePrimary = true, bool plain = false, bool group = false)
    {
        var buttons = (includePrimary ? card.Buttons : card.Actions ?? []).ToArray();
        if (buttons.Length == 0) return null;
        var parts = new List<(FrameworkElement Full, FrameworkElement? Compact)>();
        var pairDetails = group && buttons.Length >= 2 && buttons[^2].Kind == ActionKind.Details &&
            buttons[^1].Kind == ActionKind.CopyForAgent;
        for (var i = 0; i < buttons.Length; i++)
        {
            var button = buttons[i];
            var control = Button(item, button, plain: plain);
            if (i + 1 < buttons.Length && buttons[i + 1] is { Kind: ActionKind.SnoozeOptions } choices)
            {
                // The two halves stay together even when the actions wrap.
                parts.Add((PD.H(1, control, Button(item, choices)), null));
                i++;
            }
            else if (pairDetails && i == buttons.Length - 2)
            {
                parts.Add((PD.H(6, control, Button(item, buttons[^1])), null));
                break;
            }
            else
            {
                var compact = group && button.Prominent && button.Short is { } label && label != button.Label
                    ? Button(item, button, useShort: true)
                    : button is { Prominent: false, Display: not ButtonDisplay.Icon, Symbol: not null }
                        ? Button(item, button, plain: plain, compact: true) : null;
                parts.Add((control, compact));
            }
        }
        return new PopupActionRow(parts, pairDetails);
    }

    private PDButton Button(AlertItem item, ActionButton button, bool useShort = false, bool plain = false, bool compact = false)
    {
        if (button.Menu is null)
            return PopupStyles.Button(button, () => press(item, button), useShort, plain, compact);
        PDButton? anchor = null;
        anchor = PopupStyles.Button(button, () => menu(item, button, anchor!));
        return anchor;
    }
}
