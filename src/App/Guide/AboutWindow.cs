using System.Windows;
using System.Windows.Controls;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace AgentReminders.App;

internal static class AboutWindow
{
    internal const double Width = 408;

    internal static FrameworkElement Content(string version, Action updates, Action support, Action guide,
        Action report, Action feature, Updater? updater = null)
    {
        var icon = new Image { Width = 96, Height = 96, Source = PDLook.AppIcon };
        var update = new PDButton("Check for Updates…", updates, "Open updates")
            { HorizontalAlignment = HorizontalAlignment.Center };
        if (updater is not null)
        {
            void Refresh(UpdateState _)
            {
                var command = UpdateMenu.Entry(updater);
                update.Label(command.Title);
                update.IsEnabled = command.Enabled;
            }
            update.Loaded += (_, _) => { updater.Changed += Refresh; Refresh(updater.State); };
            update.Unloaded += (_, _) => updater.Changed -= Refresh;
            Refresh(updater.State);
        }
        return V(12, icon,
            V(3, Center(AppLook.Name, PDFont.Sentence), Center($"Version {version}", PDFont.Meta, PDColor.SecondaryInk),
                update),
            V(8, Center("Made by Roy Padina", PDFont.Title),
                Center("I'm a software engineer from Israel who builds small, focused desktop tools to fix the little annoyances in my own day — then shares them free and open source. If this app saves you time, a coffee on Ko-fi keeps the next one coming. ☕", PDFont.Body),
                Buttons(new PDButton("Support on Ko-fi ☕", support, "Open Ko-fi in the browser", PDButtonKind.Filled),
                    new PDButton("GitHub", () => AppHost.Open(KitParts.Repository), "Open the source code in the browser")),
                Buttons(new PDButton("Report an issue", report, "Open a bug report", PDButtonKind.Plain),
                    new PDButton("Agent Reminders Guide", guide, "Open the tour", PDButtonKind.Plain))),
            Hairline(),
            V(8, Center("Have an idea, or want to help build it?", PDFont.Title),
                Center("Feature requests and pull requests are welcome. Ko-fi supporters go to the front of the queue.", PDFont.Caption, PDColor.SecondaryInk),
                Buttons(new PDButton("Request a feature", feature, "Open the feature request form"),
                    new PDButton("Contribute", () => AppHost.Open(KitParts.Repository + "/blob/main/CONTRIBUTING.md"), "How to help, on GitHub"))),
            Hairline(),
            Center("Updates by PadinaKit.\n© Roy Padina · MIT", PDFont.Caption, PDColor.SecondaryInk)).Margin(24, 24, 24, 24);
    }

    private static FrameworkElement Buttons(params UIElement[] buttons) => new PDFlow(8, buttons) { HorizontalAlignment = HorizontalAlignment.Center };

    private static TextBlock Center(string text, PDFont font, string color = PDColor.Ink)
    {
        var words = Said(text, font, color, wrap: true);
        words.TextAlignment = TextAlignment.Center;
        return words;
    }
}
