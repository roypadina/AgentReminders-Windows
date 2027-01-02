using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PadinaDesign;

namespace AgentReminders.App;

// Window-local menus and keys. Program and the tray own the application lifetime.
internal sealed class AgentRemindersApp
{
    private static readonly Dictionary<(Key, ModifierKeys), Shortcut> Keys =
        Shortcuts.All.ToDictionary(shortcut => Gesture(shortcut.Gesture));

    private readonly Store store;
    private readonly IHostActions host;
    private readonly IMainWindows windows;
    private readonly MainView view;
    private readonly FrameworkElement newReminder;

    internal Menu Menu { get; } = new Menu().Named("Agent Reminders menu");

    internal AgentRemindersApp(Store store, IHostActions host, IMainWindows windows, MainView view)
    {
        (this.store, this.host, this.windows, this.view) = (store, host, windows, view);
        newReminder = Item(new("New Reminder", ActionKind.New, Gesture: Shortcuts.For(ActionKind.New)), Run);
        var app = Header("_App");
        Add(app,
            Item(new("About Agent Reminders", ActionKind.About), Run),
            Item(new("Settings…", ActionKind.Settings, Gesture: Shortcuts.For(ActionKind.Settings)), Run),
            new Separator(), newReminder, new Separator(),
            Item(new("Exit Agent Reminders", ActionKind.Exit, Gesture: Shortcuts.For(ActionKind.Exit)), Run));
        Menu.Items.Add(app);
        Menu.Items.Add(Dynamic("_Edit", _ =>
        [
            new(store.UndoManager.UndoTitle, ActionKind.Undo, CanUndo, Gesture: Shortcuts.For(ActionKind.Undo)),
            new(store.UndoManager.RedoTitle, ActionKind.Redo, CanRedo, Gesture: Shortcuts.For(ActionKind.Redo)),
        ]));
        Menu.Items.Add(Dynamic("_Reminder", ids => Menus.Selection(store, ids)));
        var help = Header("_Help");
        Add(help, Item(new("Agent Reminders Guide", ActionKind.Guide), Run));
        if (host.HasWhatsNew) Add(help, Item(new("What's New in Agent Reminders", ActionKind.WhatsNew), Run));
        Menu.Items.Add(help);
        Menu.Color(Control.BackgroundProperty, PDColor.Hero);
        Menu.Color(Control.ForegroundProperty, PDColor.Ink);
    }

    internal void Refresh() => newReminder.IsEnabled = !store.ChangesOff;

    private bool CanUndo => !store.ChangesOff && store.UndoManager.CanUndo;
    private bool CanRedo => !store.ChangesOff && store.UndoManager.CanRedo;

    internal IReadOnlyList<MenuEntry> Selection() => Menus.Selection(store, store.Selection);

    private MenuItem Dynamic(string title, Func<string[], IReadOnlyList<MenuEntry>> entries)
    {
        var menu = Header(title);
        menu.Items.Add(new MenuItem());
        menu.SubmenuOpened += (_, e) =>
        {
            if (e.OriginalSource != menu) return;
            menu.Items.Clear();
            var shown = ShownSelection();
            foreach (var entry in entries(shown.Select(r => r.Id).ToArray())) menu.Items.Add(Item(entry, chosen => Run(chosen, shown)));
        };
        return menu;
    }

    private static MenuItem Header(string title)
    {
        var item = new MenuItem { Header = title };
        // The kit's implicit menu template is for a submenu opening to the right.
        item.SetResourceReference(Control.TemplateProperty, MenuItem.TopLevelHeaderTemplateKey);
        return item;
    }

    private static void Add(MenuItem menu, params FrameworkElement[] items)
    {
        foreach (var item in items) menu.Items.Add(item);
    }

    private static FrameworkElement Item(MenuEntry entry, Action<MenuEntry> invoke)
    {
        if (entry.Separator) return new Separator();
        var item = new MenuItem { Header = entry.Title, IsEnabled = entry.Enabled, InputGestureText = entry.Gesture ?? "", ToolTip = entry.Tip };
        if (entry.Children is { } children)
            foreach (var child in children) item.Items.Add(Item(child, invoke));
        else item.Click += (_, _) => invoke(entry);
        return item;
    }

