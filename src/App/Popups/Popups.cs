using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using PadinaDesign;

namespace AgentReminders.App;

/// <summary>Hosts AppModel's current snapshot in the kit's no-activate notification window.</summary>
internal sealed class Popups : IPopups
{
    private Store? store;
    private PopupView wanted = PopupView.Empty;
    private PDPopup? popup;
    private AlertPanel? panel;
    private DispatcherOperation? draw;
    private DispatcherTimer? retry;
    private ContextMenu? menu;
    private Guid? menuItem;
    private string? announcement;
    private bool chime, preview, pointer, closing;
    private Guid? pinned;

    public void Attach(Store store) => this.store = store;

    public void Show(PopupView view)
    {
        wanted = view;
        QueueDraw();
    }

    // End and Show can come in one model transaction. A mark can even reuse the ended
    // reminder's Guid. Draw the final snapshot once, keeping the same native window.
    public void End(Guid id, EndedBy who, Why why)
    {
        if (menuItem == id) QueueDraw();
    }

    public void Sound() => chime = true;

    public void Announce(string text) => announcement = text;

    private void QueueDraw()
    {
        if (closing || draw is not null) return;
        draw = Application.Current.Dispatcher.InvokeAsync(Draw, DispatcherPriority.Background);
    }

    private void Draw()
    {
        draw = null;
        var view = wanted;
        if (view.Item is not { } item || view.Content is null)
        {
            retry?.Stop();
            chime = false;
            announcement = null;
            CloseWindow();
            return;
        }

        var sample = item.Kind == NoticeKind.Preview;
        if (!sample && !WindowsWelcomesNotifications())
        {
            // This includes the shell's quiet period. Retain the model snapshot and retry;
            // explicit previews can still use the kit's preview path.
            CloseWindow();
            if (retry is null)
            {
                retry = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
                retry.Tick += (_, _) => QueueDraw();
            }
            retry.Start();
            return;
        }

        retry?.Stop();
        if (panel is not null && sample != preview) CloseWindow();
        if (wanted != view) return;  // Releasing a hold can produce a newer snapshot.
        var fresh = panel is null;
        if (fresh)
        {
            var face = new AlertPanel(Press, ToggleRow, Pin, OpenMenu);
            face.Fit(PopupPlacement.InitialRoom());
            panel = face;
            preview = sample;
            face.Loaded += (_, _) =>
            {
                if (panel != face) return;
                PopupPlacement.Attach(face, face.Fit);
                Delivered();
            };
            face.IsVisibleChanged += (_, _) =>
            {
                if (panel != face) return;
                if (face.IsVisible) Delivered();
                else
                {
                    CloseMenu();
                    Hover(false);
                }
            };
        }

        var current = panel!;
        if (current.View.Item?.ID != item.ID || current.View.Item.Kind != item.Kind || current.View.Style != view.Style)
            pinned = null;
        if (menu is not null)
        {
            if (!MenuStillApplies(current.View, view)) CloseMenu();
            else if (current.View.Expanded && !view.Expanded) return; // Keep the menu's anchor until the menu closes.
        }
        if (wanted != view) return;
        current.Show(view, pointer || menu is not null, pinned == item.ID);
        if (fresh)
        {
            var window = new PDPopupContent(new PDSign(PDRole.News, PDGlyph.Bell, 24), "")
            {
                Look = PDPopupLook.Own,
                Place = PDPopupPlace.Top,
                Body = current,
                Opened = open => { if (panel == current) Hover(open); },
            };
            popup = sample ? PDPopup.Preview(window, 0) : PDPopup.Show(window);
        }
        Delivered();
    }

    private void Delivered()
    {
        // Show can queue the popup. Only the actual kit window can confirm delivery.
        if (panel is not { IsVisible: true, IsLoaded: true } face || preview ||
            Window.GetWindow(face) is not { IsVisible: true } window) return;
        var view = face.View;
        if (wanted != view || !WindowsWelcomesNotifications())
        {
            QueueDraw();
            return;
        }

        if (view.Item is not { } item) return;
        store?.Panels.Shown(view.Rows.Select(row => row.Item.ID).Prepend(item.ID));
        if (wanted != view) return;
        if (chime)
        {
            chime = false;
            if (item.Kind == NoticeKind.Reminder || view.Rows.Any(r => r.Item.Kind == NoticeKind.Reminder))
                global::AgentReminders.App.Sound.Notification();
        }
        if (announcement is not { } text) return;
        announcement = null;
        UIElementAutomationPeer.CreatePeerForElement(window)?.RaiseNotificationEvent(
            AutomationNotificationKind.Other, AutomationNotificationProcessing.MostRecent, text, AppLook.Name);
    }

