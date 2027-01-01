using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AgentReminders.App;
using PadinaDesign;

namespace AgentReminders.Tests;

public sealed class PopupPictures
{
    internal const string HebrewTitle = "בדיקת תוצאות הבנייה לפני ישיבת הצוות וכתיבת סיכום לכל מי שעובד על הגרסה החדשה, כולל כל השאלות שנשארו פתוחות";
    private const string LongTitle = "Quarterly planning sync with the whole customer integrations team, including the questions from the last review and the revised rollout dates for each location";

    [Fact]
    public Task MovedReminderOnADesktop() => WpfHost.Run(() =>
    {
        using var store = Fixtures.SampleStore(new Clock());
        WpfHost.Save("popup-moved", () =>
        {
            var desktop = new Canvas().Color(Panel.BackgroundProperty, PDColor.Window);
            var taskbar = new Border { Width = 960, Height = 40 }.Color(Border.BackgroundProperty, PDColor.Hero);
            Put(taskbar, 0, 456);
            Put(Face(Single(store, "1a2b3c4d", open: true)), 66, 176);
            Put(Face(Single(store, "2b3c4d5e")), 528, 12);
            return desktop;

            void Put(FrameworkElement view, double x, double y)
            {
                Canvas.SetLeft(view, x);
                Canvas.SetTop(view, y);
                desktop.Children.Add(view);
            }
        }, 960, 496);

        static AlertPanel Face(PopupView view)
        {
            var face = new AlertPanel((_, _) => { }, _ => { }, _ => { }, (_, _, _) => { });
            face.Show(view);
            return face;
        }
    });

    [Fact]
    public async Task SingleCards()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.SampleStore(new Clock());
            Save("alert-resume", Single(store, "1a2b3c4d"));
            Save("alert-resume-open", Single(store, "1a2b3c4d", open: true));
            Save("single-capsule-open", Single(store, "1a2b3c4d", open: true), pinned: true);
            Save("alert-new", Single(store, "2b3c4d5e"));
            Save("alert-remind", Single(store, "3c4d5e6f"));
            Save("ladder-returned", Single(store, "2b3c4d5e", style: PopupStyle.Capsule, open: true));

            var failed = "4d5e6f70";
            store.SetFixtureFailure(failed, store.Failures[failed] with { Output = "sample-output.log" });
            Save("alert-error", Single(store, failed));
            using var folder = new TestFolder();
            using var auto = Fixtures.AutomationStore(new Clock(), file: folder["reminders.json"]);
            Save("failed-run", Single(auto, "c0de0002"));
            Save("ran-capsule", Single(auto, "c0de0005", kind: NoticeKind.Ran));
            Save("ran-capsule-open", Single(auto, "c0de0005", open: true, kind: NoticeKind.Ran));

            using var marks = Fixtures.MarksStore(new Clock());
            Save("ran-session", Single(marks, "a9e00001", open: true, kind: NoticeKind.Ran));
            foreach (var (id, mark) in new[] { ("a9e00002", Reminder.AgentMark.Seen), ("a9e00003", Reminder.AgentMark.Done), ("a9e00003", Reminder.AgentMark.Dismissed) })
            {
                var item = new AlertItem(ReminderNotices.Id(marks.Reminder(id)!), NoticeKind.Mark, marks.Reminder(id), Mark: mark);
                Save($"mark-{mark.Raw()}", new(item, PopupStyle.Hairline, false,
                    NotificationContent.Card(marks, item, PopupStyle.Hairline), []), width: MarkToast.Width);
            }
        });
    }

    [Fact]
    public async Task GroupsNotesPreviewsAndLongTitles()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var group = Fixtures.GroupStore(new Clock(), count: 3);
            group.Panels.Sync();
            Save("alert-group", group.Panels.View);
            group.Panels.ToggleRow(group.Panels.View.Rows[0].Item.ID);
            Save("group", group.Panels.View);

            using var overflow = Fixtures.GroupStore(new Clock());
            overflow.Panels.Sync();
            Save("block-overflow", overflow.Panels.View);
            overflow.SetPreference("groupRows", GroupRows.Always.Raw());
            overflow.Panels.Sync();
            Save("popup-block-rows", overflow.Panels.View, width: 340, maxHeight: 580);
            overflow.Change(null, list => list[0] = list[0] with { Title = HebrewTitle });
            overflow.SetPreference("groupRows", null);
            overflow.Panels.Sync();
            Save("block-long", overflow.Panels.View, width: 340);

            using var preview = Fixtures.EmptyStore(new Clock());
            preview.Panels.ShowNote("Reminders File Problem", "The file is from a newer version. It was left alone.", "reminders.json");
            Save("alert-file-note", preview.Panels.View);
            foreach (var @case in Enum.GetValues<PopupCase>())
            {
                preview.Panels.ShowPreview(@case);
                Save($"preview-{@case.Raw()}", preview.Panels.View);
                preview.Panels.Hold(true, false, false);
                if (preview.Panels.View.Style == PopupStyle.Capsule)
                    Save($"preview-{@case.Raw()}-open", preview.Panels.View);
                preview.Panels.Hold(false, false, false);
            }

            using var one = Fixtures.GroupStore(new Clock(), count: 1);
            one.Change(null, list => list[0] = list[0] with { Title = LongTitle });
            Save("capsule-long-closed", Single(one, "9a000001"), width: 300);
            Save("capsule-long-open", Single(one, "9a000001", open: true), width: 300);
            one.Change(null, list => list[0] = list[0] with { Title = HebrewTitle });
            Save("capsule-hebrew-open", Single(one, "9a000001", open: true), width: 300);
            one.Change(null, list => list[0] = list[0] with { Title = "" });
            Save("capsule-empty", Single(one, "9a000001"));
        });
    }

    private static PopupView Single(Store store, string id, PopupStyle? style = null, bool open = false, NoticeKind kind = NoticeKind.Reminder)
    {
        var r = store.Reminder(id)!;
        var item = new AlertItem(ReminderNotices.Id(r), kind, r);
        var (resolved, forced) = NotificationPanels.Resolve(item, store, store.PopupStyleSettings);
        var look = style ?? resolved;
        return new(item, look, look == PopupStyle.Hairline || open || forced, NotificationContent.Card(store, item, look), []);
    }

    private static void Save(string name, PopupView view, bool pinned = false, double width = 420, double maxHeight = 580)
    {
        const double margin = 12;
        WpfHost.Save(name, () =>
        {
            var panel = new AlertPanel((_, _) => { }, _ => { }, _ => { }, (_, _, _) => { });
            panel.Fit(new Size(width, maxHeight));
            panel.Show(view, keptOpen: pinned);
            var tone = PDLook.Dark ? (byte)46 : (byte)227;
            return new Border
            {
                Padding = new Thickness(margin), Child = panel,
                Background = new SolidColorBrush(Color.FromRgb(tone, tone, tone)),
            };
        }, width + 2 * margin, height: 0);
    }
}
