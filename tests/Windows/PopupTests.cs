using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AgentReminders.App;
using PadinaDesign;

namespace AgentReminders.Tests;

public sealed class PopupTests
{
    [Fact]
    public async Task SingleCapsuleOpensOnHoverAndClickAndDefersARestyle()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.GroupStore(new Clock(), count: 1);
            AlertItem? target = null;
            ActionButton? menu = null;
            var panel = Bind(store, openMenu: (item, button, _) => (target, menu) = (item, button));
            Assert.False(panel.View.Expanded);
            Assert.Contains("Reminder due", Words(panel));
            Assert.Contains("Resume", Words(Button(panel, "Resume Session")));
            Assert.DoesNotContain(Buttons(panel), b => Name(b) == "Snooze");

            store.Panels.Hold(true, false, false);
            Draw(panel, store, held: true);
            Assert.True(panel.View.Expanded);
            var snooze = Button(panel, "Snooze");
            var options = Button(panel, "Snooze Options");
            Assert.Same(snooze.Parent, options.Parent);
            Click(options);
            Assert.Equal(panel.View.Item?.ID, target?.ID);
            Assert.Contains(menu?.Menu ?? [], entry => entry is { Title: "Custom…", Kind: ActionKind.Edit, Enabled: true });
            Assert.Equal(Remind.Snooze, (menu?.Menu ?? []).Where(entry => entry.Option is not null).Select(entry => entry.Option!.Value));

            store.SetPopupStyle(PopupCase.Due, PopupStyle.Hairline);
            store.Panels.Sync();
            Draw(panel, store, held: true);
            Assert.Equal(PopupStyle.Capsule, panel.View.Style);
            Assert.Same(snooze, Button(panel, "Snooze"));

            store.Panels.Hold(false, false, false);
            Draw(panel, store);
            Assert.Equal(PopupStyle.Hairline, panel.View.Style);

