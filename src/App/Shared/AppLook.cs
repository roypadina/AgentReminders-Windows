using System.Windows;
using PadinaDesign;

namespace AgentReminders.App;

internal static class AppLook
{
    internal const string Name = "Agent Reminders";

    /// <summary>The library with this app's name, picture and color, as on the Mac. `dark` null: as Windows has it.</summary>
    internal static void Start(Application app, bool? dark = null) =>
        PDLook.Start(app, Name, new PDAccent(Look.LightAccent, Look.DarkAccent), AppIcon.Picture(), dark);

    /// <summary>The icon for a symbol name from AppModel (the Mac's names), in Windows' icon font.</summary>
    internal static string Glyph(string symbol) => symbol switch
    {
        "bell" or "bell.badge" or "bell.badge.fill" => PDGlyph.Bell,
        "terminal" => "\uE756",
        "plus.bubble" => PDGlyph.Chat,
        "plus" => PDGlyph.Add,
        "arrow.uturn.backward" or "arrow.uturn.backward.circle" => PDGlyph.Undo,
        "info.circle" => PDGlyph.Info,
        "clock.arrow.circlepath" => "\uE81C",
        "clock.badge.exclamationmark" or "hourglass" => PDGlyph.Clock,
        "moon.zzz" => "\uE708",
        "exclamationmark.circle" => PDGlyph.Important,
        "questionmark.circle" => "\uE897",
        "arrow.clockwise" => PDGlyph.Refresh,
        "exclamationmark.triangle" or "exclamationmark.triangle.fill" or "bolt.trianglebadge.exclamationmark" => PDGlyph.Warning,
        "bolt.circle" or "bolt.fill" or "bolt.slash" => "\uE945",
        "checkmark" or "checkmark.circle" or "checkmark.circle.fill" => PDGlyph.Check,
        "xmark" or "xmark.circle" or "minus.circle" => PDGlyph.Close,
        "doc.on.doc" => PDGlyph.Copy,
        "doc.text" => PDGlyph.File,
        "eye" => "\uE890",
        "folder" => PDGlyph.Folder,
        "gearshape" => PDGlyph.Gear,
        "globe" => PDGlyph.Globe,
        "iphone" => "\uE8EA",
        "ladybug" => "\uEBE8",
        "macwindow" => "\uE737",
        "play.fill" => "\uE768",
        "arrow.down.circle" => PDGlyph.Download,
        "sparkles" => "\uE735",
        "rectangle.3.group" or "rectangle.stack" => "\uE8A9",
        _ => PDGlyph.Info,
    };
}
