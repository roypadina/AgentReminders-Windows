using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PadinaDesign;
using PadinaKit;
using static PadinaDesign.PD;

namespace AgentReminders.App;

internal sealed class MainView : DockPanel
{
    private sealed record Section(string Title, SearchToken? Token);
    private sealed record Item(Section Section, ReminderRow Row);

    private readonly Store store;
    private readonly AgentRemindersApp commands;
    private readonly PDSidebar sidebar;
    private readonly PDSearch search;
    private readonly PDButton add;
    private readonly PDButton grouping;
    private readonly Border notice = new();
    private readonly Border empty = new();
    private const string HistoryKey = "History";
    private readonly Border historyHost = new();
    private readonly FrameworkElement remindersPage;
    private readonly IHostActions host;
    private NoticeHistoryPage? history;
    private NoticeFeed? historyFeed;
    internal NoticeFeed HistoryFeed => historyFeed ??= new(store.History);
    private int historyDays;
    internal bool ShowingHistory { get; private set; }
    private ValueList<ListGroup>? sections;
    private ValueList<FilterItem>? filters;
    private EmptyList? emptyState;
    private (string? Problem, string? ClipboardProblem, string? UndoRefusal, bool Copied) notices;
    private bool filling, queued;
    private int reveals;

    internal ListBox List { get; } = new ListBox { SelectionMode = SelectionMode.Extended }.Named("Reminders");
    internal PDSearch Search => search;