            store.SetPopupStyle(PopupCase.Due, PopupStyle.Capsule);
            store.Panels.Sync();
            Draw(panel, store);
            Click(Button(panel, panel.View.Content!.Headline!));
            Assert.True(panel.View.Expanded);
            store.Panels.Hold(false, false, false);
            Draw(panel, store);
            Assert.True(panel.View.Expanded);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SnoozeMenuHasPresetsASeparatorAndCustom(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var menu = AgentReminders.App.PopupStyles.Menu(Menus.Snooze(enabled, custom: true), _ => { });
            var titles = Remind.Snooze.Select(option => option.Title()).ToArray();
            Assert.Equal(titles.Length + 2, menu.Items.Count);
            for (var i = 0; i < titles.Length; i++)
            {
                var preset = Assert.IsType<System.Windows.Controls.MenuItem>(menu.Items[i]);
                Assert.Equal(titles[i], AutomationProperties.GetName(preset));
                Assert.Equal(enabled, preset.IsEnabled);
            }
            Assert.IsType<Separator>(menu.Items[titles.Length]);
            var custom = Assert.IsType<System.Windows.Controls.MenuItem>(menu.Items[menu.Items.Count - 1]);
            Assert.Equal("Custom…", AutomationProperties.GetName(custom));
            Assert.Equal(enabled, custom.IsEnabled);
        });
    }

    [Theory]
    [InlineData(300)]
    [InlineData(340)]
    public async Task GroupKeepsItsControlsWhileTheRowsScroll(double width)
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            using var store = Fixtures.GroupStore(new Clock());
            store.SetPreference("groupRows", GroupRows.Always.Raw());
            var panel = Bind(store, width: width);
            using var source = new HwndSource(new HwndSourceParameters("offscreen popup group")
            {
                Width = (int)width, Height = 360, PositionX = -32000, PositionY = -32000,
                WindowStyle = unchecked((int)0x80000000),
            }) { RootVisual = panel };
            Draw(panel, store, width: width, height: 360);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var scroll = Assert.Single(LiveFocus.Descendants(panel).OfType<ScrollViewer>());
            Assert.True(scroll.ScrollableHeight > 0);
            var visibleBefore = panel.VisibleRows().Select(row => row.Item.ID).ToArray();
            Assert.Contains(panel.View.Rows[0].Item.ID, visibleBefore);
            Assert.DoesNotContain(panel.View.Rows[4].Item.ID, visibleBefore);
            var dismiss = Button(panel, "Dismiss All");
            var footer = Button(panel, "Open Agent Reminders");
            Assert.False(scroll.IsAncestorOf(dismiss));
            Assert.False(scroll.IsAncestorOf(footer));
            Assert.True(footer.ActualWidth < width - 45);
            var first = panel.View.Rows[0];
            var row = LiveFocus.Descendants(panel).OfType<Border>().Single(b => Equals(b.Tag, first.Item.ID));
            double Y(FrameworkElement element) => element.TranslatePoint(new Point(), panel).Y;
            var close = Button(row, "Dismiss Reminder");
            var arrow = Button(row, "Hide details");
            Assert.Equal(Y(close), Y(arrow), precision: 1);
            var snooze = Button(row, "Snooze");
            var done = Button(row, "Done");
            Assert.InRange(Math.Abs(Y(snooze) - Y(done)), 0, 2);
            var details = Button(row, "Details");
            Assert.True(Y(details) > Y(done) + 10);
            Assert.Equal(Y(details), Y(Button(row, Store.CopyForAgentTitle)), precision: 1);
            var initialDismiss = Y(dismiss);
            var initialFooter = Y(footer);
            scroll.ScrollToEnd();
            panel.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.True(scroll.VerticalOffset > 0);
            var visibleAfter = panel.VisibleRows().Select(row => row.Item.ID).ToArray();
            Assert.DoesNotContain(panel.View.Rows[0].Item.ID, visibleAfter);
            Assert.Contains(panel.View.Rows[4].Item.ID, visibleAfter);
            Assert.DoesNotContain(panel.View.Rows[5].Item.ID, visibleAfter); // Overflow has no row.
            Assert.Equal(initialDismiss, Y(dismiss));
            Assert.Equal(initialFooter, Y(footer));
        });
    }

    [Fact]
    public async Task GroupRowsOpenOnClickAndDismissAllIncludesOverflow()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.GroupStore(new Clock());
            var panel = Bind(store);
            var first = panel.View.Rows[0];
            var second = panel.View.Rows[1];
            Assert.Equal(7, panel.View.Rows.Count);
            Assert.Contains("+2 more", Words(panel));
            Assert.Contains("Agent Reminders", Words(panel));
            Assert.NotNull(Button(panel, "Open Agent Reminders"));

            store.Panels.Hold(true, false, false);
            Draw(panel, store, held: true);
            Assert.False(panel.View.Rows[0].Expanded);
            Click(Button(panel, first.Content.Title));
            Assert.True(panel.View.Rows[0].Expanded);
            Click(Button(panel, second.Content.Title));
            Assert.False(panel.View.Rows[0].Expanded);
            Assert.True(panel.View.Rows[1].Expanded);
            Assert.True(Assert.Single(panel.View.Rows, r => r.Urgent).Expanded);

            Click(Button(panel, "Dismiss All"));
            Assert.Null(panel.View.Item);
            Assert.All(store.Reminders, r => Assert.Equal(ReminderStatus.Dismissed, r.Status));
        });
    }

    [Fact]
    public async Task ClosingARowLeavesTheNextButtonInPlaceUntilThePointerLeaves()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.GroupStore(new Clock(), count: 3);
            var held = true;
            store.Panels.Hold(true, false, false);
            var panel = Bind(store, () => held);
            var second = panel.View.Rows[1];
            var button = Button(panel, second.Content.Title);
            var before = button.TranslatePoint(new Point(), panel);
            var first = panel.View.Rows[0];
            var slot = LiveFocus.Descendants(panel).OfType<Border>().Single(b => Equals(b.Tag, first.Item.ID));
            Click(Button(slot, "Dismiss Reminder"));

            Assert.Equal(Visibility.Hidden, slot.Visibility);
            Assert.Same(button, Button(panel, second.Content.Title));
            Assert.Equal(before, button.TranslatePoint(new Point(), panel));

            held = false;
            store.Panels.Hold(false, false, false);
            Draw(panel, store);
            var after = Button(panel, second.Content.Title).TranslatePoint(new Point(), panel);
            Assert.True(after.Y < before.Y);
        });
    }

    [Fact]
    public async Task AgentMarkTurnsTheOpenReminderAndWaitsUnderThePointer()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var clock = new Clock();
            using var store = Fixtures.GroupStore(clock, count: 1);
            store.Panels.Hold(true, false, false);
            var panel = Bind(store, () => true);
            var reminder = panel.View.Item!.Reminder!;
            var id = panel.View.Item.ID;
            Assert.True(panel.View.Expanded);

            store.Change(null, list => list[0] = reminder.MarkedSeen("sample-agent", "Reading the report", clock.Now));
            store.Panels.ShowMark(store.Reminder(reminder.Id)!, Reminder.AgentMark.Seen);
            store.Panels.Sync();
            Draw(panel, store, held: true);
            Assert.Equal(id, panel.View.Item?.ID);
            Assert.Equal(NoticeKind.Mark, panel.View.Item?.Kind);
            Assert.Contains("Reading the report", Words(panel));
            Assert.DoesNotContain(Buttons(panel), b => Name(b) == "Snooze");

            store.Panels.Shown([id]);
            clock.Now = clock.Now.Plus(PopupPrefs.MarkSeconds);
            store.Panels.Hold(true, false, false);
            Assert.Equal(id, store.Panels.View.Item?.ID);
            store.Panels.Hold(false, false, false);
            Draw(panel, store);
            Assert.Null(panel.View.Item);
        });
    }

    [Fact]
    public async Task HebrewTitlesHaveTwoClosedLinesAndTheWholeTitleWhenOpen()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.GroupStore(new Clock(), count: 2);
            store.Change(null, list => list[0] = list[0] with { Title = PopupPictures.HebrewTitle });
            var panel = Bind(store, width: 300);
            var title = LiveFocus.Descendants(panel).OfType<TextBlock>().Single(t => t.Text == PopupPictures.HebrewTitle);
            Assert.Equal(FlowDirection.RightToLeft, title.FlowDirection);
            Assert.Equal(TextWrapping.Wrap, title.TextWrapping);
            Assert.InRange(title.DesiredSize.Height, title.FontSize * 2, title.MaxHeight + 1);
            var closed = title.ActualHeight;

            Click(Button(panel, title.Text));
            var open = LiveFocus.Descendants(panel).OfType<TextBlock>().Single(t => t.Text == title.Text);
            Assert.Equal(double.PositiveInfinity, open.MaxHeight);
            Assert.True(open.ActualHeight > closed);
        });
    }

    [Fact]
    public async Task PreviewWindowRejectsActivationAndItsButtonClosesInTheModel()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var popups = new Popups();
            using var store = new Store(new ReminderStore(null), Store.Mode.Fixture, foreign: false,
                notifications: popups, clock: new Clock());
            var room = PDScreen.MadeUp;
            var still = PDLook.Still;
            PDScreen.MadeUp = new Rect(-32000, -32000, 340, 260);
            PDLook.Still = true;
            try
            {
                popups.Attach(store);
                store.Panels.ShowPreview(PopupCase.Returned);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var window = Assert.Single(Application.Current.Windows.OfType<Window>(),
                    w => LiveFocus.Descendants(w).OfType<AlertPanel>().Any());
                Assert.False(window.ShowActivated);
                Assert.False(window.IsActive);
                var submenu = Assert.IsType<PDMenuEntry>(popups.TrayMenu());
                Assert.Contains(submenu.Items!, entry => entry?.Title == "Close Preview");
                Assert.Empty(PDScreen.Unreachable(window));
                var handle = new WindowInteropHelper(window).Handle;
                Assert.Equal((nint)3, SendMessageW(handle, 0x21, handle, 0x02010001)); // MA_NOACTIVATE: deliver the click.
                Click(Button(window, "Close Preview"));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(store.Panels.IsEmpty);
                Assert.False(window.IsVisible);
                Assert.Null(popups.TrayMenu());
            }
            finally
            {
                popups.CloseAll();
                PDScreen.MadeUp = room;
                PDLook.Still = still;
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrawnButtonsUseTheRealPressPathWithAQueuedModelChange(bool group)
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var popups = new Popups();
            var clock = new Clock();
            using var sample = Fixtures.GroupStore(clock, group ? 7 : 1);
            using var store = new Store(new ReminderStore(null), Store.Mode.Fixture, foreign: false,
                notifications: popups, clock: clock);
            popups.Attach(store);
            try
            {
                store.Change(null, list => list.AddRange(sample.Reminders));
                store.Panels.Sync();
                var panel = popups.CreateFace();
                Draw(panel, store);
                var button = Button(panel, group ? "Dismiss All" : "Resume Session");
                const string added = "9a000008";
                store.Change(null, list =>
                {
                    if (group) list.Add(new(added, "New arrival", clock.Now, clock.Now, "user"));
                    else list[0] = list[0] with { Prompt = "Replacement prompt" };
                });
                store.Panels.Sync(); // Queues Draw on the real adapter. The old control receives the click first.
                Click(button);

                if (group)
                {
                    Assert.Equal(ReminderStatus.Scheduled, store.Reminder(added)?.Status);
                    Assert.All(store.Reminders.Where(r => r.Id != added), r => Assert.Equal(ReminderStatus.Dismissed, r.Status));
                }
                else
                {
                    Assert.Empty(store.Failures); // Reaching Run in the fixture records a demo failure.
                    Assert.Equal("Replacement prompt", store.Reminders[0].Prompt);
                }
            }
            finally { popups.CloseAll(); }
        });
    }

    [Fact]
    public void TopRightFitsThePhysicalWorkAreaAt150Percent()
    {
        var wide = new Rect(-1920, 60, 1920, 920);
        Assert.Equal(new Rect(-648, 78, 630, 300), PopupPlacement.TopRight(wide, new Size(630, 300), 1.5));

        var narrow = new Rect(2050, 0, 150, 130);
        var fitted = PopupPlacement.TopRight(narrow, new Size(630, 300), 1.5);
        Assert.True(narrow.Contains(fitted));
        Assert.Equal(new Rect(2068, 18, 114, 94), fitted);
    }

    [Fact]
    public async Task TheLivePopupAnchorsToItsNativeMonitorsWorkArea()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var popups = new Popups();
            using var store = new Store(new ReminderStore(null), Store.Mode.Fixture, foreign: false,
                notifications: popups, clock: new Clock());
            popups.Attach(store);
            var still = PDLook.Still;
            PDLook.Still = true;
            try
            {
                Assert.True(GetCursorPos(out var pointer));
                var monitor = MonitorFromPoint(pointer, 2);
                store.Panels.ShowPreview(PopupCase.Returned);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var window = Assert.Single(Application.Current.Windows.OfType<Window>(),
                    w => LiveFocus.Descendants(w).OfType<AlertPanel>().Any());
                var hwnd = new WindowInteropHelper(window).Handle;
                Assert.Equal(monitor, MonitorFromWindow(hwnd, 2));
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                Assert.True(GetMonitorInfoW(monitor, ref info));
                Assert.True(GetWindowRect(hwnd, out var edges));
                var scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 && dpi != 0 ? dpi / 96.0 : 1;
                var work = info.Work.Bounds;
                var bounds = edges.Bounds;
                var expected = PopupPlacement.TopRight(work, bounds.Size, scale);
                Assert.True(work.Contains(bounds), $"{bounds} outside {work}");
                Assert.InRange(Math.Abs(bounds.X - expected.X), 0, 1);
                Assert.InRange(Math.Abs(bounds.Y - expected.Y), 0, 1);
            }
            finally
            {
                popups.CloseAll();
                PDLook.Still = still;
            }
        });
    }

    [Fact]
    public async Task NativePlacementRefitsTheWindowWhenTheWorkAreaChanges()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            using var store = Fixtures.GroupStore(new Clock());
            store.SetPreference("groupRows", GroupRows.Always.Raw());
            var face = Bind(store);
            var window = new Window
            {
                Content = face, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000, Top = -32000, SizeToContent = SizeToContent.WidthAndHeight,
            };
            try
            {
                window.Show();
                var hwnd = new WindowInteropHelper(window).Handle;
                var scale = VisualTreeHelper.GetDpi(face).DpiScaleX;
                var work = new Rect(-32000, -32000, 520, 370);
                PopupPlacement.Attach(face, face.Fit, () => (work, scale));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var before = CheckBounds(work);

                work = new Rect(-31500, -31900, 235, 190);
                SendMessageW(hwnd, 0x1A, 47, 0); // WM_SETTINGCHANGE / SPI_SETWORKAREA.
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var after = CheckBounds(work);
                Assert.True(after.Width < before.Width);
                Assert.True(after.Height < before.Height);
                Assert.Equal(after, PopupPlacement.TopRight(work, after.Size, scale));
                Assert.True(Assert.Single(LiveFocus.Descendants(face).OfType<ScrollViewer>()).ScrollableHeight > 0);

                Rect CheckBounds(Rect area)
                {
                    Assert.True(GetWindowRect(hwnd, out var edges));
                    var bounds = edges.Bounds;
                    Assert.True(area.Contains(bounds), $"{bounds} outside {area}");
                    return bounds;
                }
            }
            finally { window.Close(); }
        });
    }

    private static AlertPanel Bind(Store store, Func<bool>? held = null, double width = 420,
        Action<AlertItem, ActionButton, FrameworkElement>? openMenu = null)
    {
        AlertPanel panel = null!;
        void Refresh() => Draw(panel, store, held?.Invoke() == true, width);
        panel = new AlertPanel(async (item, button) =>
        {
            await store.Panels.Invoke(item, button);
            store.Panels.Sync();
            Refresh();
        }, item => { store.Panels.ToggleRow(item.ID); Refresh(); }, _ => { store.Panels.Pin(); Refresh(); }, openMenu ?? ((_, _, _) => { }));
        store.Panels.Sync();
        Refresh();
        return panel;
    }

    private static void Draw(AlertPanel panel, Store store, bool held = false, double width = 420, double height = 540)
    {
        panel.Fit(new Size(width, height));
        panel.Show(store.Panels.View, held);
        panel.Measure(new Size(width, height));
        panel.Arrange(new Rect(new Point(), panel.DesiredSize));
        panel.UpdateLayout();
    }

    private static IEnumerable<string> Words(DependencyObject root) =>
        LiveFocus.Descendants(root).OfType<TextBlock>().Select(t => t.Text);

    private static IEnumerable<PDButton> Buttons(DependencyObject root) =>
        LiveFocus.Descendants(root).OfType<PDButton>();
    private static string Name(PDButton button) => AutomationProperties.GetName(button);
    private static PDButton Button(DependencyObject root, string name) => Assert.Single(Buttons(root), b => Name(b) == name);
    private static void Click(PDButton button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [StructLayout(LayoutKind.Sequential)]
    private struct Edges
    {
        public int Left, Top, Right, Bottom;
        internal readonly Rect Bounds => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Edges Full, Work; public uint Flags; }

    [StructLayout(LayoutKind.Sequential)] private struct PointPixels { public int X, Y; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out PointPixels point);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(PointPixels point, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint monitor, int kind, out uint x, out uint y);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out Edges edges);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint message, nint wparam, nint lparam);
}
