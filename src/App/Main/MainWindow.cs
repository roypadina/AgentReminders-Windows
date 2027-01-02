using System.Windows;
using System.Windows.Threading;
using PadinaDesign;

namespace AgentReminders.App;

internal sealed class MainWindows(Store store, IHostActions host) : IMainWindows
{
    private MainWindow? main;
    private PDWindow? settings;
    private SettingsViews? settingsView;
    private PDWindow? editor;
    private EditorRequest? pending;
    private bool closing, queued;

    public bool HasUnsavedEditor => editor?.Content is ReminderEditor { HasUnsavedChanges: true };

    public void ShowMain(string? select = null)
    {
        if (closing) return;
        if (editor is { IsVisible: true })
        {
            if (select is not null) main?.View.Reveal(select);
            editor.Activate();
            return;
        }

        if (main is null)
        {
            main = new MainWindow(store, host, this);
            main.Closed += (_, _) =>
            {
                store.Changed -= LookForEditor;
                main = null;
            };
            store.Changed += LookForEditor;
        }
        main.Bring();
        main.Placement.EnsureVisible();
        main.Activate();
        if (select is not null) main.View.Reveal(select);
        LookForEditor();
    }

    public void ShowHistory()
    {
        ShowMain();
        main?.View.ShowHistory();
    }

    private void LookForEditor()
    {
        if (store.Editing is { } request && editor is null) QueueEditor(request);
    }

    public void ShowEditor(EditorRequest request)
    {
        if (closing) return;
        ShowMain();
        if (editor is null) QueueEditor(request);
    }

    private void QueueEditor(EditorRequest request)
    {
        pending = request;
        if (queued || closing || main is null) return;
        queued = true;
        main.Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
        {
            queued = false;
            var next = pending;
            pending = null;
            if (next is null || main is null || editor is not null || closing) return;
            if (next.ReminderID is { } id && store.Reminder(id) is null)
            {
                EndEdit(next);
                return;
            }

            EditorRequest? duplicate = null;
            PDWindow? window = null;
            var view = new ReminderEditor(store, next, replacement =>
            {
                if (window is null || editor != window || !window.IsVisible) return;
                duplicate = replacement;
                window.Close();
            });
            window = new PDWindow(view.Heading, view, 665, 690)
            {
                Owner = main, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            editor = window;
            try { window.ShowDialog(); }
            finally
            {
                EndEdit(next);
                editor = null;
            }
            if (duplicate is not null && !closing) ShowEditor(duplicate);
            else LookForEditor();
        });
    }

    private void EndEdit(EditorRequest request)
    {
        if (store.Editing?.ID == request.ID) store.EndEdit();
    }

    public void ShowSettings(SettingsPage page = SettingsPage.General)
    {
        if (closing) return;
        if (settings is null)
        {
            settingsView = new SettingsViews(store, host, page);
            settings = new PDWindow("Agent Reminders Settings", settingsView.Root, 810, 670);
            settings.Activated += (_, _) => settingsView?.RefreshActivation();
            settings.Closed += (_, _) => (settings, settingsView) = (null, null);
        }
        var title = SettingsPages.Title(page);
        if (settingsView is { } view && view.Root.Open != title) view.Root.Go(title);
        settings.Bring();
        settings.Activate();
    }

    public void CloseAll()
    {
        closing = true;
        pending = null;
        if (store.Editing is not null) store.EndEdit();
        editor?.Close();
        settings?.Close();
        main?.Close();
    }
}

internal sealed class MainWindow : PDWindow
{
    internal MainView View { get; }
    internal MainPlacement Placement { get; }

    internal MainWindow(Store store, IHostActions host, IMainWindows windows)
        : this(store, new MainView(store, host, windows)) { }

    private MainWindow(Store store, MainView view) : base(AppLook.Name, view, 780, 520)
    {
        View = view;
        MinWidth = Math.Min(640, Width);
        MinHeight = Math.Min(400, Height);
        Placement = new(this, store.AppMode == Store.Mode.App ? store.Prefs : null);
        Closing += (_, _) => Placement.Save();
    }
}
