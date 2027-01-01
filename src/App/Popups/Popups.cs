using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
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
    private DispatcherOperation? draw, delivery;
    private DispatcherTimer? retry, leave;
    private ContextMenu? menu;
    private (AlertItem Item, ActionButton Button)? menuAction;
    private string? announcement;
    private bool preview, pointer, closing;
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
        if (menuAction?.Item.ID == id) QueueDraw();
    }

    public void Sound() => global::AgentReminders.App.Sound.Notification();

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
            announcement = null;
            CloseWindow(waitForPointer: true);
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
            var face = CreateFace();
            face.Fit(PopupPlacement.InitialRoom());
            panel = face;
            preview = sample;
            face.Loaded += (_, _) =>
            {
                if (panel != face) return;
                PopupPlacement.Attach(face, face.Fit);
                QueueDelivery();
            };
            face.IsVisibleChanged += (_, _) =>
            {
                if (panel != face) return;
                if (face.IsVisible) QueueDelivery();
                else
                {
                    CloseMenu();
                    Hover(false);
                }
            };
            face.LayoutUpdated += (_, _) => { if (panel == face && face.IsVisible) QueueDelivery(); };
        }

        var current = panel!;
        if (current.View.Item?.ID != item.ID || current.View.Item.Kind != item.Kind || current.View.Style != view.Style)
            pinned = null;
        if (menu is not null)
        {
            if (menuAction is not { } anchor || store?.Panels.CanPress(anchor.Item, anchor.Button) != true ||
                current.View.Item?.ID != item.ID || current.View.Style != view.Style) CloseMenu();
            else return; // Keep the existing anchor until the menu closes.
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
        QueueDelivery();
    }

    private void QueueDelivery()
    {
        if (closing || delivery is not null) return;
        delivery = Application.Current.Dispatcher.InvokeAsync(Delivered, DispatcherPriority.Loaded);
    }

    private void Delivered()
    {
        delivery = null;
        // Show can queue the popup. Only the actual kit window can confirm delivery.
        if (panel is not { IsVisible: true, IsLoaded: true } face || preview ||
            Window.GetWindow(face) is not { IsVisible: true } window) return;
        var view = face.View;
        if (wanted != view || !WindowsWelcomesNotifications()) return;

        if (view.Item is not { } item || face.ActualWidth <= 0 || face.ActualHeight <= 0) return;
        if (item.Kind == NoticeKind.Block)
        {
            var drawn = face.DrawnRows().Select(row => row.Item.ID).ToHashSet();
            var counted = view.Rows.Where(row => !drawn.Contains(row.Item.ID)).Select(row => row.Item.ID);
            store?.Panels.Shown(face.VisibleRows().Select(row => row.Item.ID), counted);
        }
        else store?.Panels.Shown([item.ID]);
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

    internal AlertPanel CreateFace() => new((item, button) => Press(item, button), ToggleRow, Pin, OpenMenu);

    private void Pin(AlertItem item)
    {
        if (store?.Panels.View is { Item: { } current, Style: PopupStyle.Capsule } &&
            NotificationPanels.SameFire(item, current))
        {
            pinned = pinned == item.ID ? null : item.ID;
            store.Panels.Pin();
        }
        QueueDraw();
    }

    private void ToggleRow(AlertItem item)
    {
        if (store?.Panels.View.Rows.Any(row => NotificationPanels.SameFire(item, row.Item)) == true)
            store.Panels.ToggleRow(item.ID);
        QueueDraw();
    }

    private async void Press(AlertItem item, ActionButton button, AgentReminders.MenuEntry? choice = null)
    {
        if (store is { } model) await model.Panels.Invoke(item, button, choice);
        QueueDraw();
    }

    internal PDMenuEntry? TrayMenu()
    {
        if (panel is not { IsLoaded: true, IsVisible: true } face || Window.GetWindow(face)?.IsVisible != true ||
            face.View is not { Item: { } item, Content: { } card }) return null;
        var actions = MenuButtons(item, card).ToList();
        if (face.View.Style == PopupStyle.Capsule && item.Kind is not (NoticeKind.Block or NoticeKind.Mark))
            actions.Add(new(pinned == item.ID ? "Unpin" : "Keep open", () => Pin(item)));
        actions.AddRange(face.DrawnRows().Select(row => new PDMenuEntry(
            string.IsNullOrEmpty(row.Content.Title) ? row.Content.State : row.Content.Title,
            Items: [new(row.Expanded ? "Hide details" : "Show details", () => ToggleRow(row.Item)), .. MenuButtons(row.Item, row.Content)])));
        return new(item.Kind == NoticeKind.Preview ? "Pop-up Preview" : "Current Pop-up", Items: actions);
    }

    private IEnumerable<PDMenuEntry?> MenuButtons(AlertItem item, CardContent card)
    {
        foreach (var button in card.Buttons.Concat(card.Close is { } close ? [close] : Array.Empty<ActionButton>()))
        {
            yield return new(button.Label, button.Menu is null ? () => Press(item, button) : null,
                Enabled: button.Enabled && !button.Busy,
                Items: button.Menu?.Select(entry => StatusItem.Render(entry, choice => Press(item, button, choice))).ToArray());
        }
    }

    private void OpenMenu(AlertItem item, ActionButton button, FrameworkElement anchor)
    {
        if (menu is not null || button.Menu is not { } entries || store?.Panels.CanPress(item, button) != true ||
            Window.GetWindow(anchor) is not { } window)
        {
            QueueDraw();
            return;
        }

        AgentReminders.MenuEntry? chosen = null;
        var context = PopupStyles.Menu(entries, entry => chosen = entry);
        context.PlacementTarget = anchor;
        context.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        context.StaysOpen = false;
        (menu, menuAction) = (context, (item, button));
        var handle = new WindowInteropHelper(window).Handle;
        var behind = GetForegroundWindow();

        void Away(object? sender, EventArgs e) => context.IsOpen = false;
        void Finish()
        {
            window.Deactivated -= Away;
            (menu, menuAction) = (null, null);
            if (behind != 0 && behind != handle && GetForegroundWindow() == handle) SetForegroundWindow(behind);
            Hold();
            // WPF can close the menu before it dispatches the chosen item's Click.
            context.Dispatcher.InvokeAsync(() =>
            {
                if (chosen is { } entry) Press(item, button, entry);
            }, DispatcherPriority.Background);
        }

        context.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            context.IsOpen = false;
        };
        context.Closed += (_, _) => Finish();
        context.Opened += (_, _) => context.Focus();
        SetForegroundWindow(handle);
        window.Deactivated += Away;
        Hold();
        context.IsOpen = true;
        if (!context.IsOpen && menu == context) Finish();
    }

    private void CloseMenu()
    {
        if (menu is { } context) context.IsOpen = false;
    }

    private void CloseWindow(bool waitForPointer = false)
    {
        if (!waitForPointer)
        {
            leave?.Stop();
            leave = null;
        }

        var old = popup;
        var held = pointer || menu is not null;
        if (waitForPointer && pointer && panel is { } face && Window.GetWindow(face) is { } window &&
            PopupPlacement.TrackPointer(window) is { } inside && inside())
        {
            // Long enough for the rest of a double click, short enough that a mouse left there holds nothing back.
            var until = Environment.TickCount64 + 1000;
            leave = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
            leave.Tick += (_, _) =>
            {
                if (inside() && Environment.TickCount64 < until) return;
                leave?.Stop();
                leave = null;
                Hover(false);
            };
            leave.Start();
        }
        (popup, panel, pinned) = (null, null, null);
        if (leave is null) pointer = false;
        CloseMenu();
        old?.Close();
        if (held && leave is null && !closing) Hold();
    }

    public void CloseAll()
    {
        closing = true;
        retry?.Stop();
        draw?.Abort();
        delivery?.Abort();
        draw = delivery = null;
        CloseWindow();
        store = null;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint window);

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);
}
