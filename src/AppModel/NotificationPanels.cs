using PadinaKit;

namespace AgentReminders;

internal enum NoticeKind { Reminder, Ran, Mark, Note, Preview, Block }

internal sealed record AlertItem(Guid ID, NoticeKind Kind, Reminder? Reminder = null, PopupCase? Preview = null,
    string? Title = null, string? Text = null, string? File = null, Reminder.AgentMark? Mark = null)
{
    internal static AlertItem Due(Reminder r) => new(ReminderNotices.Id(r), NoticeKind.Reminder, r);
}

internal sealed record PopupRow(AlertItem Item, CardContent Content, bool Urgent, bool Expanded);
internal sealed record PopupView(AlertItem? Item, PopupStyle Style, bool Expanded, CardContent? Content, ValueList<PopupRow> Rows)
{
    internal static readonly PopupView Empty = new(null, PopupStyle.Hairline, false, null, []);
}

internal sealed class NotificationPanels(Store store, INotifications output)
{
    // Keep lifetimes out of PopupView so acknowledging delivery never rebuilds a row under the pointer.
    private sealed record MarkNotice(AlertItem Item, DateTimeOffset FreshUntil)
    {
        internal DateTimeOffset? ShownAt { get; set; }
    }

    private readonly List<AlertItem> ran = [];
    private readonly HashSet<(NoticeKind Kind, Guid Id, string At)> presented = [];
    private readonly HashSet<Guid> visibleHistory = [];
    private readonly Dictionary<(Guid Id, string At), string> heldNotices = [];
    private readonly Dictionary<(NoticeKind Kind, Guid Id, string At), string> windowsHolding = [];
    private readonly List<MarkNotice> marks = [];
    private readonly Dictionary<string, DateTimeOffset> sounded = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> collapsed = [];
    private readonly HashSet<Guid> waitingSounds = [];
    private readonly Dictionary<Guid, string> waitingAnnouncements = [];
    private List<AlertItem> items = [];
    private AlertItem? note, preview;
    private Guid? expanded;
    private DateTimeOffset? lastSound;
    private bool pointer, menu, dragging, waitingForLeave;
    private PopupState state = new(PopupStyle.Hairline);
    internal PopupView View { get; private set; } = PopupView.Empty;
    internal bool IsEmpty => View.Item is null;
    internal bool HasItems => items.Count != 0;
    private bool Held => pointer || menu || dragging;

    internal DateTimeOffset? NextChange => marks.Where(m => m.ShownAt is null || !Held)
        .Select(m => (DateTimeOffset?)(m.ShownAt?.Plus(PopupPrefs.MarkSeconds) ?? m.FreshUntil))
        .Concat(items.Where(i => i.Kind == NoticeKind.Reminder && i.Reminder is { SnoozedUntil: null })
            .Select(i => i.Reminder?.FireAt.Plus(PopupStyles.UnhandledAfter)))
        .Where(x => x > store.Now).Min();

    internal void Announce(string text) => output.Announce(text);

