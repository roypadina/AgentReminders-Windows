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
    private readonly Action<Guid> toggle, pin;
    private readonly Action<AlertItem, ActionButton, FrameworkElement> menu;
    private PopupGroup? group;
    private bool pinned;
    private Size room = new(CardWidth, 580);

    internal PopupView View { get; private set; } = PopupView.Empty;

    internal AlertPanel(Action<AlertItem, ActionButton> press, Action<Guid> toggle, Action<Guid> pin,
        Action<AlertItem, ActionButton, FrameworkElement> menu)
    {
        (this.press, this.toggle, this.pin, this.menu) = (press, toggle, pin, menu);
        (Focusable, HorizontalContentAlignment, VerticalContentAlignment) = (false, HorizontalAlignment.Stretch, VerticalAlignment.Stretch);
        Content = new ScrollViewer
        {
            Focusable = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = Body,
        };
    }

    private Border Body { get; } = new();

    internal void Fit(Size area)
    {
        room = area;
        Resize();
    }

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
            Body.Child = null;
            return;
        }

        if (item.Kind == NoticeKind.Block)
        {
            if (group is null || previous.Item?.ID != item.ID)
            {
                group = new PopupGroup(press, toggle, Actions);
                Body.Child = group;
            }
            group.Show(item, card, view.Rows, held);
        }
        else if (previous != view || pinned != keptOpen)
        {
            group = null;
            pinned = keptOpen;
            Body.Child = item.Kind == NoticeKind.Mark ? MarkToast.Make(item, card, press) : Card(item, card, view, keptOpen);
        }
    }

    private FrameworkElement Card(AlertItem item, CardContent card, PopupView view, bool keptOpen)
    {
        var capsule = view.Style == PopupStyle.Capsule;
        var closed = capsule && !view.Expanded;
        var close = PopupStyles.Close(item, card.Close, press);
        var keep = capsule
            ? PopupStyles.Icon(keptOpen ? "\uE77A" : "\uE718", keptOpen ? "Unpin" : "Keep open", () => pin(item.ID))
            : null;
        var title = PopupStyles.Title(card.Headline ?? card.Title, closed ? 2 : 0);
        FrameworkElement headline = title;
        if (capsule)
        {
            // Clicking the same headline that opens on hover pins it in place.
            headline = new PDButton("", () => pin(item.ID), "Keep open", PDButtonKind.Plain)
            {
                Content = title, Focusable = false, Height = double.NaN, Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            }.Named(card.Headline ?? card.Title);
        }
        var words = capsule
            ? PD.Fill(headline, left: new PDSign(PopupStyles.Role(card.Tone), AppLook.Glyph(card.Symbol), 20).Margin(0, 0, 7))
            : headline;
        var source = PD.Fill(PopupStyles.Source(), right: PD.H(2, keep, close));
        var detail = capsule ? card with { When = null } : card;
        var surface = PopupStyles.Surface(PD.V(5, source, capsule ? null : PopupStyles.State(card), words,
            closed ? null : PD.V(6, capsule ? PopupStyles.State(card) : null, PopupStyles.Details(detail), Actions(item, card))),
            capsule && closed ? 20 : PDRadius.Window);
        surface.Padding = closed ? new Thickness(12, 5, 8, 8) : new Thickness(13, 8, 10, 12);
        if (!capsule)
        {
            surface.BorderThickness = new Thickness(2, 1, 1, 1);
            surface.Color(Border.BorderBrushProperty, PDColor.RoleCircle(PopupStyles.Role(card.Tone)));
        }
        if (closed) surface.MouseLeftButtonUp += (_, _) => pin(item.ID);
        surface.Tag = item.ID;
        return surface;
    }

    private PDFlow Actions(AlertItem item, CardContent card)
    {
        var row = new PDFlow(6);
        var buttons = card.Buttons.ToArray();
        for (var i = 0; i < buttons.Length; i++)
        {
            var button = buttons[i];
            var control = Button(item, button);
            if (i + 1 < buttons.Length && buttons[i + 1] is { Kind: ActionKind.SnoozeOptions } choices)
            {
                // Keep the two halves together if the actions wrap.
                row.Children.Add(PD.H(1, control, Button(item, choices)));
                i++;
            }
            else row.Children.Add(control);
        }
        return row;
    }

    private PDButton Button(AlertItem item, ActionButton button)
    {
        if (button.Menu is null) return PopupStyles.Button(item, button, press);
        PDButton? control = null;
        control = PopupStyles.Icon(PDGlyph.Down, button.Label, () => menu(item, button, control!), button.Tip);
        control.IsEnabled = button.Enabled;
        return control;
    }
}
