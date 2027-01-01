using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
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

                LiveFocus.Descendants(view.Search).OfType<TextBox>().First().Text = "Reminder 0012"; // as typed: Value from code does not call the app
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