    internal void Sync()
    {
        foreach (var item in ran.Where(i => store.Reminder(i.Reminder!.Id) is not { SeenAt: null, AgentDoneAt: null }).ToArray())
            Remove(item, EndedBy.App, Why.Resolved);
        foreach (var mark in marks.ToArray())
        {
            if (store.Reminder(mark.Item.Reminder!.Id) is null) Remove(mark.Item, EndedBy.Elsewhere, Why.Resolved);
            else if (mark.ShownAt is { } shown ? PopupPrefs.MarkExpired(shown, store.Now, Held) : mark.FreshUntil <= store.Now)
                Remove(mark.Item, EndedBy.App, Why.TimedOut);
        }
        RecordHeldNotices();
        var due = store.IsPaused ? [] : store.PanelDue.Where(r => !marks.Any(m => m.Item.ID == ReminderNotices.Id(r))).Select(AlertItem.Due).ToList();
        var fresh = due.Where(d => !items.Any(i => SameFire(i, d))).ToArray();
        foreach (var item in items.Where(i => i.Kind == NoticeKind.Reminder && !due.Any(d => SameFire(i, d))).ToArray())
            Remove(item, EndedBy.App, Why.Replaced);
        items = [.. due, .. ran, .. marks.Select(m => m.Item)];
        if (note is not null) items.Add(note);
        if (fresh.Length != 0)
        {
            EndPreview(Why.Replaced);
            foreach (var d in fresh)
            {
                Chime(d);
                waitingAnnouncements[d.ID] = $"Reminder due: {d.Reminder!.Title}";
            }
        }
        var known = store.Reminders.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in sounded.Keys.Where(id => !known.Contains(id)).ToArray()) sounded.Remove(id);
        Apply();
    }

    internal static bool SameFire(AlertItem a, AlertItem b) =>
        a.Kind == b.Kind && a.ID == b.ID && a.Reminder?.DueAt == b.Reminder?.DueAt &&
        a.Reminder?.FireAt == b.Reminder?.FireAt;

    private void Chime(AlertItem item)
    {
        var r = item.Reminder!;
        if (sounded.TryGetValue(r.Id, out var fire) && fire == r.FireAt) return;
        sounded[r.Id] = r.FireAt;
        if (store.PlaySound) waitingSounds.Add(item.ID);
    }

    internal void ShowRan(Reminder r, Reminder notice)
    {
        EndPreview(Why.Replaced);
        var id = ReminderNotices.Id(notice);
        foreach (var item in ran.Where(i => i.Reminder?.Id == r.Id).ToArray()) Remove(item, EndedBy.App, Why.Replaced);
        ran.Add(new(id, NoticeKind.Ran, r));
        if (ran.Count > 3) Remove(ran[0], EndedBy.App, Why.Replaced);
        waitingAnnouncements[id] = $"Ran automatically: {r.Title}";
    }

    internal void ShowMark(Reminder r, Reminder.AgentMark mark)
    {
        var existing = items.FirstOrDefault(i => i.Reminder?.Id == r.Id && i.Kind is NoticeKind.Reminder or NoticeKind.Ran);
        if (existing is null && (store.IsPaused || !store.PopupPrefs.Shows(PopupPrefs.Kind.Marks, r))) return;
        EndPreview(Why.Replaced);
        if (existing is not null) Remove(existing, EndedBy.Agent,
            mark == Reminder.AgentMark.Dismissed ? Why.Dismissed : Why.Resolved);
        foreach (var old in marks.Where(m => m.Item.Reminder?.Id == r.Id).ToArray()) Remove(old.Item, EndedBy.Agent, Why.Replaced);
        var markedAt = mark switch
        {
            Reminder.AgentMark.Seen => r.SeenAt,
            Reminder.AgentMark.Done => r.AgentDoneAt,
            _ => r.ClosedAt,
        };
        marks.Add(new(new(existing?.ID ?? ReminderNotices.Id(r), NoticeKind.Mark, r, Mark: mark),
            (markedAt ?? store.Now).Plus(Reminder.AgentMarkFreshSeconds)));
    }

    /// <summary>Starts a mark's lifetime only when its notification is visible, alone or in a group.</summary>
    internal void Shown(IEnumerable<Guid> ids, IEnumerable<Guid>? counted = null)
    {
        var visible = ids.ToHashSet();
        var now = store.CurrentTime;
        // Rate-limit what actually plays. Sounds for notices delivered together coalesce.
        var audible = counted is null ? visible : visible.Concat(counted).ToHashSet();
        RecordShowing(audible, now);
        if (waitingSounds.Count == 0 && waitingAnnouncements.Count == 0 && marks.All(mark => mark.ShownAt is not null)) return;
        if (waitingSounds.RemoveWhere(audible.Contains) != 0 && store.PlaySound &&
            (lastSound is null || now.Since(lastSound.Value) >= 5))
        {
            lastSound = now;
            output.Sound();
        }
        var due = items.Where(item => item.Kind == NoticeKind.Reminder && visible.Contains(item.ID) &&
            waitingAnnouncements.ContainsKey(item.ID)).ToArray();
        if (due.Length > 1)
        {
            foreach (var item in due) waitingAnnouncements.Remove(item.ID);
            Announce($"{due.Length} reminders due");
        }
        foreach (var id in visible)
            if (waitingAnnouncements.Remove(id, out var text)) Announce(text);
        var delivered = marks.Where(m => m.ShownAt is null && visible.Contains(m.Item.ID)).ToArray();
        if (delivered.Length == 0) return;

        foreach (var mark in delivered)
        {
            if (now >= mark.FreshUntil) continue; // The store timer may be due in the same dispatcher turn.
            mark.ShownAt = now;
            Announce($"{NotificationContent.MarkWord(mark.Item.Mark!.Value)}: {mark.Item.Reminder!.Title}");
        }
        store.RefreshPresentation();
        if (store.AppMode == Store.Mode.Fixture) Sync();
    }

    private void RecordHeldNotices()
    {
        var due = store.Due.ToArray();
        var active = due.Select(ReminderNotices.Fire).ToHashSet();
        foreach (var fire in heldNotices.Keys.Where(key => !active.Contains(key)).ToArray()) heldNotices.Remove(fire);
        var panel = store.PanelDue.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var r in due)
        {
            if (store.RunningAutomatically(r.Id) || r.SeenThisFire && !store.Failures.ContainsKey(r.Id)) continue;
            var code = panel.Contains(r.Id) ? store.IsPaused ? "paused" : null : "off";
            if (code is not null) RecordHeld(r, code);
        }
    }

    private void RecordHeld(Reminder r, string code)
    {
        var fire = ReminderNotices.Fire(r);
        if (heldNotices.GetValueOrDefault(fire) == code) return;
        heldNotices[fire] = code;
        store.HoldNotice(r, code);
    }

    private static (NoticeKind Kind, Guid Id, string At) Presentation(AlertItem item) =>
        (item.Kind, item.ID, ReminderNotices.Seconds(item.Reminder!.FireAt));

    internal bool IsShowing(Reminder r) => visibleHistory.Contains(ReminderNotices.Id(r)) &&
        presented.Contains((NoticeKind.Reminder, ReminderNotices.Id(r), ReminderNotices.Seconds(r.FireAt)));

    internal void HiddenForHistory() => visibleHistory.Clear();

    internal void HeldByWindows(PopupView view, string code)
    {
        HiddenForHistory();
        foreach (var item in view.Rows.Select(row => row.Item).Append(view.Item).OfType<AlertItem>())
        {
            if (item.Kind is not (NoticeKind.Reminder or NoticeKind.Ran) || item.Reminder is not { } r) continue;
            var key = Presentation(item);
            if (presented.Contains(key)) windowsHolding[key] = code;
            else if (item.Kind == NoticeKind.Reminder) RecordHeld(r, code);
        }
    }

    private void RecordShowing(HashSet<Guid> ids, DateTimeOffset at)
    {
        visibleHistory.Clear();
        foreach (var item in items)
        {
            if (!ids.Contains(item.ID) || item.Kind is not (NoticeKind.Reminder or NoticeKind.Ran) ||
                item.Reminder is not { } r) continue;
            visibleHistory.Add(item.ID);
            var key = Presentation(item);
            heldNotices.Remove(ReminderNotices.Fire(r));
            var returned = windowsHolding.Remove(key);
            if (!presented.Add(key) && !returned) continue;
            if (item.Kind == NoticeKind.Ran)
                store.Notice(item.ID, new(at, returned ? NoticeWhat.ShownAgain : NoticeWhat.Shown, NoticeWho.App, "ran"));
            else if (store.Failures.ContainsKey(r.Id))
                store.Notice(r, NoticeWhat.Shown, NoticeWho.App, "failed", begin: true);
            else
                store.PresentNotice(r, r.SnoozedUntil is not null ? "returned" : r.AppliedRule is not null || r.IsOverdue(at) ? "late" : "due");
        }
    }

    internal Guid ShowNote(string title, string text, string? file = null)
    {
        // News about a run never covers a problem with the file.
        if (note?.File == "reminders.json" && file is not ("reminders.json" or "settings.json")) return Guid.Empty;
        EndPreview(Why.Replaced);
        if (note is not null) Remove(note, EndedBy.App, Why.Replaced);
        note = new(Guid.NewGuid(), NoticeKind.Note, Title: title, Text: text, File: file);
        var id = note.ID;
        Announce($"{title}. {text}");
        Sync();
        return id;
    }

    internal void ClearNote(Guid? id)
    {
        if (note is { } current && current.ID == id) Remove(current, EndedBy.App, Why.Resolved);
    }

    private bool EndPreview(Why why)
    {
        if (preview is not { } sample) return false;
        Remove(sample, EndedBy.App, why);
        return true;
    }

    internal void ClosePreview()
    {
        if (EndPreview(Why.Dismissed)) Apply();
    }

    internal void ShowPreview(PopupCase @case)
    {
        EndPreview(Why.Replaced);
        preview = new(Guid.NewGuid(), NoticeKind.Preview, Preview: @case);
        Apply();
    }

    internal bool CanPress(AlertItem item, ActionButton button)
    {
        if (!button.Enabled) return false;
        if (button.Kind == ActionKind.DismissAll)
            return item.ID == View.Item?.ID && button.Members is { Count: > 0 } members &&
                members.All(shown => items.Any(next => Matches(shown, next, ActionKind.Dismiss)) &&
                    (shown.Kind != NoticeKind.Reminder || CanAct(shown.Reminder!, ActionKind.Dismiss, due: true)));

        var row = View.Rows.FirstOrDefault(r => r.Item.ID == item.ID);
        var current = View.Item?.ID == item.ID ? View.Item : row?.Item;
        var card = View.Item?.ID == item.ID ? View.Content : row?.Content;
        return current is not null && card is not null && Matches(item, current, button.Kind) &&
            (card.Close == button || card.Buttons.Contains(button)) &&
            (item.Kind != NoticeKind.Reminder || CanAct(item.Reminder!, button.Kind, due: true));
    }

    private static bool Matches(AlertItem shown, AlertItem current, ActionKind kind) =>
        SameFire(shown, current) && (shown.Kind == NoticeKind.Reminder
            ? NotificationContent.Matches(shown.Reminder!, current.Reminder, kind)
            : shown == current);

    private bool CanAct(Reminder shown, ActionKind kind, bool due)
    {
        var current = store.Reminder(shown.Id);
        var blockedWhileRunning = kind is ActionKind.Run or ActionKind.StartNewSession || due && kind == ActionKind.Dismiss;
        return NotificationContent.Matches(shown, current, kind) && (!due || current!.State(store.CurrentTime) == ReminderState.Due) &&
            (!blockedWhileRunning || !store.Launching.Contains(shown.Id) && !store.RunningAutomatically(shown.Id)) &&
            (kind != ActionKind.StartNewSession || store.Failures.GetValueOrDefault(shown.Id)?.Error?.OffersNewSession == true);
    }

    internal async Task<bool> Invoke(AlertItem item, ActionButton button, MenuEntry? choice = null)
    {
        if (!store.RefreshForNoticeAction() || !CanPress(item, button) ||
            (button.Menu is { } options ? choice is not { Enabled: true, Separator: false } || !options.Contains(choice) : choice is not null))
            return Redraw();

        var kind = choice?.Kind ?? button.Kind;
        if (item.Kind == NoticeKind.Preview) return kind == ActionKind.PreviewClose && Dismiss(item);
        if (kind == ActionKind.DismissAll) return DismissAll(button.Members!, EndedBy.You);
        if (kind is ActionKind.Close or ActionKind.Dismiss) return Dismiss(item);
        if (kind == ActionKind.OpenMain) { store.OpenMain(); return true; }
        if (item.Reminder is not { } r || !CanAct(r, kind, due: item.Kind == NoticeKind.Reminder)) return Redraw();
        return await Act(r, kind, choice?.Option, tray: false);
    }

    internal async Task<bool> InvokeTray(Reminder shown, MenuEntry entry)
    {
        if (!entry.Enabled || !store.RefreshForNoticeAction() || !CanAct(shown, entry.Kind, due: false))
            return Redraw();
        return await Act(shown, entry.Kind, entry.Option, tray: true);
    }

    private bool Redraw()
    {
        Apply();
        return false;
    }

    private async Task<bool> Act(Reminder r, ActionKind kind, Remind.Option? option, bool tray)
    {
        switch (kind)
        {
            case ActionKind.Run:
            case ActionKind.StartNewSession:
                return store.Run(r.Id, kind == ActionKind.StartNewSession, shown: r) is { } run && await run is null;
            case ActionKind.Done: return store.Close([r.Id], ReminderStatus.Done, offerUndo: tray, shown: [r]);
            case ActionKind.Dismiss: return store.Close([r.Id], ReminderStatus.Dismissed, offerUndo: tray, shown: [r]);
            case ActionKind.Snooze: return store.Snooze([r.Id], option ?? store.DefaultSnooze, shown: r);
            case ActionKind.Details: store.Reveal(r.Id); return true;
            case ActionKind.Edit: store.Edit(r.Id); return true;
            case ActionKind.CopyForAgent:
                var copied = await store.CopyForAgent(r.Id, tray ? Store.CopyFeedback.Menu : Store.CopyFeedback.Popup);
                if (!copied && tray) ShowNote("Couldn’t Copy", Store.ClipboardBusy, "");
                return copied;
            case ActionKind.Output: store.ShowOutput(r.Id); return true;
            default: return false;
        }
    }

    internal void Hold(bool onCard, bool onMenu, bool isDragging)
    {
        (pointer, menu, dragging) = (onCard, onMenu, isDragging);
        if (!Held) waitingForLeave = false;
        store.RefreshPresentation();
        if (store.AppMode == Store.Mode.Fixture) Sync();
    }

    internal void Pin()
    {
        if (View.Item is null || state.Style != PopupStyle.Capsule) return;
        state.Pinned = !state.Pinned;
        Apply();
    }

    internal void ToggleRow(Guid id)
    {
        var row = View.Rows.FirstOrDefault(r => r.Item.ID == id);
        if (row is null) return;
        var previous = expanded;
        if (row.Urgent || store.GroupRows == GroupRows.Always)
        {
            if (row.Expanded) collapsed.Add(id);
            else collapsed.Remove(id);
            if (expanded == id) expanded = null;
        }
        else expanded = expanded == id ? null : id;
        Apply(id, previous);
    }

    internal void EndReminder(Reminder r, EndedBy who, Why why, bool exactFire = false)
    {
        var id = ReminderNotices.Id(r);
        foreach (var item in items.Where(i => i.ID == id && i.Kind is NoticeKind.Reminder or NoticeKind.Ran &&
                     (!exactFire || i.Reminder is { } current && ReminderNotices.Fire(current) == ReminderNotices.Fire(r))).ToArray())
            Remove(item, who, why);
    }

    private void Remove(AlertItem item, EndedBy who, Why why)
    {
        if (item.Kind is NoticeKind.Reminder or NoticeKind.Ran)
        {
            var key = Presentation(item);
            visibleHistory.Remove(item.ID);
            var shown = presented.Remove(key);
            if (windowsHolding.Remove(key, out var code) && why is Why.Replaced or Why.TimedOut)
                store.Notice(item.ID, new(store.CurrentTime, NoticeWhat.TimedOut, NoticeWho.App, code));
            else if (shown && item.Kind == NoticeKind.Ran)
            {
                var what = why == Why.Dismissed ? NoticeWhat.Closed : why == Why.Replaced ? NoticeWhat.Replaced : NoticeWhat.Resolved;
                var actor = who == EndedBy.You ? NoticeWho.You : who == EndedBy.Agent ? NoticeWho.Agent : NoticeWho.App;
                store.Notice(item.ID, new(store.CurrentTime, what, actor, why == Why.Replaced ? "newer" : null));
            }
        }
        waitingSounds.Remove(item.ID);
        waitingAnnouncements.Remove(item.ID);
        items.Remove(item);
        ran.Remove(item);
        marks.RemoveAll(m => m.Item == item);
        if (note == item) note = null;
        if (preview == item) preview = null;
        output.End(item.ID, who, why);
    }

    internal bool Dismiss(AlertItem item, EndedBy who = EndedBy.You)
    {
        if (item.Kind == NoticeKind.Block) return item.ID == View.Item?.ID && DismissAll(who);
        var current = item.Kind == NoticeKind.Preview ? preview : items.FirstOrDefault(i => Matches(item, i, ActionKind.Dismiss));
        if (current is null || current.ID != item.ID) return Redraw();
        if (current.Kind == NoticeKind.Reminder)
            return CanAct(item.Reminder!, ActionKind.Dismiss, due: true) &&
                store.Close([item.Reminder!.Id], ReminderStatus.Dismissed, who, shown: [item.Reminder]);
        Remove(current, who, Why.Dismissed);
        Apply();
        return true;
    }

    internal bool DismissAll(EndedBy who = EndedBy.You) =>
        View.Item is { } item && View.Content?.Close is { Members: { } members } button && CanPress(item, button) &&
        DismissAll(members, who);

    private bool DismissAll(ValueList<AlertItem> members, EndedBy who)
    {
        var due = members.Where(i => i.Kind == NoticeKind.Reminder).Select(i => i.Reminder!).ToArray();
        if (due.Length != 0 && !store.Close(due.Select(r => r.Id), ReminderStatus.Dismissed, who, shown: due)) return false;
        foreach (var i in members.Where(i => i.Kind != NoticeKind.Reminder)) Dismiss(i, who);
        return true;
    }

    internal static AlertItem? Target(IReadOnlyList<AlertItem> items, AlertItem? current, bool held)
    {
        if (items.Count == 0) return null;
        if (items[0].Kind == NoticeKind.Preview) return items[0];
        if (current?.Kind == NoticeKind.Block && (held || items.Count > 1)) return current;
        if (held && current is not null && current.Kind != NoticeKind.Preview)
            return items.FirstOrDefault(i => SameFire(i, current)) ??
                items.FirstOrDefault(i => i.Kind == NoticeKind.Mark && i.ID == current.ID);
        return items.Count > 1 ? new(Guid.NewGuid(), NoticeKind.Block) : items[0];
    }

    internal static (PopupStyle Style, bool Forced) Resolve(AlertItem item, Store store, IReadOnlyDictionary<PopupCase, PopupStyle> styles)
    {
        if (item.Kind == NoticeKind.Ran) return (PopupCase.RanAutomatically.Style(styles), false);
        if (item.Preview is { } preview) return (preview.Style(styles), preview == PopupCase.Returned);
        if (item.Kind == NoticeKind.Reminder && item.Reminder is { } r)
        {
            if (store.Failures.GetValueOrDefault(r.Id)?.Automatic == true) return (PopupStyle.Hairline, true);
            var @case = PopupStyles.Of(r, store.Now);
            return (@case.Style(styles), @case == PopupCase.Returned || store.Failures.ContainsKey(r.Id) || store.LateNote(r) is not null);
        }
        return (PopupStyle.Hairline, item.Kind == NoticeKind.Note);
    }

    private void Apply(Guid? toggled = null, Guid? previouslyExpanded = null)
    {
        var old = View.Item;
        var shown = preview is null ? items : [preview];
        var target = waitingForLeave && preview is null ? null : Target(shown, old, Held);
        if (target is null && Held && old is { Kind: not NoticeKind.Preview }) waitingForLeave = true;
        if (old?.Kind == NoticeKind.Block && old.ID != target?.ID) output.End(old.ID, EndedBy.App, Why.Replaced);
        if (target is null)
        {
            View = PopupView.Empty;
            output.Show(View);
            return;
        }
        var styles = store.PopupStyleSettings;
        var (style, forced) = Resolve(target, store, styles);
        if (old?.ID != target.ID || old.Kind != target.Kind) state = new(style);
        state.Hold(pointer, menu, dragging);
        state.SetTarget(style);
        var rows = new List<PopupRow>();
        if (target.Kind == NoticeKind.Block)
        {
            var valid = shown.Select(i => i.ID).ToHashSet();
            collapsed.IntersectWith(valid);
            if (expanded is { } key && !valid.Contains(key)) expanded = null;
            foreach (var item in shown)
            {
                var urgent = Resolve(item, store, styles).Forced;
                var open = (urgent || store.GroupRows == GroupRows.Always) && !collapsed.Contains(item.ID) || expanded == item.ID;
                if (Held && (toggled is null || item.ID != toggled && item.ID != previouslyExpanded) &&
                    View.Rows.FirstOrDefault(row => SameFire(row.Item, item)) is { } before)
                    open = before.Expanded;
                rows.Add(new(item, NotificationContent.Card(store, item, PopupStyle.Hairline, row: true), urgent, open));
            }
        }
        var content = target.Kind == NoticeKind.Block ? NotificationContent.Block(rows) : NotificationContent.Card(store, target, state.Style);
        View = new(target, state.Style, target.Kind == NoticeKind.Block || target.Kind != NoticeKind.Mark &&
            (state.Style == PopupStyle.Hairline || forced || state.Pinned || pointer), content, rows.ToValueList());
        output.Show(View);
    }
}
