using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using AgentReminders.App;
using PadinaDesign;
using PadinaKit;

namespace AgentReminders.Tests;

public sealed class NotificationHistoryPageTests
{
    [Fact]
    public async Task HistoryIsInTheMainWindowAndUsesLiveActions()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.HistoryStore(new Clock());
            var host = new MainWindowsTests.Host();
            var view = new App.MainView(store, host, new MainWindows(store, host));
            Assert.True(view.Press(Key.H, ModifierKeys.Control, false, true));
            Assert.True(view.ShowingHistory);
            var rows = store.History.LoadNow().Entries;
            var closed = rows.Single(r => r.Refs["reminder"] == "1a2b3c4d");
            var buttons = HistoryActions.Reminder(closed, store).Buttons!;
            Assert.Equal(new[] { "run", "reopen", "copy", "details" }, buttons.Select(b => b.Id));
            var due = rows.Single(r => r.Refs["reminder"] == "8b4daf03");
            var showing = HistoryActions.Reminder(due, store);
            var reminder = store.Reminder(due.Refs["reminder"])!;
            var shared = NotificationContent.ReminderButtons(store, reminder, false);
            Assert.Equal(new[] { shared.Primary.Label }.Concat(shared.Actions.Select(a => a.Label)).Append(shared.Close.Label),
                showing.Buttons!.Select(b => b.Title));

            var reopen = buttons.Single(b => b.Id == "reopen");
            store.ReopenShown([store.Reminder("1a2b3c4d")!]);
            reopen.Run!();
            Assert.Equal(ReminderStatus.Scheduled, store.Reminder("1a2b3c4d")!.Status);
            view.Reveal("1a2b3c4d");
            Assert.False(view.ShowingHistory);
        });
    }

    [Fact]
    public async Task HistorySharesTheToolbarSearchWithTheReminderLists()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.HistoryStore(new Clock());
            store.Main.SetFilter(store, MainFilter.All);
            var host = new MainWindowsTests.Host();
            var window = new MainWindow(store, host, new MainWindows(store, host)) { ShowActivated = false };
            try
            {
                window.Show();
                var view = window.View;
                var search = view.Search;
                var box = Assert.Single(search.Children.OfType<TextBox>());
                box.Text = "deploy soak";
                Assert.True(view.Press(Key.H, ModifierKeys.Control, false, true));
                Until(() => !view.HistoryFeed.Loading && search.Next is ListBox history && history != view.List);
                Assert.Same(search, Assert.Single(LiveFocus.Descendants(view).OfType<PDSearch>()));
                Assert.Equal("deploy soak", search.Value);

                box.Text = "no matching notification";
                Until(() => LiveFocus.Descendants(view).OfType<TextBlock>().Any(text =>
                    text.IsVisible && text.Text == "No notifications match your search."));
                box.Text = "flaky integration";
                Assert.Equal("flaky integration", store.Main.Search);

                var sidebar = Assert.Single(LiveFocus.Descendants(view).OfType<PDSidebar>());
                var all = Assert.Single(LiveFocus.Descendants(sidebar).OfType<ListBoxItem>(), row =>
                    AutomationProperties.GetName(row).StartsWith("All,", StringComparison.Ordinal));
                var peer = UIElementAutomationPeer.CreatePeerForElement(all)!;
                Assert.IsAssignableFrom<ISelectionItemProvider>(peer.GetPattern(PatternInterface.SelectionItem)).Select();
                Until(() => !view.ShowingHistory && search.Next == view.List);
                Assert.Equal("flaky integration", search.Value);
                Assert.Single(view.List.Items);

                view.ShowHistory(focus: false);
                Assert.Equal("flaky integration", search.Value);
                view.HistoryFeed.OpenId = ReminderNotices.Id(store.Reminder("1a2b3c4d")!);
                Until(() => search.Value.Length == 0);
                Assert.Empty(store.Main.Search);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task HistoryPictures()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.HistoryStore(new Clock());
            using var empty = Fixtures.EmptyStore(new Clock());
            WpfHost.Save("notification-history", () =>
                MakeWindowPage(store, ReminderNotices.Id(store.Reminder("1a2b3c4d")!)), 820, 735);
            WpfHost.Save("notification-history-empty", () => MakeWindowPage(empty), 760, 520);
            WpfHost.Save("notification-history-setting", () =>
            {
                var setting = new NoticeDaysSetting(7, (_, _) => Task.FromResult<int?>(4), (_, _) => Task.FromResult<string?>(null));
                var group = SettingsViews.HistoryGroup(setting);
                group.Measure(new Size(570, 260));
                group.Arrange(new Rect(0, 0, 570, 260));
                var number = Assert.IsType<PDNumber>(setting.Children[0]);
                number.Value = 4;
                var arrow = LiveFocus.Descendants(number).OfType<PDButton>().Single(button =>
                    AutomationProperties.GetName(button) == "Decrease Keep notification history");
                arrow.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Until(() => LiveFocus.Descendants(setting).OfType<PDButton>().Any(button =>
                    AutomationProperties.GetName(button) == "Delete 4 Entries"));
                Assert.Contains(LiveFocus.Descendants(setting).OfType<TextBlock>(),
                    text => text.Text == "Keeping history for 3 days will delete 4 entries.");
                return new PDPane(group);
            }, 500, 255);
        });
    }

    private static App.MainView MakeWindowPage(Store store, Guid? open = null)
    {
        var host = new MainWindowsTests.Host();
        var view = new App.MainView(store, host, new MainWindows(store, host));
        view.HistoryFeed.Reload();
        Until(() => !view.HistoryFeed.Loading);
        if (open is { } id) view.HistoryFeed.OpenId = id;
        view.ShowHistory(focus: false);
        return view;
    }

    private static void Until(Func<bool> done)
    {
        var at = DateTimeOffset.UtcNow.AddSeconds(3);
        var dispatcher = Dispatcher.CurrentDispatcher;
        while (!done() && DateTimeOffset.UtcNow < at)
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        Assert.True(done());
    }
}
