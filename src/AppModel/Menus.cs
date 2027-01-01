namespace AgentReminders;

internal sealed record MenuEntry(string Title, ActionKind Kind = ActionKind.None, bool Enabled = true,
    ValueList<MenuEntry>? Children = null, string? ReminderID = null, Remind.Option? Option = null, string? Gesture = null,
    bool Separator = false, string? Symbol = null, string? Tip = null, bool Alternate = false);

internal sealed record TrayMenuState(bool GuideNews = false, bool NewsUnread = false, string? UpdateVersion = null,
    bool UpdateBusy = false, bool FeedbackVisible = false, bool SupportVisible = false);

internal static class Menus
{
    private static readonly MenuEntry Divider = new("", Separator: true);

    internal static ValueList<MenuEntry> Snooze(bool enabled, bool custom, string? id = null) =>
        Remind.Snooze.Select(o => new MenuEntry(o.Title(), ActionKind.Snooze, enabled, ReminderID: id, Option: o))
            .Concat([Divider, new("Custom…", ActionKind.Edit, enabled && custom, ReminderID: id)]).ToValueList();

    internal static ValueList<MenuEntry> Reminder(Store store, Reminder r, bool primary = true)
    {
        var allowed = !store.ChangesOff;
        var waiting = !store.Launching.Contains(r.Id) && store.WaitingForTurn(r);
        var canRun = allowed && !store.Launching.Contains(r.Id) && !waiting;
        var run = r.Effective;
        var entries = new List<MenuEntry>();
        if (primary && run.Action != ReminderAction.Remind)
        {
            entries.Add(new(waiting ? "Runs after the one before it" : Look.Primary(run), ActionKind.Run, canRun, ReminderID: r.Id));
            if (store.Failures.GetValueOrDefault(r.Id)?.Error?.OffersNewSession == true)
                entries.Add(new("Start New Session", ActionKind.StartNewSession, canRun, ReminderID: r.Id));
        }
        entries.AddRange([
            new("Snooze", Enabled: allowed, Children: Snooze(allowed, true, r.Id)),
            new("Mark as Done", ActionKind.Done, allowed, ReminderID: r.Id),
            new("Dismiss", ActionKind.Dismiss, allowed, ReminderID: r.Id),
            new(Store.CopyForAgentTitle, ActionKind.CopyForAgent, store.CanCopyForAgent(r.Id), ReminderID: r.Id, Tip: Store.CopyForAgentTip),
            new("Show Details", ActionKind.Details, ReminderID: r.Id),
        ]);
        return entries.ToValueList();
    }

    internal static ValueList<MenuEntry> Selection(Store store, IEnumerable<string> ids)
    {
        var wanted = ids.ToArray();
        var selected = wanted.Select(store.Reminder).OfType<Reminder>().ToArray();
        var one = selected.Length == 1 ? selected[0] : null;
        var allowed = !store.ChangesOff;
        var waiting = one is not null && !store.Launching.Contains(one.Id) && store.WaitingForTurn(one);
        var runs = one is { Status: ReminderStatus.Scheduled } && one.Effective.Action != ReminderAction.Remind &&
            !store.Launching.Contains(one.Id) && !waiting;
        var scheduled = allowed && selected.Any(r => r.Status == ReminderStatus.Scheduled);
        var due = allowed && selected.Length != 0 && selected.All(r => r.State(store.Now) == ReminderState.Due);
        return [
            new(waiting ? "Runs after the one before it" :
                one?.State(store.Now) == ReminderState.Due && runs ? Look.Primary(one.Effective) : "Run Now",
                ActionKind.Run, allowed && runs, ReminderID: one?.Id, Gesture: Shortcuts.For(ActionKind.Run)),
            new("Snooze", Enabled: due, Children: Snooze(due, one is not null, one?.Id)),
            new("Mark as Done", ActionKind.Done, scheduled, Gesture: Shortcuts.For(ActionKind.Done)),
            new("Dismiss", ActionKind.Dismiss, scheduled, Gesture: Shortcuts.For(ActionKind.Dismiss)),
            new("Reopen", ActionKind.Reopen, allowed && selected.Any(r => r.Status != ReminderStatus.Scheduled), Gesture: Shortcuts.For(ActionKind.Reopen)),
            Divider,
            new("Edit…", ActionKind.Edit, allowed && one?.Status == ReminderStatus.Scheduled, ReminderID: one?.Id, Gesture: Shortcuts.For(ActionKind.Edit)),
            new("Copy ID", ActionKind.CopyID, allowed && selected.Length > 0),
            new(Store.CopyForAgentTitle, ActionKind.CopyForAgent, wanted.Length == 1 && one is not null && store.CanCopyForAgent(one.Id),
                ReminderID: one?.Id, Gesture: Shortcuts.For(ActionKind.CopyForAgent), Tip: Store.CopyForAgentTip),
            new("Delete", ActionKind.Delete, allowed && selected.Length > 0),
        ];
    }

