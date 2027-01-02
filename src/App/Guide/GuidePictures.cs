using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace AgentReminders.App;

/// <summary>Windows controls and model content, drawn from fixture reminders. The kit makes each picture inert.</summary>
internal static class GuidePictures
{
    internal static FrameworkElement UpdateNotices() => Picture(UpdateReady());

    internal static FrameworkElement UpdateReady()
    {
        var app = new KitApp
        {
            Name = AppLook.Name, Slug = KitParts.Slug, Version = "0.7.0", DataFolder = "",
            Repo = new("https://example.invalid/reminders"), UpdateFeed = new("https://example.invalid/appcast.xml"),
            UpdateKey = "pictures only",
        };
        var kept = new KitStore(null);
        kept.Set("updates.offeredVersion", "0.9.0.0");
        kept.Set("updates.offeredVersionText", "0.9.0");
        var host = new UpdaterHost(() => null, _ => Task.CompletedTask, () => { }, run => run(), () => TimeSpan.Zero);
        using var updater = new Updater(app, kept, host) { PopUp = UpdatePopUp.Weekly };
        return new PDPane(UpdateSettings.Group(updater)) { Width = 550 };
    }

    internal static FrameworkElement History()
    {
        var store = Fixtures.HistoryStore();
        var host = new GuideHost();
        var view = new MainView(store, host, new MainWindows(store, host)) { Width = 680, Height = 420 };
        store.Main.SetSearch(store, "deploy soak");
        view.HistoryFeed.OpenId = ReminderNotices.Id(store.Reminder("1a2b3c4d")!);
        view.ShowHistory(focus: false);
        return Picture(view);
    }

    internal static FrameworkElement AgentsSet() => Picture(new Border
    {
        Width = 470,
        CornerRadius = new CornerRadius(9),
        Padding = new Thickness(14),
        Child = V(10, Said("""
            PS> agent-reminders add --in 3d --resume-self `
                --title "Check the deploy soak" `
                --prompt "Check the error rate and report."
            """, PDFont.Code, wrap: true),
            Said("Reminder e277641e set for Fri at 9:00 (in 3d): resume this session.", PDFont.Code, PDColor.Accent, wrap: true)),
    }.Color(Border.BackgroundProperty, PDColor.Surface));

    internal static FrameworkElement Panel()
    {
        var content = new StatusPanel(Fixtures.SampleStore(), _ => { }, () => [])
        {
            Width = StatusPanel.PanelWidth,
            Height = StatusPanel.PanelHeight,
        }.Color(StatusPanel.BackgroundProperty, PDColor.Window);
        return Picture(content);
    }

    internal static FrameworkElement Resume()
    {
        using var store = Fixtures.SampleStore();
        return Picture(Popup(store, AlertItem.Due(store.Reminder("1a2b3c4d")!), PopupStyle.Capsule, open: true));
    }

    internal static FrameworkElement Snooze()
    {
        using var store = Fixtures.SampleStore();
        var popup = Popup(store, AlertItem.Due(store.Reminder("3c4d5e6f")!), PopupStyle.Hairline);
        var options = popup.View.Content!.Buttons.Single(button => button.Kind == ActionKind.SnoozeOptions).Menu!;
        // A real ContextMenu cannot stand inside a page, so its words do.
        return Picture(H(10, popup, new PDGroup("Snooze", [.. options.Where(entry => !entry.Separator)
            .Select(entry => new PDBlock(Text(entry.Title, PDFont.Body)))])));
    }

    internal static FrameworkElement Ladder()
    {
        using var store = Fixtures.SampleStore();
        store.Change(null, reminders =>
        {
            var index = reminders.FindIndex(r => r.Id == "5e1a7c90");
            reminders[index] = reminders[index] with { SnoozedUntil = store.Now.Plus(-20) };
        });
        using var group = Fixtures.GroupStore(count: 2);
        group.Panels.Sync();
        return Picture(V(8,
            Illustration("Comes due", "Capsule", Popup(store, AlertItem.Due(store.Reminder("1a2b3c4d")!), PopupStyle.Capsule)),
            Illustration("Comes back", "Hairline", Popup(store, AlertItem.Due(store.Reminder("5e1a7c90")!), PopupStyle.Hairline)),
            Illustration("Several due", "One card", Popup(group.Panels.View))));
    }

