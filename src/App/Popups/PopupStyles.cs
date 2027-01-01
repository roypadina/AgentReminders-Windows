using System.Windows;
using System.Windows.Controls;
using PadinaDesign;

namespace AgentReminders.App;

internal static class PopupStyles
{
    internal static PDRole Role(Tone tone) => tone switch
    {
        Tone.Turn => PDRole.Turn,
        Tone.Fix => PDRole.Fix,
        Tone.Waiting => PDRole.Waiting,
        Tone.Done => PDRole.Done,
        Tone.Quiet => PDRole.Quiet,
        _ => PDRole.News,
    };

    internal static PDStack Source() => PD.H(6,
        PDLook.AppIcon is { } icon ? new Image { Source = icon, Width = 15, Height = 15 }.Smooth() : null,
        PD.Text(AppLook.Name, PDFont.SmallStrong, PDColor.SecondaryInk));

    internal static FrameworkElement SourceLine(PDPill? state)
    {
        if (state is null) return Source();
        // Keep the state readable in narrow cards. Docking it first gives the app name
        // the remaining room, and left-aligning the panel keeps them adjacent at full width.
        var line = PD.Fill(Source(), right: PD.H(6, Dot(), state).Margin(6));
        line.HorizontalAlignment = HorizontalAlignment.Left;
        return line;
    }

    internal static PDSign Sign(CardContent card, double size) =>
        new(Role(card.Tone), AppLook.Glyph(card.KindSymbol ?? card.Symbol), size);

    internal static TextBlock Dot() => PD.Text("·", PDFont.SmallStrong, PDColor.SecondaryInk);

    internal static PDPill State(CardContent card) =>
        new(card.State, AppLook.Glyph(card.Symbol), Role(card.Tone), filled: true)
        {
            HorizontalAlignment = HorizontalAlignment.Left,
        };

    internal static TextBlock Title(string text, int lines = 0) =>
        PD.Said(text, PDFont.Title, wrap: lines != 1, lines: lines).Heading(2).Tip(text);

    internal static TextBlock? Line(string? text, int lines = 0) => string.IsNullOrEmpty(text) ? null :
        PD.Said(text, PDFont.Meta, PDColor.SecondaryInk, wrap: true, lines: lines);

    internal static PDStack Details(CardContent card) => PD.V(3,
        Line(string.IsNullOrEmpty(card.Title) || card.Title == card.Headline ? null : card.Title),
        Line(card.Place), Line(card.When), Line(card.Subtitle),
        Line(card.Quote) is { } note ? PD.Box(note, PDColor.Soft, PDRadius.Quote, 9, 6).Margin(0, 3) : null);

    internal static ContextMenu Menu(IEnumerable<AgentReminders.MenuEntry> entries, Action<AgentReminders.MenuEntry> select) =>
        PDMenu.Make(entries.Select(entry => entry.Separator ? null :
            new PDMenuEntry(entry.Title, () => select(entry), Enabled: entry.Enabled)));

    internal static Border Surface(UIElement body, double radius) => PD.Box(body, PDColor.Surface, radius, stroke: PDColor.Stroke);

    internal static PDButton Icon(string glyph, string name, Action run, string? tip = null) =>
        PDButton.OnlyIcon(glyph, name, run, PDButtonKind.Plain, 11).Named(name, tip ?? name).Tip(tip ?? name)
            .WithSize(24, 26);

    internal static PDButton? Close(AlertItem item, ActionButton? button, Action<AlertItem, ActionButton> press)
    {
        if (button is null) return null;
        var close = Icon(AppLook.Glyph(button.Symbol ?? "xmark"), button.Label, () => press(item, button), button.Tip);
        close.IsEnabled = button.Enabled;
        return close;
    }

    internal static PDButton Button(ActionButton button, Action run, bool useShort = false, bool plain = false, bool compact = false)
    {
        var glyph = button.Symbol is { } symbol ? AppLook.Glyph(symbol) : null;
        var iconOnly = glyph is not null && (compact || button.Display == ButtonDisplay.Icon);
        var text = iconOnly ? "" : (useShort ? button.Short : null) ?? button.Label;
        var kind = button.Prominent ? PDButtonKind.Filled : plain && button.Menu is null ? PDButtonKind.Plain : PDButtonKind.Quiet;
        var result = new PDButton(text, run, button.Tip ?? button.Label, kind, small: true,
            glyph: iconOnly || button.Display == ButtonDisplay.TitleAndIcon ? glyph : null, menu: button.Menu is not null)
        {
            Focusable = false,
            IsEnabled = button.Enabled && !button.Busy,
            Height = useShort ? 22 : 26,
        }.Named(button.Label, button.Tip ?? button.Label);
        if (iconOnly) result.Padding = new Thickness(8, 0, 8, 1);
        else if (useShort) result.Padding = new Thickness(9, 0, 9, 1);
        return result;
    }

    private static PDButton WithSize(this PDButton button, double width, double height)
    {
        (button.Width, button.Height, button.Focusable) = (width, height, false);
        return button;
    }
}