    internal static ValueList<MenuEntry> Tray(Store store, TrayMenuState? state = null)
    {
        state ??= new();
        var due = store.Due.ToArray();
        var entries = new List<MenuEntry>();
        if (due.Length > 0)
        {
            entries.Add(new(due.Length == 1 ? "1 Reminder Due" : $"{due.Length} Reminders Due", Enabled: false));
            entries.AddRange(due.Take(8).Select(r => new MenuEntry(r.Title, Children: Reminder(store, r), Symbol: Look.Symbol(r))));
            if (due.Length > 8) entries.Add(new($"{due.Length - 8} More in Agent Reminders…", ActionKind.OpenMain));
            entries.Add(Divider);
        }
        entries.AddRange([
            new("New Reminder…", ActionKind.New, !store.ChangesOff),
            new("Open Agent Reminders", ActionKind.OpenMain),
            Divider,
            new("Pause Alerts", Children: [
                new("1 Hour", ActionKind.Pause, Option: Remind.Option.Hour1),
                new("Until Tomorrow 9:00", ActionKind.Pause, Option: Remind.Option.Tomorrow),
                Divider, new("Resume", ActionKind.ResumeAlerts, store.IsPaused)]),
        ]);
        if (store.IsPaused) entries.Add(new($"Paused until {Remind.Label(store.PausedUntil!.Value, store.Now, store.Calendar)}", Enabled: false));
        entries.Add(Divider);
        if (state.FeedbackVisible) entries.Add(new("Feedback for Agent Reminders", Children: [
            new("Report a Bug…", ActionKind.Report), new("Request a Feature…", ActionKind.RequestFeature),
            new("Not Now", ActionKind.Close), new("Don't Ask Again", ActionKind.Dismiss)]));
        if (state.SupportVisible) entries.Add(new("Support Agent Reminders", Children: [
            new("Tip a Coffee ☕", ActionKind.Support), new("Ask Me in 2 Weeks", ActionKind.Snooze), new("Nope, Don't Ask Again", ActionKind.Dismiss)]));
        entries.Add(new("Agent Reminders Guide", ActionKind.Guide));
        entries.Add(new("Show All What's New Pages", ActionKind.WhatsNew, Alternate: true));
        if (state.GuideNews) entries.Add(new("What's New in Agent Reminders", ActionKind.WhatsNew, Symbol: state.NewsUnread ? "New" : null));
        entries.AddRange([
            new("Settings…", ActionKind.Settings, Gesture: Shortcuts.For(ActionKind.Settings)),
            new(state.UpdateVersion is { } version ? $"Install Update {version}…" : "Check for Updates…", ActionKind.Update, !state.UpdateBusy),
            Divider,
            new("Report a Bug…", ActionKind.Report),
            new("Request a Feature…", ActionKind.RequestFeature),
            new("About Agent Reminders", ActionKind.About),
            new("Support on Ko-fi ☕", ActionKind.Support),
            Divider,
            new("Exit Agent Reminders", ActionKind.Exit, Gesture: Shortcuts.For(ActionKind.Exit)),
        ]);
        return entries.ToValueList();
    }
}
