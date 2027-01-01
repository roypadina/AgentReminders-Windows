using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace AgentReminders.App;

internal static class WelcomeWindow
{
    internal const double Width = 480, Height = 780;

    internal static PDWindow Create(Func<bool> starts, Action<bool> startup, UsageData usage, Action support, Action agents)
    {
        PDWindow window = null!;
        var toggle = SettingsViews.ToggleSetting("Start with Windows", starts, on =>
        {
            startup(on);
            return starts() == on;
        });
        var content = Content(toggle, usage, support,
            () => { window.Close(); agents(); }, () => window.Close());
        window = new PDWindow("Welcome", content, Width, Height, resizes: false);
        window.Activated += (_, _) => toggle.On = starts();
        window.Closed += (_, _) => usage.AwaitingWelcome = false;
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; window.Close(); }
        };
        return window;
    }

    internal static FrameworkElement Content(FrameworkElement startup, UsageData usage, Action support, Action agents, Action done)
    {
        var logo = new Image { Source = PDLook.AppIcon, Width = 56, Height = 56, VerticalAlignment = VerticalAlignment.Top };
        var intro = V(16,
            Fill(V(4, Said("Welcome to Agent Reminders", PDFont.Sentence, wrap: true),
                Detail("Your coding agent says it will check again in three days. Agent Reminders makes that true: the agent leaves a reminder, and when it is due one click brings the same session back.")), left: logo.Margin(0, 0, 12)),
            Row("clock.arrow.circlepath", "Agent Reminders lives in the tray.",
                "Its icon shows a dot when a reminder is due, and a count if you have it on in Settings. Click it for what is due and what comes next."),
            Row("terminal", "Agents add reminders with agent-reminders.",
                "Set Up Agents teaches Claude Code and Codex the command. Reminders wait for your click unless you allow automatic runs in Settings › Agents and the reminder is set to run automatically."),
            Row("questionmark.circle", "Icon missing?",
                "Look behind the arrow at the corner of the taskbar, or go to Windows Settings › Personalization › Taskbar. Open Agent Reminders again from Start to get its window."),
            new PDGroup("", "Recommended: Agent Reminders can only alert you while it is open.", null, startup),
            new PDGroup("", new PDLine("Free and open source",
                "If Agent Reminders saves you time, a coffee on Ko-fi keeps the next one coming.",
                new PDButton("Support on Ko-fi ☕", support, "Open Ko-fi in the browser")))).Margin(24, 24, 24, 16);
        var buttons = V(12, UsageSettings.WelcomeGroup(usage, "Settings › General › Usage Data"),
            Fill(new Border(), left: new PDButton("Set Up Agents…", agents, "Teach Claude Code and Codex the agent-reminders command"),
                right: new PDButton("Done", done, "Close (Enter)", PDButtonKind.Filled).Default())).Margin(24, 12, 24, 24);
        var footer = new Border { Child = V(0, Hairline(), buttons) }.Color(Border.BackgroundProperty, PDColor.Window);
        // The consent switch is alongside the actions regardless of desktop height.
        var body = new PDScroll(intro) { ClipToBounds = true };
        foreach (var (part, order) in new (FrameworkElement, int)[] { (body, 0), (footer, 1) })
        {
            KeyboardNavigation.SetTabNavigation(part, KeyboardNavigationMode.Local);
            KeyboardNavigation.SetTabIndex(part, order);
        }
        DockPanel.SetDock(footer, Dock.Bottom);
        return new DockPanel { Children = { footer, body } };
    }

    private static FrameworkElement Row(string symbol, string title, string detail) =>
        Fill(V(2, Said(title, PDFont.Title, wrap: true), Detail(detail)),
            left: StatusPanel.Sign(Tone.News, symbol).Margin(0, 0, 12));

    private static TextBlock Detail(string text) => Said(text, PDFont.Body, PDColor.SecondaryInk, wrap: true);
}
