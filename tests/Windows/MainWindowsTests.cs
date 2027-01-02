using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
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
    public async Task ReminderShortcutsLeaveTheFocusedSearchFieldAlone()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            using var store = Fixtures.SampleStore(new Clock());
            var host = new Host();
            var window = new MainWindow(store, host, new MainWindows(store, host));
            try
            {
                window.Show();
                window.Activate();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var view = window.View;
                view.Reveal("1a2b3c4d");
                var search = Find<TextBox>(view.Search, "Search");
                Assert.True(RaiseKey(Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement), Key.F, ctrl: true));
                Assert.Same(search, Keyboard.FocusedElement);
                search.Text = "deploy";
                view.Refresh();
                Assert.Equal(["1a2b3c4d"], store.Selection);

                foreach (var key in new[] { Key.Enter, Key.D, Key.E, Key.Delete })
                    Assert.False(RaiseKey(search, key, ctrl: true));
                Assert.Equal(ReminderStatus.Scheduled, store.Reminder("1a2b3c4d")!.Status);
                Assert.Null(store.Editing);
                Assert.DoesNotContain("1a2b3c4d", store.Failures.Keys);
                Assert.True(RaiseKey(search, Key.Escape));
                Assert.Empty(search.Text);
                Assert.True(RaiseKey(search, Key.N, ctrl: true));
                Assert.NotNull(store.Editing);

                Assert.True(view.List.Focus());
                Assert.True(RaiseKey(Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement), Key.D, ctrl: true));
                Assert.Equal(ReminderStatus.Done, store.Reminder("1a2b3c4d")!.Status);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task OpenReminderMenusKeepTheSelectionTheyWereBuiltFor()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var store = Fixtures.SampleStore(new Clock());
            var host = new Host();
            var windows = new MainWindows(store, host);
            var commands = new AgentRemindersApp(store, host, windows, new MainPage(store, host, windows));
            const string first = "1a2b3c4d", second = "2b3c4d5e", third = "7a3c9eb2";
            store.Selection.Add(first);
            var reminderMenu = commands.Menu.Items.OfType<MenuItem>().Single(item => (string)item.Header == "_Reminder");
            reminderMenu.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, reminderMenu));
            var done = reminderMenu.Items.OfType<MenuItem>().Single(item => (string)item.Header == "Mark as Done");

            store.Selection.Clear();
            store.Selection.Add(second);
            var context = commands.ContextEntries().OfType<PDMenuEntry>().Single(item => item.Title == "Mark as Done");
            store.Selection.Clear();
            store.Selection.Add(third);

            done.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, done));
            context.Run!.Invoke();
            Assert.Equal(ReminderStatus.Done, store.Reminder(first)!.Status);
            Assert.Equal(ReminderStatus.Done, store.Reminder(second)!.Status);
            Assert.Equal(ReminderStatus.Scheduled, store.Reminder(third)!.Status);
        });
    }

    [Theory]
    [InlineData("Run Now", true)]
    [InlineData("Mark as Done", true)]
    [InlineData("Dismiss", false)]
    [InlineData("Snooze", false)]
    public async Task OpenReminderMenusRefuseAnOccurrenceThatMoved(string action, bool topMenu)
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var clock = new Clock();
            using var store = Fixtures.EmptyStore(clock);
            var row = new Reminder("abcd0001", "Example", clock.Now, clock.Now, "user") { Action = ReminderAction.New };
            var other = new Reminder("abcd0002", "Another", clock.Now, clock.Now, "user");
            store.Change(null, list => list.AddRange([row, other]));
            var host = new Host();
            var windows = new MainWindows(store, host);
            var commands = new AgentRemindersApp(store, host, windows, new MainPage(store, host, windows));
            store.Selection.Add(row.Id);
            if (action == "Snooze") store.Selection.Add(other.Id);

            Action invoke;
            if (topMenu)
            {
                var reminderMenu = commands.Menu.Items.OfType<MenuItem>().Single(item => (string)item.Header == "_Reminder");
                reminderMenu.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, reminderMenu));
                var item = reminderMenu.Items.OfType<MenuItem>().Single(item => (string)item.Header ==
                    (action == "Run Now" ? Look.Primary(row) : action));
                Assert.True(item.IsEnabled);
                invoke = () => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            }
            else
            {
                var entry = commands.ContextEntries().OfType<PDMenuEntry>().Single(item => item.Title == action);
                if (action == "Snooze")
                    entry = entry.Items!.OfType<PDMenuEntry>().Single(item => item.Title == Remind.Option.Hour1.Title());
                Assert.True(entry.Enabled);
                invoke = entry.Run!;
            }

            var moved = row with { DueAt = clock.Now.Plus(120) };
            store.File.Mutate(data => data.Reminders = [moved, other]);
            invoke();
            Assert.Equal(moved, store.Reminder(row.Id));
            Assert.Equal(other, store.Reminder(other.Id));
            Assert.Empty(store.Failures);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MainWindowShowsWhyAStaleUndoOrRedoWasRefused(bool redo)
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var clock = new Clock();
            using var store = Fixtures.EmptyStore(clock);
            var row = new Reminder("abcd0001", "Example", clock.Now.Plus(60), clock.Now, "user");
            store.Change(null, list => list.Add(row));
            Assert.Null(store.Save(row with { Title = "Changed title" }));
            if (redo) store.Undo();
            var host = new Host();
            var view = new MainPage(store, host, new MainWindows(store, host));
            store.File.Mutate(data => data.Reminders = [row with { Title = "Saved elsewhere" }]);

            Assert.True(view.Press(redo ? Key.Y : Key.Z, ModifierKeys.Control, onList: false, editingText: false));
            view.Refresh();
            Layout(view, 820, 640);
            Assert.Contains(LiveFocus.Descendants(view).OfType<TextBlock>(),
                line => line.Text.Contains("a reminder changed elsewhere", StringComparison.Ordinal));
            Assert.Equal("Saved elsewhere", store.Reminder(row.Id)?.Title);
        });
    }

    private static bool RaiseKey(UIElement target, Key key, bool ctrl = false)
    {
        var source = PresentationSource.FromVisual(target)!;
        var device = new RoutedKeyboard(source, ctrl);
        var args = new KeyEventArgs(device, source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        target.RaiseEvent(args);
        return args.Handled;
    }

    private sealed class RoutedKeyboard(PresentationSource source, bool ctrl) : KeyboardDevice(InputManager.Current)
    {
        public override PresentationSource ActiveSource => source;
        protected override KeyStates GetKeyStatesFromSystem(Key key) => ctrl && key == Key.LeftCtrl ? KeyStates.Down : KeyStates.None;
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
                var chosen = view.List.Items[4];
                view.List.SelectedItem = chosen;
                var selectedID = Assert.Single(store.Selection);
                store.Change(null, list =>
                {
                    var index = list.FindIndex(r => r.Id == selectedID);
                    list[index] = list[index] with { Title = "Moved", ClosedAt = now.Plus(60), SessionName = "Session 40" };
                });
                view.Refresh();
                Assert.Equal([selectedID], store.Selection);
                Assert.Single(view.List.SelectedItems);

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
                    var seen = new Dictionary<ListBoxItem, object>();
                    var reused = false;
                    var scroll = LiveFocus.Descendants(view.List).OfType<ScrollViewer>().First();
                    foreach (var offset in new[] { 0, 450, 900, 1350, 1800, 2250, 900, 0 })
                    {
                        scroll.ScrollToVerticalOffset(offset);
                        window.UpdateLayout();
                        var containers = LiveFocus.Descendants(view.List).OfType<ListBoxItem>().ToArray();
                        Assert.InRange(containers.Length, 1, 100);
                        foreach (var row in containers)
                        {
                            if (row.Content is not { } item || !view.List.Items.Contains(item)) continue;
                            if (seen.TryGetValue(row, out var before) && !ReferenceEquals(before, item)) reused = true;
                            seen[row] = item;
                        }
                    }
                    Assert.True(reused, "Scrolling should reuse a row container for another reminder.");
                }
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task ATouchedEditorFieldShowsItsProblemAndLeavesOtherFieldsQuiet()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            using var store = Fixtures.EmptyStore(new Clock());
            var editor = new ReminderEditor(store, new(), _ => { });
            var window = new PDWindow(editor.Heading, editor, 665, 690);
            try
            {
                window.Show();
                window.Activate();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.DoesNotContain("The title is empty", VisibleWords());
                Assert.False(Find<PDButton>(editor, "Save").IsEnabled);

                var title = Find<TextBox>(editor, "Title");
                Assert.True(title.Focus());
                Assert.True(Find<TextBox>(editor, "Notes").Focus());
                Assert.Contains("The title is empty", VisibleWords());
                title.Text = "Example";
                Find<RadioButton>(editor, "Start a new session").IsChecked = true;
                var prompt = Find<TextBox>(editor, "Prompt");
                Assert.DoesNotContain("The prompt is empty", VisibleWords());
                Assert.Equal("", AutomationProperties.GetItemStatus(prompt));
                prompt.Text = " ";
                Assert.Contains("The prompt is empty", VisibleWords());
                Assert.Equal("The prompt is empty", AutomationProperties.GetItemStatus(prompt));
                Assert.DoesNotContain("A folder is needed to start the session in", VisibleWords());
                Assert.False(Find<PDButton>(editor, "Save").IsEnabled);
            }
            finally { window.Close(); }

            IEnumerable<string> VisibleWords() => LiveFocus.Descendants(editor).OfType<TextBlock>()
                .Where(line => line.IsVisible).Select(line => line.Text);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReopenKeepsTheSheetOpenWithTheSavedReminderOrTheTypedDraft(bool typed)
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var clock = new Clock();
            using var store = Fixtures.EmptyStore(clock);
            var row = new Reminder("abcd0001", "Example", clock.Now.Plus(60), clock.Now, "user");
            store.Change(null, list => list.Add(row));
            if (!typed) Assert.True(store.Close([row.Id], ReminderStatus.Done));
            var closed = false;
            var editor = new ReminderEditor(store, new(row.Id), _ => closed = true);
            var window = new PDWindow(editor.Heading, editor, 665, 690);
            try
            {
                window.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if (typed)
                {
                    Find<TextBox>(editor, "Title").Text = "Typed title";
                    Assert.True(store.Close([row.Id], ReminderStatus.Done));
                }
                store.File.Mutate(data => data.Reminders = [store.Reminder(row.Id)! with { Title = "Saved title", Notes = "Saved notes" }]);
                Click(Find<PDButton>(editor, "Reopen"));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.True(window.IsVisible);
                Assert.False(closed);
                var reopened = Assert.IsType<ReminderEditor>(window.Content);
                Assert.Equal(typed ? "Typed title" : "Saved title", Find<TextBox>(reopened, "Title").Text);
                Assert.Equal(ReminderStatus.Scheduled, store.Reminder(row.Id)?.Status);
                if (typed)
                {
                    Click(Find<PDButton>(reopened, "Save"));
                    Assert.True(closed);
                    Assert.Equal("Typed title", store.Reminder(row.Id)?.Title);
                    Assert.Equal("Saved notes", store.Reminder(row.Id)?.Notes);
                }
                else Assert.Equal("Saved notes", Find<TextBox>(reopened, "Notes").Text);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task InvalidTimeKeepsSaveDisabledAfterFocusMoves()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            using var store = Fixtures.SampleStore(new Clock());
            var closed = false;
            var editor = new ReminderEditor(store, new("8b4daf03"), _ => closed = true);
            var window = new PDWindow(editor.Heading, editor, 665, 690);
            try
            {
                window.Show();
                window.Activate();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var time = Find<TextBox>(editor, "Due time");
                Assert.True(time.Focus());
                time.Text = "unreadable";
                Assert.True(editor.HasUnsavedChanges);
                Assert.False(Find<PDButton>(editor, "Save").IsEnabled);
                Assert.True(Find<TextBox>(editor, "Title").Focus());
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.False(Find<PDButton>(editor, "Save").IsEnabled);
                Assert.Contains(LiveFocus.Descendants(editor).OfType<TextBlock>(), line =>
                    line.Visibility == Visibility.Visible && line.Text.StartsWith("Enter a time", StringComparison.Ordinal));
                Assert.False(closed);
                Click(Find<PDButton>(editor, "In 1 Hour"));
                Assert.True(Find<PDButton>(editor, "Save").IsEnabled);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task FinishingAClosedRunLeavesTheNextEditorsDraftOpen()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(async () =>
        {
            var clock = new Clock();
            var launches = new PendingLaunch();
            using var store = new Store(new(null), Store.Mode.App, false, clock: clock, launcher: launches);
            var first = new Reminder("ab000001", "First", clock.Now.Plus(3600), clock.Now, "user") { Action = ReminderAction.New };
            var second = first with { Id = "ab000002", Title = "Second" };
            store.Change(null, list => list.AddRange([first, second]));
            var windows = new MainWindows(store, new Host());
            try
            {
                windows.ShowEditor(new(first.Id));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var (initial, editor) = CurrentEditor();
                Click(Find<PDButton>(editor, "Run Now"));
                Assert.Contains(first.Id, store.Launching);
                Assert.False(Find<TextBox>(editor, "Title").IsEnabled);
                initial.Close();

                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                windows.ShowEditor(new(second.Id));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var (replacement, fresh) = CurrentEditor();
                Find<TextBox>(fresh, "Title").Text = "Unsaved title";
                Assert.True(windows.HasUnsavedEditor);
                launches.Finish.SetResult((null, ""));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                Assert.DoesNotContain(first.Id, store.Launching);
                Assert.True(replacement.IsVisible);
                Assert.Equal("Unsaved title", Find<TextBox>(fresh, "Title").Text);
                Assert.True(windows.HasUnsavedEditor);
            }
            finally { windows.CloseAll(); }
        });

        static (Window, ReminderEditor) CurrentEditor()
        {
            var window = Assert.Single(Application.Current.Windows.OfType<Window>(), w => w.Content is ReminderEditor);
            return (window, (ReminderEditor)window.Content);
        }
    }

    private sealed class PendingLaunch : IAppLauncher
    {
        internal TaskCompletionSource<(string?, string)> Finish { get; } = new();
        public bool IsInstalled(Launcher launcher) => true;
        public async Task<LaunchOutcome> Launch(Reminder reminder, LaunchRequest request)
        {
            var (error, note) = await Finish.Task;
            return new(error, note);
        }
    }

    [Fact]
    public async Task SettingsRollbackIsInlineAndActivationReadsTheSavedValue()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            using var home = new TestFolder();
            var path = home["settings.json"];
            var prefs = Prefs.File(path);
            prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, true);
            using var store = new Store(new(null), Store.Mode.App, false, prefs, new Clock());
            var settings = new SettingsViews(store, new Host(), SettingsPage.Agents);
            Layout(settings.Root, 810, 620);
            var toggle = Find<CheckBox>(settings.Root, "Allow automatic runs");
            using (var locked = System.IO.File.Open(path, System.IO.FileMode.Open, System.IO.FileAccess.ReadWrite, System.IO.FileShare.None))
            {
                Click(toggle);
                Assert.True(toggle.IsChecked);
                Assert.True(store.AllowsAutomaticRuns);
                Assert.Contains(LiveFocus.Descendants(settings.Root).OfType<TextBlock>(),
                    line => line.Visibility == Visibility.Visible && line.Text == "Couldn’t save this setting.");
            }
            prefs.Set(LaunchSettings.Key.AllowAutomaticRuns, false);
            settings.RefreshActivation();
            Layout(settings.Root, 810, 620);
            Assert.False(Find<CheckBox>(settings.Root, "Allow automatic runs").IsChecked);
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
        await WpfHost.Run(async () =>
        {
            using var store = Fixtures.SampleStore(new Clock(), windows: new WpfHost.FakeClipboard());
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

                await store.CopyForAgent("7a3c9eb2", Store.CopyFeedback.Editor);
                var copied = new ReminderEditor(store, new("7a3c9eb2"), _ => { });
                Layout(copied, width, 650);
                Assert.Contains(LiveFocus.Descendants(Find<PDButton>(copied, "Copied")).OfType<TextBlock>(),
                    text => text.Text == PDGlyph.Check);
                await store.CopyForAgent("7a3c9eb2", Store.CopyFeedback.Menu);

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
