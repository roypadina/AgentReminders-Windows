using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PadinaDesign;
using static PadinaDesign.PD;

namespace AgentReminders.App;

/// <summary>Windows controls and model content, drawn from fixture reminders. The kit makes each picture inert.</summary>
internal static class GuidePictures
{
    private static void Nothing() { }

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
            Height = 450,
            Background = Application.Current.TryFindResource(PDColor.Window) as Brush,
        };
        return Picture(content);
    }

    internal static FrameworkElement Resume()
    {
        var store = Fixtures.SampleStore();
        return Picture(Popup(store, AlertItem.Due(store.Reminder("1a2b3c4d")!), PopupStyle.Capsule, open: true));
    }

    internal static FrameworkElement Snooze()
    {
        var store = Fixtures.SampleStore();
        var snooze = new PDGroup("Snooze", [.. Menus.Snooze(true, true).Where(e => !e.Separator)
            .Select(e => new PDBlock(Text(e.Title, PDFont.Body)))]);
        return Picture(H(10, Popup(store, AlertItem.Due(store.Reminder("3c4d5e6f")!), PopupStyle.Hairline), snooze));
    }

    internal static FrameworkElement Ladder()
    {
        var store = Fixtures.SampleStore();
        var returned = store.Reminder("5e1a7c90")!;
        var group = Fixtures.GroupStore(count: 2);
        var grouped = PDPopupGroup.MakeContent("2 reminders due", group.Due.Select(r =>
        {
            var content = NotificationContent.Card(group, AlertItem.Due(r), PopupStyle.Hairline, row: true);
            return new PDPopupGroupRow(StatusPanel.Sign(content.Tone, content.Symbol), content.Title, content.Place ?? "");
        }));
        return Picture(V(8,
            Illustration("Comes due", "Capsule", Popup(store, AlertItem.Due(store.Reminder("1a2b3c4d")!), PopupStyle.Capsule)),
            Illustration("Comes back", "Hairline", Popup(store, AlertItem.Due(returned), PopupStyle.Hairline)),
            Illustration("Several due", "One card", grouped)));
    }

    internal static FrameworkElement Editor()
    {
        var store = Fixtures.SampleStore();
        var sample = new EditorModel(store, new(Template: store.Reminder("3c4d5e6f")));
        var times = new PDFlow(5, [.. Remind.Quick.Select(time => new PDButton(EditorModel.QuickTitle(time), Nothing, "", small: true))]);
        var actions = new PDRadios<ReminderAction>("Action",
            Enum.GetValues<ReminderAction>().Select(action => new PDRadios<ReminderAction>.Option(action, EditorModel.ActionTitle(action))),
            ReminderAction.Resume, _ => { });
        return Picture(new PDPane(new PDGroup(sample.Heading,
            new PDField("Title", sample.Draft.Title, _ => { }),
            new PDLine("When", Remind.Label(sample.Draft.DueAt, store.Now, store.Calendar), Icon(PDGlyph.Clock, 14)),
            new PDBlock(times), new PDBlock(actions))) { Width = 455 });
    }

    internal static FrameworkElement Agents() => Picture(new PDPane(new PDGroup("Command line",
        new PDLine("agent-reminders", "On PATH", Icon(PDGlyph.Check, 14))),
        new PDGroup("Set Up Agents",
            new PDLine("Claude Code", "Skill installed", Icon(PDGlyph.Check, 14)),
            new PDLine("Codex", "Add a note to AGENTS.md", new PDButton("Install", Nothing, "", small: true))),
        new PDGroup("Automatic Runs", new PDToggle("Allow automatic runs", false, _ => { }, SettingsPages.AutomaticRunsCaption))) { Width = 490 });

    internal static FrameworkElement Automatic()
    {
        var store = Fixtures.AutomationStore();
        return Picture(V(8,
            Popup(store, new(Guid.Empty, NoticeKind.Ran, store.Reminder("c0de0005")), PopupStyle.Capsule),
            Popup(store, AlertItem.Due(store.Reminder("c0de0004")!), PopupStyle.Hairline)));
    }

    internal static FrameworkElement Phone()
    {
        var store = Fixtures.AutomationStore();
        return Picture(V(8,
            PhoneNotice(Ntfy.For(store.Reminder("c0de0004")!, Ntfy.Event.Due), "now"),
            PhoneNotice(Ntfy.For(store.Reminder("c0de0005")!, Ntfy.Event.Ran), "2m ago")));
    }

    private static FrameworkElement PhoneNotice(Ntfy.Message message, string when) => new PDRow(
        StatusPanel.Sign(Tone.News, "bell.badge.fill"), message.Title, over: "ntfy", when: when,
        line: Said(message.Body, PDFont.Caption, PDColor.SecondaryInk, lines: 3), titleLines: 2) { Width = 390 };

    private static FrameworkElement Illustration(string label, string style, FrameworkElement view) =>
        Fill(view, left: V(2, Text(label, PDFont.Title), Text(style, PDFont.Meta, PDColor.SecondaryInk)).Margin(0, 0, 12));

    private static FrameworkElement Popup(Store store, AlertItem item, PopupStyle style, bool open = false)
    {
        var content = NotificationContent.Card(store, item, style);
        return PDPopup.MakeContent(new(StatusPanel.Sign(content.Tone, content.Symbol), content.Headline ?? content.Title)
        {
            Look = style == PopupStyle.Capsule ? PDPopupLook.Capsule : PDPopupLook.Hairline,
            Role = StatusPanel.Role(content.Tone),
            Text = Look.Line(content.Place ?? content.Title, content.Subtitle) ?? "",
            Note = content.Quote ?? "",
            Pill = new PDPill(content.State, "", StatusPanel.Role(content.Tone)),
            Buttons = content.Buttons.Select(button => new PDPopupButton(button.Label, Nothing,
                button.Prominent ? PDButtonKind.Filled : PDButtonKind.Quiet,
                Items: button.Menu?.Select(entry => StatusItem.Render(entry, _ => { })).ToArray(), Keeps: true)).ToArray(),
        }, expanded: open);
    }

    private static FrameworkElement Picture(FrameworkElement art) => new Viewbox
    {
        Child = art, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(10),
    };
}