    internal static FrameworkElement Editor()
    {
        var store = Fixtures.SampleStore();
        return Picture(new ReminderEditor(store, new(Template: store.Reminder("3c4d5e6f")), _ => { })
        {
            Width = 620,
            Height = 480,
        }.Color(ReminderEditor.BackgroundProperty, PDColor.Window));
    }

    internal static FrameworkElement Agents()
    {
        var settings = new SettingsViews(Fixtures.EmptyStore(), new GuideHost(), SettingsPage.Agents).Root;
        // Fixtures cannot install. Show the normal enabled faces on inert stand-ins, without reading agent folders.
        foreach (var button in InstallButtons(settings).ToArray())
        {
            if (LogicalTreeHelper.GetParent(button) is not PDFlow status) continue;
            var id = AutomationProperties.GetAutomationId(button);
            var face = new PDButton("Install", () => { }, "Add it for this agent", small: true) { Focusable = false };
            AutomationProperties.SetAutomationId(face, id);
            face.Named($"Install {id}");
            var index = status.Children.IndexOf(button);
            status.Children.RemoveAt(index);
            status.Children.Insert(index, face);
        }
        settings.Width = 690;
        settings.Height = 345;
        return Picture(settings);
    }

    private static IEnumerable<PDButton> InstallButtons(DependencyObject root)
    {
        if (root is PDButton button && AutomationProperties.GetAutomationId(button) is "Claude Code skill" or "Codex AGENTS.md note")
            yield return button;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var match in InstallButtons(child))
                yield return match;
    }

    internal static FrameworkElement Automatic()
    {
        using var store = Fixtures.AutomationStore();
        return Picture(V(8,
            Popup(store, new(Guid.Empty, NoticeKind.Ran, store.Reminder("c0de0005")), PopupStyle.Capsule),
            Popup(store, AlertItem.Due(store.Reminder("c0de0004")!), PopupStyle.Hairline)));
    }

    internal static FrameworkElement Phone()
    {
        using var store = Fixtures.AutomationStore();
        return Picture(V(8,
            PhoneNotice(Ntfy.For(store.Reminder("c0de0004")!, Ntfy.Event.Due), "now"),
            PhoneNotice(Ntfy.For(store.Reminder("c0de0005")!, Ntfy.Event.Ran), "2m ago")));
    }

    private static FrameworkElement PhoneNotice(Ntfy.Message message, string when) => new PDRow(
        StatusPanel.Sign(Tone.News, "bell.badge.fill"), message.Title, over: "ntfy", when: when,
        line: Said(message.Body, PDFont.Caption, PDColor.SecondaryInk, lines: 3), titleLines: 2) { Width = 390 };

    private static FrameworkElement Illustration(string label, string style, FrameworkElement view) =>
        Fill(view, left: V(2, Text(label, PDFont.Title), Text(style, PDFont.Meta, PDColor.SecondaryInk)).Margin(0, 0, 12));

    private static AlertPanel Popup(Store store, AlertItem item, PopupStyle style, bool open = false) =>
        Popup(new(item, style, style == PopupStyle.Hairline || open, NotificationContent.Card(store, item, style), []));

    private static AlertPanel Popup(PopupView view)
    {
        var popup = new AlertPanel((_, _) => { }, _ => { }, _ => { }, (_, _, _) => { });
        popup.Show(view);
        return popup;
    }

    private static FrameworkElement Picture(FrameworkElement art)
    {
        var picture = new Viewbox
        {
            Child = art, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10), IsHitTestVisible = false,
        };
        // The real editor normally focuses the title when loaded. Keep the keys on the guide.
        picture.PreviewGotKeyboardFocus += (_, e) => e.Handled = true;
        KeyboardNavigation.SetTabNavigation(picture, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(picture, KeyboardNavigationMode.None);
        KeyboardNavigation.SetControlTabNavigation(picture, KeyboardNavigationMode.None);
        return picture;
    }

    private sealed class GuideHost : IHostActions
    {
        public (string Path, bool OnPath) CommandLine => (AgentSetup.CliPath, true);
        public bool StartsWithWindows { get; set; }
        public void ShowWelcome() { }
        public void ShowGuide() { }
        public void ShowWhatsNew() { }
        public void ShowAgentGuide() { }
        public void ShowAbout() { }
        public void ReportBug() { }
        public void RequestFeature() { }
        public void CheckForUpdates() { }
        public void Quit() { }
        public FrameworkElement? UpdateSettings() => null;
        public FrameworkElement? UsageSettings() => null;
    }
}