    internal MainView(Store store, IHostActions host, IMainWindows windows)
    {
        this.store = store;
        this.host = host;
        commands = new(store, host, windows, this);
        sidebar = new PDSidebar("Reminders", key =>
        {
            if (key == HistoryKey) ShowHistory(focus: false);
            else if (Enum.TryParse<MainFilter>(key, out var value))
            {
                ShowingHistory = false;
                store.Main.SetFilter(store, value);
                Refresh();
            }
        });

        search = new PDSearch("Search", text =>
        {
            store.Main.SetSearch(store, text);
            if (ShowingHistory) history?.SearchChanged();
        }, "Search") { Next = List };
        add = new PDButton("New Reminder", () => store.Edit(), "New Reminder (Ctrl+N)", PDButtonKind.Filled, glyph: PDGlyph.Add);
        grouping = new PDButton("Group By", () => { }, "Group reminders", menu: true);
        grouping.Click += (_, _) => PDMenu.Below(grouping, Enum.GetValues<MainGroup>().Select(group =>
            new PDMenuEntry(group.ToString(), () => store.Main.SetGroup(store, group), On: group == store.Main.Group(store))));
        var toolbar = Fill(search, right: H(8, grouping, add).Margin(10, 0, 0)).Margin(10, 8, 10, 8);

        List.SetResourceReference(StyleProperty, "PD.List");
        List.ItemContainerStyle = new Style(typeof(ListBoxItem), (Style)FindResource("PD.CardItem"))
        {
            Setters =
            {
                new Setter(FocusVisualStyleProperty, FindResource("PD.FocusRow")),
                new Setter(AutomationProperties.NameProperty, new Binding { Converter = new Project(value => Spoken(((Item)value).Row)) }),
            },
        };
        // The standard kit list uses physical scrolling with fully constructed rows.
        // Let the recycling panel own scrolling, including inside groups.
        var viewer = new FrameworkElementFactory(typeof(ScrollViewer), "PART_ScrollViewer");
        viewer.SetValue(ScrollViewer.CanContentScrollProperty, true);
        viewer.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        viewer.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        viewer.SetValue(FocusableProperty, false);
        viewer.AppendChild(new FrameworkElementFactory(typeof(ItemsPresenter)));
        List.Template = new ControlTemplate(typeof(ListBox)) { VisualTree = viewer };
        ScrollViewer.SetCanContentScroll(List, true);
        VirtualizingPanel.SetVirtualizationMode(List, VirtualizationMode.Recycling);
        VirtualizingPanel.SetIsVirtualizing(List, true);
        VirtualizingPanel.SetIsVirtualizingWhenGrouping(List, true);
        VirtualizingPanel.SetScrollUnit(List, ScrollUnit.Pixel);
        List.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel)));
        List.ItemTemplate = Template(value => Draw(((Item)value).Row));
        List.GroupStyle.Add(new GroupStyle
        {
            Panel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel))),
            HeaderTemplate = Template(value => Heading((Section)((CollectionViewGroup)value).Name)),
        });
        List.SelectionChanged += (_, e) =>
        {
            if (filling) return;
            foreach (Item item in e.RemovedItems) store.Selection.Remove(item.Row.ID);
            foreach (Item item in e.AddedItems) store.Selection.Add(item.Row.ID);
        };
        List.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount != 2 || e.OriginalSource is not DependencyObject source ||
                ItemsControl.ContainerFromElement(List, source) is not ListBoxItem { Content: Item item }) return;
            e.Handled = true;
            store.Edit(item.Row.ID);
        };
        List.PreviewMouseRightButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(List, source) is ListBoxItem row && !row.IsSelected)
                List.SelectedItem = row.Content;
        };
        List.ContextMenu = new ContextMenu();
        List.ContextMenuOpening += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && HeadingAbove(source)) return;
            if (store.Selection.Count == 0) { e.Handled = true; return; }
            // Open the freshly evaluated menu for both the pointer and the keyboard.
            var menu = PDMenu.Make(commands.ContextEntries());
            menu.PlacementTarget = List;
            menu.Placement = e.CursorLeft < 0 && Keyboard.FocusedElement is ListBoxItem
                ? System.Windows.Controls.Primitives.PlacementMode.Bottom
                : System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            if (e.CursorLeft < 0 && Keyboard.FocusedElement is ListBoxItem target) menu.PlacementTarget = target;
            e.Handled = true;
            menu.IsOpen = true;
        };

        empty.Visibility = Visibility.Collapsed;
        var body = new Grid { Children = { List, empty } };
        remindersPage = Fill(body, top: notice);
        var page = Fill(new Grid { Children = { remindersPage, historyHost } }, top: toolbar);
        var columns = new PDColumns("Reminders", [new(sidebar, 132, 230, "Sidebar width"), new(page, 365, 550, "Reminders width")]);
        AddDocked(commands.Menu, Dock.Top);
        Children.Add(columns);
        SetResourceReference(BackgroundProperty, PDColor.Window);

        PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            var modifiers = e.KeyboardDevice.Modifiers;
            if (key == Key.F && modifiers == ModifierKeys.Control)
            {
                search.Focus();
                e.Handled = true;
                return;
            }
            if (Press(key, modifiers, List.IsKeyboardFocusWithin,
                AgentRemindersApp.IsTextInput(Keyboard.FocusedElement as DependencyObject))) e.Handled = true;
        };
        Loaded += (_, _) => { store.Changed += Queue; Refresh(); };
        Unloaded += (_, _) => store.Changed -= Queue;
        Refresh();
    }

    private void AddDocked(UIElement child, Dock edge)
    {
        SetDock(child, edge);
        Children.Add(child);
    }

    private void Queue()
    {
        if (queued) return;
        queued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
        {
            queued = false;
            if (IsLoaded) Refresh();
        });
    }

    private static bool HeadingAbove(DependencyObject source)
    {
        for (DependencyObject? item = source; item is Visual; item = VisualTreeHelper.GetParent(item))
        {
            if (item is PDHeading { ContextMenu: not null }) return true;
            if (item is ListBox) return false;
        }
        return false;
    }

    internal bool Press(Key key, ModifierKeys modifiers, bool onList, bool editingText) =>
        commands.Press(key, modifiers, onList, editingText);

    internal void ShowHistory(bool focus = true)
    {
        ShowingHistory = true;
        store.Selection.Clear();
        history ??= HistoryPage.Make(store, HistoryFeed, host, search);
        Refresh();
        if (focus) search.Focus();
    }

    internal void Reveal(string id)
    {
        if (store.Reminder(id) is not { } reminder) return;
        ShowingHistory = false;
        store.Main.Reveal(store, reminder);
        Refresh(id);
    }

    internal void Refresh(string? reveal = null)
    {
        var selectedFilter = store.Main.Current(store);
        var newFilters = store.Main.Filters(store);
        if (filters != newFilters)
        {
            filters = newFilters;
            var items = newFilters.Select(item => new PDSidebarItem(item.Filter.ToString(), item.Title,
                FilterGlyph(item.Filter), item.Count)).ToArray();
            sidebar.Set([new("open", "", items[..3]), new("closed", "", items[3..6]), new("all", "", items[6..]),
                new("history", "", [new(HistoryKey, "Notification History", PDGlyph.History)])]);
            // The kit hides untitled headings. Keep the gap on their bodies so it isn't a selectable row.
            if (sidebar.Content is Panel stack)
                foreach (var section in stack.Children.OfType<StackPanel>().Skip(1))
                    section.Margin = new Thickness(0, 12, 0, 0);
        }
        sidebar.Selected = ShowingHistory ? HistoryKey : selectedFilter.ToString();
        if (search.Value != store.Main.Search)
        {
            search.Value = store.Main.Search;
            if (ShowingHistory) history?.SearchChanged();
        }
        grouping.Visibility = ShowingHistory ? Visibility.Collapsed : Visibility.Visible;
        add.IsEnabled = !store.ChangesOff;
        commands.Refresh();
        historyHost.Child = ShowingHistory ? history : null;
        remindersPage.Visibility = ShowingHistory ? Visibility.Collapsed : Visibility.Visible;
        if (ShowingHistory)
        {
            if (historyDays != store.HistoryDays)
            {
                historyDays = store.HistoryDays;
                history?.DaysChanged();
            }
            return;
        }

        var next = store.Main.Sections(store);
        var noItems = next.Count == 0;
        List.Visibility = noItems ? Visibility.Collapsed : Visibility.Visible;
        var changed = sections != next;
        var scroll = changed ? LiveFocus.Descendants(List).OfType<ScrollViewer>().FirstOrDefault() : null;
        var offset = scroll?.VerticalOffset ?? 0;
        var restoreFocus = changed && List.IsKeyboardFocusWithin;
        filling = true;
        try
        {
            if (changed)
            {
                sections = next;
                var items = next.SelectMany(group =>
                {
                    var section = new Section(group.Title, group.Token);
                    return group.Rows.Select(row => new Item(section, row));
                }).ToArray();
                store.Selection.IntersectWith(items.Select(item => item.Row.ID));
                var source = new ListCollectionView(items);
                if (next.Count != 0 && next[0].Title.Length != 0)
                    source.GroupDescriptions.Add(new PropertyGroupDescription(nameof(Item.Section)));
                List.ItemsSource = source;
            }
            if (changed || !store.Selection.SetEquals(List.SelectedItems.Cast<Item>().Select(item => item.Row.ID)))
            {
                List.SelectedItems.Clear();
                if (store.Selection.Count > 0)
                    foreach (Item item in List.Items)
                        if (store.Selection.Contains(item.Row.ID)) List.SelectedItems.Add(item);
            }
        }
        finally { filling = false; }

        if (store.Reveals != reveals)
        {
            reveals = store.Reveals;
            reveal ??= store.Revealed;
        }
        if (reveal is not null && List.Items.Cast<Item>().FirstOrDefault(item => item.Row.ID == reveal) is { } found)
        {
            if (List.IsLoaded) List.UpdateLayout();
            List.ScrollIntoView(found);
            if (Window.GetWindow(this)?.IsActive == true)
            {
                List.UpdateLayout();
                (List.ItemContainerGenerator.ContainerFromItem(found) as ListBoxItem ?? (Control)List).Focus();
            }
        }
        else if (scroll is not null)
        {
            scroll.ScrollToVerticalOffset(offset);
        }
        if (restoreFocus && !List.IsKeyboardFocusWithin && List.Visibility == Visibility.Visible)
        {
            if (List.SelectedItem is { } selected && List.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem row)
                row.Focus();
            else
                List.Focus();
        }

        empty.Visibility = noItems ? Visibility.Visible : Visibility.Collapsed;
        if (noItems && store.Main.Empty(store) is { } state && emptyState != state)
        {
            emptyState = state;
            var buttons = state.Buttons?.Select(button => new PDButton(button.Label,
                () => commands.Run(new MenuEntry(button.Label, button.Kind, button.Enabled)), button.Tip ?? button.Label,
                button.Prominent ? PDButtonKind.Filled : PDButtonKind.Plain) { IsEnabled = button.Enabled }).ToArray();
            empty.Child = new ScrollViewer { Focusable = false, Content = new PDEmpty(state.Title, state.Text ?? "",
                store.Main.Search.Length > 0 ? PDGlyph.Search : PDGlyph.Bell,
                action: buttons is null ? null : new PDFlow(8, buttons)) };
        }
        UpdateNotice();
    }

    private void UpdateNotice()
    {
        var next = (Problem: StatusPanelView.FileBanner(store), store.ClipboardProblem, store.UndoRefusal,
            Copied: store.CopiedForAgent is not null && store.Feedback == Store.CopyFeedback.Menu);
        if (notices == next) return;
        var announce = next.UndoRefusal != notices.UndoRefusal && next.UndoRefusal is not null ? next.UndoRefusal
            : next.ClipboardProblem != notices.ClipboardProblem ? next.ClipboardProblem : next.Problem != notices.Problem ? next.Problem : null;
        notices = next;
        notice.Child = V(6,
            next.Problem is null ? null : new PDBanner(next.Problem).Margin(10, 0, 10, 5),
            next.UndoRefusal is null ? null : new PDBanner(next.UndoRefusal).Margin(10, 0, 10, 5),
            next.ClipboardProblem is null ? null : new PDBanner(next.ClipboardProblem).Margin(10, 0, 10, 5),
            next.Copied ? new PDBanner(Store.CopyForAgentConfirmation, PDGlyph.Check, PDRole.Done).Margin(10, 0, 10, 5) : null);
        if (announce is not null) Announce(notice, announce);
    }

    internal static void Announce(FrameworkElement element, string message)
    {
        if (!element.IsLoaded || !AutomationPeer.ListenerExists(AutomationEvents.Notification)) return;
        var peer = UIElementAutomationPeer.CreatePeerForElement(element) ?? new FrameworkElementAutomationPeer(element);
        peer.RaiseNotificationEvent(AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, message, AppLook.Name);
    }

    private FrameworkElement Heading(Section section)
    {
        var heading = new PDHeading(section.Title).Named(section.Title);
        if (section.Token is { } token)
        {
            heading.Focusable = true;
            heading.ContextMenu = PDMenu.Make([new(token.Title, () => { store.Main.SetSearch(store, token.Query); search.Focus(); })]);
        }
        return heading;
    }

    private static FrameworkElement Draw(ReminderRow row)
    {
        var title = Said(row.Title, row.Strong ? PDFont.BodyStrong : PDFont.Body, row.Dimmed ? PDColor.SecondaryInk : PDColor.Ink);
        var line = Look.Line(row.Place, row.Owner) ?? row.Kind;
        var age = Text(row.Age, PDFont.Meta, PDColor.SecondaryInk).Margin(8, 0, 0);
        var words = V(3, Fill(title, right: age), Said(line, PDFont.Meta, PDColor.SecondaryInk));
        if (row.Pills.Count > 0)
            words.Children.Add(new PDFlow(4, row.Pills.Select((pill, index) => new PDPill(pill.Label,
                pill.Symbol is { } symbol ? AppLook.Glyph(symbol) : "", Role(pill.Tone),
                filled: index == 0 && (pill.Tone is Tone.Fix or Tone.Turn))).ToArray()));
        var sign = new PDSign(Role(row.Tone), AppLook.Glyph(row.Symbol), 28) { VerticalAlignment = VerticalAlignment.Top };
        var body = Fill(words, left: sign.Margin(0, 0, 8));
        body.ToolTip = row.Tooltip;
        return body;
    }

    private static string Spoken(ReminderRow row) => Look.Line(row.Title, row.Kind, row.Age, row.Place, row.Owner,
        row.StateSentence, string.Join(", ", row.Pills.Select(pill => pill.Label))) ?? row.Title;

    internal static PDRole Role(Tone tone) => tone switch
    {
        Tone.Turn => PDRole.Turn, Tone.Fix => PDRole.Fix, Tone.Waiting => PDRole.Waiting,
        Tone.Done => PDRole.Done, Tone.News => PDRole.News, _ => PDRole.Quiet,
    };

    private static string FilterGlyph(MainFilter filter) => filter switch
    {
        MainFilter.Due => AppLook.Glyph("bell.badge"),
        MainFilter.Upcoming => AppLook.Glyph("clock.arrow.circlepath"),
        MainFilter.Snoozed => AppLook.Glyph("moon.zzz"),
        MainFilter.Done => AppLook.Glyph("checkmark.circle"),
        MainFilter.Dismissed => AppLook.Glyph("xmark.circle"),
        MainFilter.Expired => AppLook.Glyph("hourglass"),
        _ => AppLook.Glyph("rectangle.stack"),
    };

    private static DataTemplate Template(Func<object, FrameworkElement> draw)
    {
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetBinding(ContentPresenter.ContentProperty, new Binding { Converter = new Project(draw) });
        return new DataTemplate { VisualTree = presenter };
    }

    private sealed class Project(Func<object, object> project) : IValueConverter
    {
        public object Convert(object value, Type targetType, object? parameter, CultureInfo culture) =>
            value is null || value == DependencyProperty.UnsetValue ? DependencyProperty.UnsetValue : project(value);
        public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
