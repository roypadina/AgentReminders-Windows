using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using AgentReminders.App;
using PadinaDesign;
using WpfVector = System.Windows.Vector;

namespace AgentReminders.Tests;

public sealed partial class PopupTests
{
    [Fact]
    public Task DraggingSnoozeKeepsTheSameReminderThroughGroupingAndParking() => WithPointer(async () =>
    {
        var welcomes = true;
        var popups = new Popups(() => welcomes);
        var clock = new Clock();
        using var sample = Fixtures.GroupStore(clock, count: 1);
        using var store = new Store(new ReminderStore(null), Store.Mode.Fixture, foreign: false, notifications: popups, clock: clock);
        popups.Attach(store);
        store.SetPreference("playSound", false);
        try
        {
            var reminder = Assert.Single(sample.Reminders);
            store.Change(null, list => list.Add(reminder));
            store.Panels.Sync();
            await Task.Delay(150);
            var face = LiveFace();
            var home = Frame(face);
            var reminderId = face.View.Item!.ID;

            await PointAt(Middle(face));
            var open = face.View;
            var start = Middle(Button(face, "Snooze"));
            await PointAt(start);
            Guid note = default;
            await Held(async () =>
            {
                await PointAt(start + new WpfVector(-30, -4));
                await PointAt(start + new WpfVector(-150, 110));
                Assert.NotEqual(home.Location, Frame(face).Location);
                Assert.Same(Window.GetWindow(face), Mouse.Captured);
                note = store.Panels.ShowNote("Sample note", "The first card stays in place while you drag.");
                await Task.Delay(100);
                Assert.Equal(open, face.View);
                Mouse.Capture(null); // The mouse is still down.
                await Task.Delay(75);
            });
            Assert.Null(store.Reminder(reminder.Id)?.SnoozedUntil);
            var moved = Frame(face);

            await LeaveCard(face);
            Assert.Equal(NoticeKind.Block, face.View.Item?.Kind);
            Assert.Equal(new[] { reminderId, note }, face.View.Rows.Select(row => row.Item.ID));
            AssertSamePlace(moved, Frame(face));

            var row = face.View.Rows[0];
            var title = Button(face, row.Content.Title);
            await Drag(Middle(title), new WpfVector(-35, 24));
            Assert.False(face.View.Rows[0].Expanded);
            Assert.NotEqual(moved.Location, Frame(face).Location);
            var chevron = Buttons(face).First(button => Name(button) == "Show details");
            await Drag(Middle(chevron), new WpfVector(34, -23));
            Assert.False(face.View.Rows[0].Expanded);
            var click = Middle(Buttons(face).First(button => Name(button) == "Show details"));
            await PointAt(click);
            await Held(() => Task.CompletedTask);
            Assert.True(face.View.Rows[0].Expanded);
            moved = Frame(face);

            await LeaveCard(face);
            store.Panels.ClearNote(note);
            store.Panels.Sync();
            await Task.Delay(140);
            Assert.Same(face, LiveFace());
            Assert.Equal(reminderId, face.View.Item?.ID);
            AssertSamePlace(moved, Frame(face));

            welcomes = false;
            store.Panels.Sync();
            await Task.Delay(140);
            Assert.False(face.IsVisible);
            welcomes = true;
            store.Panels.Sync();
            await Task.Delay(140);
            face = LiveFace();
            Assert.Equal(reminderId, face.View.Item?.ID);
            AssertSamePlace(moved, Frame(face));

            store.Panels.ShowPreview(PopupCase.Returned);
            await Task.Delay(140);
            var preview = LiveFace();
            Assert.Equal(NoticeKind.Preview, preview.View.Item?.Kind);
            Assert.InRange(Math.Abs(home.Right - Frame(preview).Right), 0, 2);
            await Drag(Middle(Button(preview, "Close Preview")), new WpfVector(-70, 50));
            Assert.Equal(NoticeKind.Preview, preview.View.Item?.Kind);
            await LeaveCard(preview);
            store.Panels.ClosePreview();
            await Task.Delay(140);
            face = LiveFace();
            Assert.Equal(reminderId, face.View.Item?.ID);
            AssertSamePlace(moved, Frame(face));

            await PointAt(Middle(face));
            var next = store.Panels.ShowNote("Next note", "It waits until the pointer leaves the moved card.");
            await PointAt(Middle(Button(face, "Snooze")));
            await Held(() => Task.CompletedTask);
            Assert.NotNull(store.Reminder(reminder.Id)?.SnoozedUntil);
            store.Panels.Sync();
            Assert.True(store.Panels.IsEmpty);
            await LeaveCard(face);
            await Task.Delay(700);
            Assert.Equal(next, LiveFace().View.Item?.ID);
            AssertSamePlace(moved, Frame(LiveFace()));
            store.Panels.ClearNote(next);
            store.Panels.Sync();
            await Task.Delay(120);
            store.Panels.ShowNote("A later note", "This starts a new run.");
            await Task.Delay(140);
            var later = Frame(LiveFace());
            Assert.InRange(Math.Abs(home.Right - later.Right), 0, 2);
            Assert.InRange(Math.Abs(home.Top - later.Top), 0, 2);
        }
        finally { popups.CloseAll(); }
    });