    internal IEnumerable<PDMenuEntry?> ContextEntries()
    {
        var shown = ShownSelection();
        return Menus.Selection(store, shown.Select(r => r.Id)).Select(ContextEntry).ToArray();

        PDMenuEntry? ContextEntry(MenuEntry entry) => entry.Separator ? null : new(entry.Title,
            () => Run(entry, shown), Key: entry.Gesture ?? "", Enabled: entry.Enabled, Items: entry.Children?.Select(ContextEntry).ToArray());
    }

    internal bool Press(Key key, ModifierKeys modifiers, bool onList, bool editingText)
    {
        if (key == Key.Enter && modifiers == ModifierKeys.None && onList && !editingText && store.Selection.Count == 1)
        {
            store.Edit(store.Selection.First());
            return true;
        }

        if (!Keys.TryGetValue((key, modifiers), out var shortcut) ||
            shortcut.ListOnly && !onList || shortcut.LeaveTextEditing && editingText) return false;
        var entry = shortcut.Action switch
        {
            ActionKind.New => new MenuEntry("New Reminder", ActionKind.New, !store.ChangesOff),
            ActionKind.Settings or ActionKind.Exit or ActionKind.History => new MenuEntry("", shortcut.Action),
            ActionKind.Undo => new MenuEntry("", ActionKind.Undo, CanUndo),
            ActionKind.Redo => new MenuEntry("", ActionKind.Redo, CanRedo),
            _ => Selection().FirstOrDefault(x => x.Kind == shortcut.Action),
        };
        if (entry?.Enabled != true) return false;
        Run(entry);
        return true;
    }

    private static (Key, ModifierKeys) Gesture(string text)
    {
        var keys = text.Split('+');
        var key = keys[^1] switch { "," => Key.OemComma, "Enter" => Key.Enter, var word => Enum.Parse<Key>(word) };
        return (key, (keys.Contains("Ctrl") ? ModifierKeys.Control : ModifierKeys.None) |
            (keys.Contains("Shift") ? ModifierKeys.Shift : ModifierKeys.None));
    }

    private Reminder[] ShownSelection() => store.Selection.Select(store.Reminder).OfType<Reminder>().ToArray();

    internal void Run(MenuEntry entry) => Run(entry, ShownSelection());

    private void Run(MenuEntry entry, Reminder[] shown)
    {
        if (!entry.Enabled) return;
        var ids = shown.Select(r => r.Id).ToArray();
        var id = entry.ReminderID;
        switch (entry.Kind)
        {
            case ActionKind.New: if (!store.ChangesOff) store.Edit(); break;
            case ActionKind.Settings: windows.ShowSettings(); break;
            case ActionKind.History: view.ShowHistory(); break;
            case ActionKind.SetUpAgents: windows.ShowSettings(SettingsPage.Agents); break;
            case ActionKind.About: host.ShowAbout(); break;
            case ActionKind.Guide: host.ShowGuide(); break;
            case ActionKind.WhatsNew: host.ShowWhatsNew(); break;
            case ActionKind.Exit: host.Quit(); break;
            case ActionKind.Undo: if (CanUndo) store.Undo(); break;
            case ActionKind.Redo: if (CanRedo) store.Redo(); break;
            case ActionKind.Edit: if (id is not null) store.Edit(id); break;
            case ActionKind.Run: if (shown.FirstOrDefault(r => r.Id == id) is { } r) _ = RunNow(r); break;
            case ActionKind.Done: store.Close(ids, ReminderStatus.Done, shown: shown); break;
            case ActionKind.Dismiss: store.Close(ids, ReminderStatus.Dismissed, shown: shown); break;
            case ActionKind.Reopen: store.ReopenShown(shown); break;
            case ActionKind.Snooze: if (entry.Option is { } option) store.SnoozeShown(shown, option); break;
            case ActionKind.Delete: store.Delete(ids); break;
            case ActionKind.CopyID: _ = store.CopyIDs(ids); break;
            case ActionKind.CopyForAgent: if (id is not null) _ = store.CopyForAgent(id); break;
        }
    }

    private async Task RunNow(Reminder shown)
    {
        var id = shown.Id;
        var due = shown.State(store.Now) == ReminderState.Due;
        var task = store.Run(id, shown: shown);
        var error = task is null ? store.Failures.GetValueOrDefault(id)?.Message ?? store.ChangeRefusal : await task;
        if (!due && error is not null && Window.GetWindow(view) is { IsVisible: true } owner)
            PDWindow.Tell(owner, "Run Now Failed", error);
    }

    internal static bool IsTextInput(DependencyObject? element) => element is TextBoxBase or PasswordBox;
}
