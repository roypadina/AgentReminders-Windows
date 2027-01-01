using System.Diagnostics;
using System.Runtime.InteropServices;
using PadinaDesign;
using PadinaKit;

namespace AgentReminders.App;

/// <summary>Left click toggles the transient panel. Right click builds the current menu.</summary>
internal sealed class StatusItem : IDisposable
{
    private readonly Store store;
    private readonly AppHost host;
    private readonly KitParts kit;
    private readonly TrayPicture picture;
    private readonly PDTray tray;
    private readonly PDLater showAgain;
    private PDPanelWindow? panel;

    internal StatusItem(Store store, AppHost host, KitParts kit)
    {
        (this.store, this.host, this.kit) = (store, host, kit);
        var look = TrayLook.For(store);
        picture = new(look);
        tray = new(picture.Icon, Toggle, () =>
        {
            ClosePanel();
            store.Tick();
            return Menu();
        }) { Tip = look.SpokenText };
        picture.Changed += () => tray.Icon = picture.Icon;
        store.Changed += Draw;
        // At sign-in Explorer can miss the first notification-area registration.
        showAgain = new(TimeSpan.FromSeconds(30), tray.ShowAgain);
        showAgain.Start();
    }

    internal bool IsOpen => panel?.IsVisible == true;

    private void Toggle()
    {
        if (panel is not null) { ClosePanel(); return; }
        store.Tick();
        kit.MakeWay();
        var content = new StatusPanel(store, Invoke, Menu);
        var window = panel = new PDPanelWindow(StatusPanel.PanelWidth, StatusPanel.PanelHeight) { Fits = true, Content = content };
        var opened = Stopwatch.GetTimestamp();
        window.Closed += (_, _) =>
        {
            panel = null;
            tray.PanelClosed = DateTime.UtcNow;
            kit.PanelClosed(Stopwatch.GetElapsedTime(opened));
        };
        window.ShowAtTray();
        content.FocusList();
    }

    internal void ClosePanel() => panel?.Close();

    private void Draw()
    {
        var look = TrayLook.For(store);
        picture.Show(look);
        tray.Tip = look.SpokenText;
    }

    private IReadOnlyList<PDMenuEntry?> Menu()
    {
        var shift = GetKeyState(0x10) < 0;
        var guide = kit.Guide.MenuEntries();
        var cards = kit.Cards.Entries();
        var updater = UpdateMenu.Entry(kit.Updater);
        var updateStatus = kit.Updater.State.Status;
        var feedback = cards.FirstOrDefault()?.Title.StartsWith("Feedback for ", StringComparison.Ordinal) == true;
        var support = cards.Count > 0 && !feedback;
        var entries = Menus.Tray(store, new(GuideNews: guide.Count > 1, NewsUnread: guide.Last().Key == "New",
            UpdateVersion: kit.Updater.State.Version, UpdateBusy: !updater.Enabled ||
                updateStatus is UpdateStatus.Checking or UpdateStatus.Downloading or UpdateStatus.Installing,
            FeedbackVisible: feedback, SupportVisible: support));

        var rendered = new List<PDMenuEntry?>();
        foreach (var entry in entries)
        {
            if (entry.Alternate && !shift || shift && entry.Kind == ActionKind.Guide ||
                entry.Kind == ActionKind.WhatsNew && entry.Alternate && GuidePages.News.Count == 0) continue;
            if (shift && entry.Kind == ActionKind.Report)
            {
                rendered.Add(new("Show Feedback Prompt Now", () => { ClosePanel(); kit.PreviewFeedback(); }));
                continue;
            }
            if (entry.Children is { } choices && (feedback && choices[0].Kind == ActionKind.Report || support && choices[0].Kind == ActionKind.Support))
            {
                rendered.Add(new(entry.Title, Items: choices.Select((choice, i) =>
                    Render(choice, _ => cards[i + 1].Run?.Invoke())).ToArray()));
                continue;
            }
            rendered.Add(Render(entry, Invoke));
        }
        return rendered;
    }

    internal static PDMenuEntry? Render(MenuEntry entry, Action<MenuEntry> invoke) => entry.Separator ? null :
        new(entry.Title, entry.Children is null && entry.Kind != ActionKind.None ? () => invoke(entry) : null,
            entry.Gesture ?? (entry.Symbol == "New" ? "New" : ""), entry.Symbol is { } glyph and not "New" ? AppLook.Glyph(glyph) : null,
            Enabled: entry.Enabled, Items: entry.Children?.Select(child => Render(child, invoke)).ToArray());

    private async Task Copy(string id)
    {
        if (!await store.CopyForAgent(id)) store.Panels.ShowNote("Couldn’t Copy", Store.ClipboardBusy);
    }

    private void Invoke(MenuEntry entry)
    {
        if (!entry.Enabled) return;
        if (entry.ReminderID is { } id)
        {
            if (store.Reminder(id) is null) return;
            switch (entry.Kind)
            {
                case ActionKind.Run: case ActionKind.StartNewSession:
                    _ = store.Run(id, entry.Kind == ActionKind.StartNewSession);
                    break;
                case ActionKind.Done: store.Close([id], ReminderStatus.Done, offerUndo: true); break;
                case ActionKind.Dismiss: store.Close([id], ReminderStatus.Dismissed, offerUndo: true); break;
                case ActionKind.Snooze: store.Snooze([id], entry.Option ?? store.DefaultSnooze); break;
                case ActionKind.CopyForAgent: _ = Copy(id); break;
                case ActionKind.Details: store.Reveal(id); break;
                case ActionKind.Edit: store.Edit(id); break;
            }
            return;
        }

        switch (entry.Kind)
        {
            case ActionKind.New: store.Edit(); break;
            case ActionKind.OpenMain: host.OpenMain(); break;
            case ActionKind.Pause when entry.Option is { } option: store.Pause(option.Date(store.CurrentTime, store.Calendar)); break;
            case ActionKind.ResumeAlerts: store.Pause(null); break;
            case ActionKind.Guide: host.ShowGuide(); break;
            case ActionKind.WhatsNew when entry.Alternate: host.BeforeWindow(); kit.Guide.ShowAllNews(); break;
            case ActionKind.WhatsNew: host.ShowWhatsNew(); break;
            case ActionKind.Settings: host.ShowSettings(); break;
            case ActionKind.Update: host.CheckForUpdates(); break;
            case ActionKind.Report: host.ReportBug(); break;
            case ActionKind.RequestFeature: host.RequestFeature(); break;
            case ActionKind.About: host.ShowAbout(); break;
            case ActionKind.Support: host.BeforeWindow(); kit.Cards.OpenTip(); break;
            case ActionKind.Exit: host.Quit(); break;
            case ActionKind.Undo: store.Undo(); break;
        }
    }

    public void Dispose()
    {
        ClosePanel();
        showAgain.Stop();
        store.Changed -= Draw;
        tray.Dispose();
        picture.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);
}