    [Fact]
    public Task AGroupAtTheBottomScrollsAndKeepsItsTopWhileHovered() => WithPointer(async () =>
    {
        var popups = new Popups(() => true);
        var clock = new Clock();
        using var sample = Fixtures.GroupStore(clock, count: 2);
        using var store = new Store(new ReminderStore(null), Store.Mode.Fixture, foreign: false, notifications: popups, clock: clock);
        popups.Attach(store);
        store.SetPreference("playSound", false);
        try
        {
            Assert.True(store.Change(null, list => list.AddRange(sample.Reminders)));
            store.Panels.Sync();
            await Task.Delay(140);
            var face = LiveFace();
            Assert.Equal(NoticeKind.Block, face.View.Item?.Kind);
            var first = face.View.Rows[0].Item.ID;
            var scale = VisualTreeHelper.GetDpi(face).DpiScaleY;
            var bottom = PDScreen.Room(Window.GetWindow(face)).Bottom * scale;
            var start = Middle(Chevron("Show details"));
            await Drag(start, new WpfVector(-70, bottom - 2 - start.Y));
            var dropped = Frame(face);
            Assert.InRange(Math.Abs(bottom - dropped.Bottom), 0, 2);

            var click = Middle(Chevron("Show details"));
            await PointAt(click);
            await Held(() => Task.CompletedTask);
            Assert.True(face.View.Rows[0].Expanded);
            AssertSamePlace(dropped, Frame(face));
            Assert.InRange(Math.Abs(click.Y - Middle(Chevron("Hide details")).Y), 0, 2);
            var scroll = Assert.Single(LiveFocus.Descendants(face).OfType<ScrollViewer>());
            Assert.True(scroll.ScrollableHeight > 0);

            await LeaveCard(face);
            var expanded = Frame(face);
            Assert.True(expanded.Top < dropped.Top);
            Assert.True(expanded.Height > dropped.Height);
            Assert.Equal(0, scroll.ScrollableHeight);

            // The taller card was shifted up from its saved anchor. Keep that visible
            // top on collapse too, even after the kit runs another layout.
            await PointAt(Middle(Chevron("Hide details")));
            await Held(() => Task.CompletedTask);
            await Task.Delay(2200);
            Assert.False(face.View.Rows[0].Expanded);
            AssertSamePlace(expanded, Frame(face));
            await LeaveCard(face);
            AssertSamePlace(dropped, Frame(face));

            PDButton Chevron(string name)
            {
                var row = Assert.Single(LiveFocus.Descendants(face).OfType<Border>(), border => Equals(border.Tag, first));
                return Button(row, name);
            }
        }
        finally { popups.CloseAll(); }
    });

    [Fact]
    public Task DroppingNearTheAppsTopRightSnapsHomeAfterAReflow() => WithPointer(async () =>
    {
        var popups = new Popups();
        using var store = new Store(new ReminderStore(null), Store.Mode.Fixture, foreign: false, notifications: popups, clock: new Clock());
        popups.Attach(store);
        try
        {
            store.Panels.ShowPreview(PopupCase.Returned);
            await Task.Delay(140);
            var face = LiveFace();
            var home = Frame(face);
            await Drag(Middle(Button(face, "Close Preview")), new WpfVector(-135, 95));
            var moved = Frame(face);
            Assert.NotEqual(home.Location, moved.Location);
            await Task.Delay(2200); // The kit has reasserted its own column home at least once.
            var back = home.Location - Frame(face).Location + new WpfVector(-9, 8);
            await Drag(Middle(Button(face, "Close Preview")), back);
            AssertSamePlace(home, Frame(face));
            Assert.Equal(NoticeKind.Preview, face.View.Item?.Kind);
        }
        finally { popups.CloseAll(); }
    });

    [Fact]
    public Task DraggingTheScrollThumbScrollsTheGroupInPlace() => WithPointer(async () =>
    {
        var popups = new Popups(() => true);
        var clock = new Clock();
        using var sample = Fixtures.GroupStore(clock);
        using var store = new Store(new ReminderStore(null), Store.Mode.Fixture, foreign: false, notifications: popups, clock: clock);
        popups.Attach(store);
        store.SetPreference("playSound", false);
        store.SetPreference("groupRows", GroupRows.Always.Raw());
        try
        {
            store.Change(null, list => list.AddRange(sample.Reminders));
            store.Panels.Sync();
            await Task.Delay(140);
            var face = LiveFace();
            face.Fit(new Size(420, 240));
            face.UpdateLayout();
            await Task.Delay(100);
            var scroll = Assert.Single(LiveFocus.Descendants(face).OfType<ScrollViewer>());
            Assert.True(scroll.ScrollableHeight > 0);
            var bar = Assert.IsType<ScrollBar>(scroll.Template.FindName("PART_VerticalScrollBar", scroll));
            var thumb = bar.Track.Thumb;
            Assert.True(thumb.IsVisible);
            var before = Frame(face);
            await Drag(Middle(thumb), new WpfVector(0, 22));
            Assert.True(scroll.VerticalOffset > 0);
            AssertSamePlace(before, Frame(face));
        }
        finally { popups.CloseAll(); }
    });

