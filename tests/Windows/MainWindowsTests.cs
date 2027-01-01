using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AgentReminders.App;
using PadinaDesign;
using MainPage = AgentReminders.App.MainView;

namespace AgentReminders.Tests;

public sealed class MainWindowsTests
{
    [Fact]
    public async Task MultipleSelectionAndListOnlyDeleteWithUndoAndRedo()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.SampleStore(new Clock());
            store.Main.SetFilter(store, MainFilter.All);
            var host = new Host();
            var view = new MainPage(store, host, new MainWindows(store, host));
            view.List.SelectedItems.Add(view.List.Items[0]);
            view.List.SelectedItems.Add(view.List.Items[1]);
            var ids = store.Selection.ToArray();
            Assert.Equal(2, ids.Length);

            Assert.False(view.Press(Key.Delete, ModifierKeys.None, onList: false, editingText: true));
            Assert.False(view.Press(Key.Delete, ModifierKeys.Control, onList: false, editingText: true));
            Assert.True(view.Press(Key.Delete, ModifierKeys.None, onList: true, editingText: false));
            Assert.All(ids, id => Assert.Null(store.Reminder(id)));

            Assert.False(view.Press(Key.Z, ModifierKeys.Control, onList: false, editingText: true));
            Assert.True(view.Press(Key.Z, ModifierKeys.Control, onList: false, editingText: false));
            Assert.All(ids, id => Assert.NotNull(store.Reminder(id)));
            Assert.True(view.Press(Key.Y, ModifierKeys.Control, onList: false, editingText: false));
            Assert.All(ids, id => Assert.Null(store.Reminder(id)));
        });
    }

    [Fact]
    public async Task ListRecyclesContainersForTwoThousandGroupedReminders()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.EmptyStore(new Clock());
            var now = store.Now;
            store.Change(null, list => list.AddRange(Enumerable.Range(0, 2_000).Select(index =>
                new Reminder(index.ToString("x8"), $"Reminder {index:D4}", now.Plus(index), now, "user")
                {
                    Status = ReminderStatus.Done, ClosedAt = now.Plus(-index), SessionName = $"Session {index / 40:D2}",
                })));
            store.Main.SetFilter(store, MainFilter.All);
            var host = new Host();
            var window = new MainWindow(store, host, new MainWindows(store, host)) { ShowActivated = false };
            try
            {
                window.Show();
                var view = window.View;
                CheckContainers();
                store.Main.SetGroup(store, MainGroup.Session);
                view.Refresh();
                CheckContainers();

                Find<TextBox>(view.Search, "Search").Text = "Reminder 0012";
                view.Refresh();
                Assert.Single(view.List.Items);
                view.Reveal("000007cf");
                window.UpdateLayout();
                Assert.Equal("", view.Search.Value);
                Assert.Equal(["000007cf"], store.Selection);
                Assert.Single(view.List.SelectedItems);
                Assert.IsType<ListBoxItem>(view.List.ItemContainerGenerator.ContainerFromItem(view.List.SelectedItem));

                void CheckContainers()
                {
                    window.UpdateLayout();
                    Assert.Equal(2_000, view.List.Items.Count);
                    Assert.InRange(LiveFocus.Descendants(view.List).OfType<ListBoxItem>().Count(), 1, 100);
                }
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task EditorValidationAndSettingsControlsReachTheirModels()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.EmptyStore(new Clock());
            var host = new Host();
            var closed = false;
            var editor = new ReminderEditor(store, new(), _ => closed = true);
            Layout(editor, 665, 650);
            Assert.False(Find<PDButton>(editor, "Save").IsEnabled);
            Find<TextBox>(editor, "Title").Text = "בדיקת תזכורת";
            var save = Find<PDButton>(editor, "Save");
            Assert.True(save.IsEnabled);
            Click(save);
            Assert.True(closed);
            Assert.Equal("בדיקת תזכורת", Assert.Single(store.Reminders).Title);

            var settings = new SettingsViews(store, host, SettingsPage.General).Root;
            Layout(settings, 810, 620);
            Click(Find<CheckBox>(settings, "Start with Windows"));
            Assert.True(host.StartsWithWindows);
            Find<ComboBox>(settings, "Default snooze").SelectedIndex = 0;
            Assert.Equal(Remind.Option.Minutes10, store.DefaultSnooze);
            settings.Go("Pop-ups");
            Layout(settings, 810, 620);
            Find<ComboBox>(settings, "When a reminder comes due, Claude").SelectedIndex = 2;
            Assert.False(store.PopupPrefs.Override(PopupPrefs.Kind.Due, AgentKind.Claude));
            settings.Go("Phone");
            Layout(settings, 810, 620);
            Assert.False(Find<PDButton>(settings, "Send Test Notification").IsEnabled);
            Assert.Equal("", Find<PasswordBox>(settings, "Access token (optional)").Password);
            settings.Go("Agents");
            Layout(settings, 810, 620);
            Click(Find<CheckBox>(settings, "Allow automatic runs"));
            Assert.True(store.AllowsAutomaticRuns);
        });
    }

    [Fact]
    public async Task MainDueAndFailurePillsUseFilledRolesAndGlyphs()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.SampleStore(new Clock());
            store.Main.SetFilter(store, MainFilter.All);
            var host = new Host();
            var page = new MainPage(store, host, new MainWindows(store, host));
            Layout(page, 820, 640);
            var pills = LiveFocus.Descendants(page.List).OfType<PDPill>().ToArray();

            Check("Due", PDGlyph.Bell, PDRole.Turn);
            Check("Launch failed", PDGlyph.Warning, PDRole.Fix);

            void Check(string label, string glyph, PDRole role)
            {
                Assert.Contains(pills, pill =>
                {
                    var words = LiveFocus.Descendants(pill).OfType<TextBlock>().Select(text => text.Text).ToArray();
                    return words.Contains(label) && words.Contains(glyph)
                        && ReferenceEquals(page.FindResource(PDColor.RoleCircle(role)), pill.Background);
                });
            }
        });
    }

    [Fact]
    public async Task EditorFooterKeepsReminderActionsLeftAndSheetActionsRight()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.SampleStore(new Clock());
            foreach (var width in new[] { 532.0, 665.0 })
            {
                var editor = new ReminderEditor(store, new("7a3c9eb2"), _ => { });
                Layout(editor, width, 650);
                var run = Find<PDButton>(editor, "Run Now");
                var copy = Find<PDButton>(editor, Store.CopyForAgentTitle);
                var cancel = Find<PDButton>(editor, "Cancel");
                var save = Find<PDButton>(editor, "Save");
                Assert.True(Bounds(run, editor).Right < Bounds(copy, editor).Left);
                Assert.True(Bounds(copy, editor).Right < width / 2);
                Assert.True(Bounds(cancel, editor).Left > width / 2);
                Assert.Equal(width - 24, Bounds(save, editor).Right, 0);
                Assert.Contains(LiveFocus.Descendants(copy).OfType<TextBlock>(), text => text.Text == PDGlyph.Copy);

                store.CopyForAgent("7a3c9eb2", Store.CopyFeedback.Editor);
                var copied = new ReminderEditor(store, new("7a3c9eb2"), _ => { });
                Layout(copied, width, 650);
                Assert.Contains(LiveFocus.Descendants(Find<PDButton>(copied, "Copied")).OfType<TextBlock>(),
                    text => text.Text == PDGlyph.Check);
                store.CopyForAgent("7a3c9eb2", Store.CopyFeedback.Menu);

                var closed = new ReminderEditor(store, new("6f2b8da1"), _ => { });
                Layout(closed, width, 650);
                Assert.True(Bounds(Find<PDButton>(closed, "Duplicate…"), closed).Left > width / 2);
                Assert.Equal(width - 24, Bounds(Find<PDButton>(closed, "Close"), closed).Right, 0);
            }
        });
    }

    [Fact]
    public async Task CustomLauncherExplainsFocusInTheLauncherGroup()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.EmptyStore(new Clock());
            store.SetPreference(LaunchSettings.Key.Launcher, Launcher.Custom.Raw());
            var settings = new SettingsViews(store, new Host(), SettingsPage.Sessions).Root;
            Layout(settings, 810, 620);
            var groups = LiveFocus.Descendants(settings).OfType<PDGroup>().ToArray();
            Assert.Equal(3, groups.Length);
            Assert.Contains(LiveFocus.Descendants(groups[0]).OfType<TextBlock>(), text => text.Text == "A custom command opens as its line says.");
            Assert.DoesNotContain(groups, group => group.Title == "Showing the session");
        });
    }

    private static Rect Bounds(FrameworkElement child, FrameworkElement root) =>
        child.TransformToAncestor(root).TransformBounds(new Rect(child.RenderSize));

    [Fact]
    public async Task MainEditorAndEverySettingsPageFitSmallWorkAreas()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var host = new Host();
            using var store = Fixtures.AutomationStore(new Clock());
            var windows = new MainWindows(store, host);
            foreach (var room in new[] { new Rect(0, 0, 1280, 672), new Rect(0, 0, 640, 420) })
            {
                PDScreen.MadeUp = room;
                try
                {
                    Check(new MainWindow(store, host, windows));
                    Check(new PDWindow("Edit Reminder", new ReminderEditor(store, new("c0de0004"), _ => { }), 665, 690));
                    foreach (var page in Enum.GetValues<SettingsPage>())
                        Check(new PDWindow("Settings", new SettingsViews(store, host, page).Root, 810, 670));
                }
                finally { PDScreen.MadeUp = null; }
            }

            static void Check(PDWindow window)
            {
                window.ShowActivated = false;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = window.Top = 0;
                try
                {
                    window.Show();
                    Assert.Empty(PDScreen.Unreachable(window));
                }
                finally { window.Close(); }
            }
        });
    }

    [Fact]
    public void FileExplorerRevealRefusesFilesAndMissingFolders()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestFolder();
        Assert.False(ExplorerSelection.SelectFolder(home.Write("sample", "notes.txt"), home.Path));
        Assert.False(ExplorerSelection.SelectFolder(home["missing folder"], home.Path));
    }

    private static void Click(System.Windows.Controls.Primitives.ButtonBase button)
    {
        if (button is CheckBox toggle) toggle.IsChecked = !toggle.IsChecked;
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }

    private static T Find<T>(DependencyObject root, string name) where T : FrameworkElement =>
        Assert.Single(LiveFocus.Descendants(root).OfType<T>(), control => AutomationProperties.GetName(control) == name);

    private static void Layout(FrameworkElement page, double width, double height)
    {
        page.Measure(new Size(width, height));
        page.Arrange(new Rect(0, 0, width, height));
        page.UpdateLayout();
    }

    internal sealed class Host : IHostActions
    {
        public bool StartsWithWindows { get; set; }
        public (string Path, bool OnPath) CommandLine => (@"C:\Apps\AgentReminders\bin\agent-reminders.exe", true);
        public FrameworkElement? UpdateSettings() => null;
        public FrameworkElement? UsageSettings() => null;
        public void ShowWelcome() { }
        public void ShowGuide() { }
        public void ShowWhatsNew() { }
        public void ShowAgentGuide() { }
        public void ShowAbout() { }
        public void ReportBug() { }
        public void RequestFeature() { }
        public void CheckForUpdates() { }
        public void Quit() { }
    }
}