    private static bool WindowsWelcomesNotifications()
    {
        // Match the kit's exclusions and also hold during the shell's quiet period.
        const int Away = 1, Busy = 2, FullScreen = 3, Presentation = 4, QuietTime = 6, App = 7;
        return SHQueryUserNotificationState(out var state) < 0 ||
            state is not (Away or Busy or FullScreen or Presentation or QuietTime or App);
    }

    private void Hover(bool inside)
    {
        if (pointer == inside) return;
        pointer = inside;
        Hold();
    }

    private void Hold()
    {
        if (closing) return;
        store?.Panels.Hold(pointer, menu is not null, isDragging: false);
        QueueDraw();  // The group can compact even when the model's snapshot stays the same.
    }

    private void Pin(Guid id)
    {
        if (store?.Panels.View.Item?.ID != id || store.Panels.View.Style != PopupStyle.Capsule) return;
        pinned = pinned == id ? null : id;
        store.Panels.Pin();
    }

    private void ToggleRow(Guid id) => store?.Panels.ToggleRow(id);

    private async void Press(AlertItem item, ActionButton button)
    {
        if (store is not { } model || Find(model.Panels.View, item.ID) is not { } current ||
            !SameNotice(item, current.Item) || !Has(current.Card, button)) return;
        await model.Panels.Invoke(current.Item, button);
    }

    private void OpenMenu(AlertItem item, ActionButton button, FrameworkElement anchor)
    {
        if (menu is not null || !button.Enabled || button.Menu is not { } entries || store is not { } model ||
            Find(model.Panels.View, item.ID) is not { } current || !SameNotice(item, current.Item) || !Has(current.Card, button)) return;
        AgentReminders.MenuEntry? chosen = null;
        var context = PopupStyles.Menu(entries, entry => chosen = entry);
        context.PlacementTarget = anchor;
        context.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        (menu, menuItem) = (context, item.ID);
        // The menu can hide before WPF dispatches the MenuItem's Click.
        context.Closed += (_, _) => context.Dispatcher.InvokeAsync(FinishMenu, DispatcherPriority.Background);
        Hold();
        context.IsOpen = true;

        async void FinishMenu()
        {
            if (menu != context) return;
            (menu, menuItem) = (null, null);
            Hold();
            if (chosen is not { Enabled: true } entry || Find(model.Panels.View, item.ID) is not { } next ||
                !SameNotice(item, next.Item) || !Has(next.Card, button)) return;

            if (entry.Kind == ActionKind.Edit && next.Item.Reminder is { } r) model.Edit(r.Id);
            else await model.Panels.Invoke(next.Item, new(entry.Title, entry.Kind), entry.Option);
        }
    }

    private bool MenuStillApplies(PopupView before, PopupView after) =>
        menuItem is { } id && before.Item?.ID == after.Item?.ID && before.Style == after.Style &&
        Find(before, id) == Find(after, id);

    private static bool SameNotice(AlertItem a, AlertItem b) =>
        a.ID == b.ID && a.Kind == b.Kind && a.Reminder?.FireAt == b.Reminder?.FireAt;

    private static bool Has(CardContent card, ActionButton button) =>
        button.Enabled && (card.Close == button || card.Buttons.Contains(button));

    private static (AlertItem Item, CardContent Card)? Find(PopupView view, Guid id)
    {
        if (view.Item is { } item && item.ID == id && view.Content is { } content) return (item, content);
        return view.Rows.FirstOrDefault(r => r.Item.ID == id) is { } row ? (row.Item, row.Content) : null;
    }

    private void CloseMenu()
    {
        if (menu is not { } context) return;
        (menu, menuItem) = (null, null);
        context.IsOpen = false;
        Hold();
    }

    private void CloseWindow()
    {
        var old = popup;
        var held = pointer || menu is not null;
        (popup, panel, pointer, pinned) = (null, null, false, null);
        CloseMenu();
        old?.Close();
        if (held && !closing) Hold();
    }

    public void CloseAll()
    {
        closing = true;
        retry?.Stop();
        draw?.Abort();
        draw = null;
        CloseWindow();
        store = null;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