    [Fact]
    public Task TheYieldingUpdateUsesTheRemindersRealFrame() => WithPointer(async () =>
    {
        var popups = new Popups(() => true);
        using var store = new Store(new ReminderStore(null), Store.Mode.Fixture, foreign: false, notifications: popups, clock: new Clock());
        popups.Attach(store);
        const string title = "Sample update is ready";
        PDPopup? update = null;
        try
        {
            store.Panels.ShowNote("Sample file notice", "The reminder card has priority.");
            await Task.Delay(140);
            var face = LiveFace();
            var home = Frame(face);
            update = PDPopup.Show(new(new PDSign(PDRole.News, PDGlyph.Download, 44), title)
                { Look = PDPopupLook.Island, Place = PDPopupPlace.Corner, Yields = true });
            await Task.Delay(140);
            var quiet = Assert.Single(Application.Current.Windows.OfType<Window>(),
                w => w.IsVisible && Words(w).Contains(title));
            var updateFrame = Frame(quiet);
            Assert.False(home.IntersectsWith(updateFrame));

            await Drag(Middle(face), updateFrame.Location - home.Location);
            Assert.True(Frame(face).IntersectsWith(updateFrame));
            Assert.False(quiet.IsVisible);
            await Drag(Middle(face), home.Location - Frame(face).Location);
            AssertSamePlace(home, Frame(face));
            Assert.True(quiet.IsVisible);
            Assert.False(Frame(face).IntersectsWith(Frame(quiet)));
        }
        finally { update?.Close(); popups.CloseAll(); }
    });

    private static Task WithPointer(Func<Task> run)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("CI") == "true" ||
            Environment.GetEnvironmentVariable("REMINDERS_CLICKS") == "1", "moves the real pointer");
        return WpfHost.Run(async () =>
        {
            Assert.True(GetCursorPos(out var original));
            var still = PDLook.Still;
            PDLook.Still = true;
            try { await run(); }
            finally
            {
                PDLook.Still = still;
                await PointAt(new(original.X, original.Y));
            }
        });
    }

    private static AlertPanel LiveFace() => Assert.Single(Application.Current.Windows.OfType<Window>()
        .Where(window => window.IsVisible).SelectMany(window => LiveFocus.Descendants(window).OfType<AlertPanel>()));

    private static Rect Frame(FrameworkElement part)
    {
        var hwnd = new WindowInteropHelper(Window.GetWindow(part) ?? (Window)part).Handle;
        Assert.True(GetWindowRect(hwnd, out var edges));
        return edges.Bounds;
    }

    private static void AssertSamePlace(Rect expected, Rect actual)
    {
        Assert.InRange(Math.Abs(expected.Left - actual.Left), 0, 2);
        Assert.InRange(Math.Abs(expected.Top - actual.Top), 0, 2);
    }

    private static Point Middle(FrameworkElement part) => part.PointToScreen(new(part.ActualWidth / 2, part.ActualHeight / 2));

    private static async Task LeaveCard(AlertPanel face)
    {
        var area = PDScreen.Room(Window.GetWindow(face));
        var scale = VisualTreeHelper.GetDpi(face).DpiScaleX;
        await PointAt(new Point((area.Left + 2) * scale, (area.Bottom - 2) * scale));
        await Task.Delay(390);
    }

    private static async Task Drag(Point at, WpfVector shift)
    {
        await PointAt(at);
        await Held(async () =>
        {
            if (shift.Length > 40) await PointAt(at + shift * (16 / shift.Length));
            await PointAt(at + shift / 2);
            await PointAt(at + shift);
        });
    }

    private static async Task Held(Func<Task> run)
    {
        var swapped = GetSystemMetrics(23) != 0;
        SendMouse(swapped ? 0x8u : 0x2u);
        try { await Task.Delay(45); await run(); }
        finally { SendMouse(swapped ? 0x10u : 0x4u); await Task.Delay(140); }
    }

    private static async Task PointAt(Point p)
    {
        const uint MoveVirtualDesktop = 0x8000 | 0x4000 | 1;
        static int Axis(double at, int origin, int size) =>
            Math.Clamp((int)Math.Ceiling((at - GetSystemMetrics(origin)) * 65536 / GetSystemMetrics(size)), 0, 65535);
        SendMouse(MoveVirtualDesktop, Axis(p.X, 76, 78), Axis(p.Y, 77, 79));
        await Task.Delay(65);
    }

    private static void SendMouse(uint flags, int x = 0, int y = 0)
    {
        var input = new MouseEvent { Mouse = new() { X = x, Y = y, Flags = flags } };
        Assert.Equal(1u, SendInput(1, ref input, Marshal.SizeOf<MouseEvent>()));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseEvent { public uint Type; public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public nint Extra; }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, ref MouseEvent input, int size);
}
