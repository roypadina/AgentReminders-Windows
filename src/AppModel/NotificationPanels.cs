namespace AgentReminders;

internal enum NoticeKind { Reminder, Ran, Mark, Note, Preview, Block }

internal sealed record AlertItem(Guid ID, NoticeKind Kind, Reminder? Reminder = null, PopupCase? Preview = null,
    string? Title = null, string? Text = null, string? File = null, Reminder.AgentMark? Mark = null, DateTimeOffset? ShownAt = null)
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
    private readonly List<AlertItem> ran = [], marks = [];
    private readonly Dictionary<string, DateTimeOffset> sounded = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> collapsed = [];
    private List<AlertItem> items = [];
    private AlertItem? note, preview;
    private Guid? expanded;
    private DateTimeOffset? lastSound;
    private bool pointer, menu, dragging;
    private PopupState state = new(PopupStyle.Hairline);
    internal PopupView View { get; private set; } = PopupView.Empty;
    internal bool IsEmpty => View.Item is null;
    private bool Held => pointer || menu || dragging;

    internal DateTimeOffset? NextChange => marks.Where(m => !Held && m.ShownAt is not null)
        .Select(m => m.ShownAt?.Plus(PopupPrefs.MarkSeconds))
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
            if (store.Reminder(mark.Reminder!.Id) is null) Remove(mark, EndedBy.Elsewhere, Why.Resolved);
            else if (PopupPrefs.MarkExpired(mark.ShownAt!.Value, store.Now, Held)) Remove(mark, EndedBy.App, Why.TimedOut);
        }
        var due = store.IsPaused ? [] : store.PanelDue.Where(r => !marks.Any(m => m.ID == ReminderNotices.Id(r))).Select(AlertItem.Due).ToList();
        var fresh = due.Where(d => !items.Any(i => SameFire(i, d))).ToArray();
        foreach (var item in items.Where(i => i.Kind == NoticeKind.Reminder && !due.Any(d => SameFire(i, d))).ToArray())
            Remove(item, EndedBy.App, Why.Replaced);
        items = [.. due, .. ran, .. marks];
        if (note is not null) items.Add(note);
        if (fresh.Length != 0)
        {
            if (preview is not null) Remove(preview, EndedBy.App, Why.Replaced);
            foreach (var d in fresh) Chime(d.Reminder!);
            Announce(due.Count == 1 ? $"Reminder due: {fresh[0].Reminder!.Title}" : $"{due.Count} reminders due");
        }
        var known = store.Reminders.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in sounded.Keys.Where(id => !known.Contains(id)).ToArray()) sounded.Remove(id);
        Apply();
    }

    private static bool SameFire(AlertItem a, AlertItem b) =>
        a.Kind == b.Kind && a.ID == b.ID && a.Reminder?.FireAt == b.Reminder?.FireAt;

    private void Chime(Reminder r)
    {
        if (sounded.TryGetValue(r.Id, out var fire) && fire == r.FireAt) return;
        sounded[r.Id] = r.FireAt;
        if (!store.PlaySound || lastSound is { } at && store.Now.Since(at) < 5) return;
        lastSound = store.Now;
        output.Sound();
    }

    internal void ShowRan(Reminder r, Reminder notice)
    {
        var id = ReminderNotices.Id(notice);
        foreach (var item in ran.Where(i => i.Reminder?.Id == r.Id).ToArray()) Remove(item, EndedBy.App, Why.Replaced);
        ran.Add(new(id, NoticeKind.Ran, r));
        if (ran.Count > 3) Remove(ran[0], EndedBy.App, Why.Replaced);
        Announce($"Ran automatically: {r.Title}");
    }

    internal void ShowMark(Reminder r, Reminder.AgentMark mark)
    {
        var existing = items.FirstOrDefault(i => i.Reminder?.Id == r.Id && i.Kind is NoticeKind.Reminder or NoticeKind.Ran);
        if (existing is null && (store.IsPaused || !store.PopupPrefs.Shows(PopupPrefs.Kind.Marks, r))) return;
        if (existing is not null) Remove(existing, EndedBy.Agent,
            mark == Reminder.AgentMark.Dismissed ? Why.Dismissed : Why.Resolved);
        foreach (var old in marks.Where(i => i.Reminder?.Id == r.Id).ToArray()) Remove(old, EndedBy.Agent, Why.Replaced);
        marks.Add(new(existing?.ID ?? ReminderNotices.Id(r), NoticeKind.Mark, r, Mark: mark, ShownAt: store.Now));
        Announce($"{NotificationContent.MarkWord(mark)}: {r.Title}");
    }

    internal void ShowNote(string title, string text, string file = "reminders.json")
    {
        if (note is not null) Remove(note, EndedBy.App, Why.Replaced);
        note = new(Guid.NewGuid(), NoticeKind.Note, Title: title, Text: text, File: file);
        Announce($"{title}. {text}");
        Sync();
    }

    internal void ShowPreview(PopupCase @case)
    {
        if (preview is not null) Remove(preview, EndedBy.App, Why.Replaced);
        preview = new(Guid.NewGuid(), NoticeKind.Preview, Preview: @case);
        Apply();
    }

    internal async Task<bool> Invoke(AlertItem item, ActionButton button, Remind.Option? option = null)
    {
        if (!button.Enabled) return false;
        if (item.Kind == NoticeKind.Preview)
            return button.Kind == ActionKind.PreviewClose && Dismiss(item);
        if (button.Kind is ActionKind.Close or ActionKind.Dismiss or ActionKind.DismissAll) return Dismiss(item);
        if (button.Kind == ActionKind.OpenMain) { store.OpenMain(); return true; }
        if (item.Reminder is not { } r || store.Reminder(r.Id) is not { } current || ReminderNotices.Id(current) != item.ID ||
            item.Kind == NoticeKind.Reminder && (current.FireAt != r.FireAt || current.State(store.Now) != ReminderState.Due))
            return false;
        switch (button.Kind)
        {
            case ActionKind.Run:
            case ActionKind.StartNewSession:
                return store.Run(r.Id, button.Kind == ActionKind.StartNewSession) is { } run && await run is null;
            case ActionKind.Done: return store.Close([r.Id], ReminderStatus.Done);
            case ActionKind.Snooze: return store.Snooze([r.Id], option ?? store.DefaultSnooze);
            case ActionKind.Details: store.Reveal(r.Id); return true;
            case ActionKind.CopyForAgent: return store.CopyForAgent(r.Id, Store.CopyFeedback.Popup);
            case ActionKind.Output: store.ShowOutput(r.Id); return true;
            default: return false;
        }
    }

    internal void Hold(bool onCard, bool onMenu, bool isDragging)
    {
        (pointer, menu, dragging) = (onCard, onMenu, isDragging);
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
        if (row.Urgent || store.GroupRows == GroupRows.Always)
        {
            if (!collapsed.Add(id)) collapsed.Remove(id);
        }
        else expanded = expanded == id ? null : id;
        Apply();
    }

    internal void EndReminder(Reminder r, EndedBy who, Why why)
    {
        var id = ReminderNotices.Id(r);
        foreach (var item in items.Where(i => i.ID == id && i.Kind is NoticeKind.Reminder or NoticeKind.Ran).ToArray())
            Remove(item, who, why);
    }

    private void Remove(AlertItem item, EndedBy who, Why why)
    {
        items.Remove(item);
        ran.Remove(item);
        marks.Remove(item);
        if (note == item) note = null;
        if (preview == item) preview = null;
        output.End(item.ID, who, why);
    }

    internal bool Dismiss(AlertItem item, EndedBy who = EndedBy.You)
    {
        if (item.Kind == NoticeKind.Block) return DismissAll(who);
        var current = item.Kind == NoticeKind.Preview ? preview : items.FirstOrDefault(i => SameFire(i, item));
        if (current is null || current.ID != item.ID) return false;
        if (current.Kind == NoticeKind.Reminder)
            return !store.Launching.Contains(current.Reminder!.Id) &&
                store.Close([current.Reminder.Id], ReminderStatus.Dismissed, who);
        Remove(current, who, Why.Dismissed);
        Apply();
        return true;
    }

    internal bool DismissAll(EndedBy who = EndedBy.You)
    {
        var visible = View.Rows.Select(r => r.Item).ToArray();
        if (visible.Length == 0 || View.Content?.Close?.Enabled != true) return false;
        var due = visible.Where(i => i.Kind == NoticeKind.Reminder).Select(i => i.Reminder!.Id).ToArray();
        if (due.Length != 0 && !store.Close(due, ReminderStatus.Dismissed, who)) return false;
        foreach (var i in visible.Where(i => i.Kind != NoticeKind.Reminder)) Dismiss(i, who);
        return true;
    }

    internal static AlertItem? Target(IReadOnlyList<AlertItem> items, AlertItem? current, bool held)
    {
        if (items.Count == 0) return null;
        if (items.Count > 1)
        {
            if (current?.Kind == NoticeKind.Block) return current;
            if (held && current is not null && items.FirstOrDefault(i => SameFire(i, current)) is { } same) return same;
            return new(Guid.NewGuid(), NoticeKind.Block);
        }
        return held && current?.Kind == NoticeKind.Block && items[0].Kind != NoticeKind.Preview ? current : items[0];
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

    private void Apply()
    {
        var old = View.Item;
        var shown = preview is null ? items : [preview];
        var target = Target(shown, old, Held);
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
                rows.Add(new(item, NotificationContent.Card(store, item, PopupStyle.Hairline, row: true), urgent,
                    (urgent || store.GroupRows == GroupRows.Always) && !collapsed.Contains(item.ID) || expanded == item.ID));
            }
        }
        var content = target.Kind == NoticeKind.Block ? NotificationContent.Block(rows) : NotificationContent.Card(store, target, state.Style);
        View = new(target, state.Style, target.Kind == NoticeKind.Block || target.Kind != NoticeKind.Mark &&
            (state.Style == PopupStyle.Hairline || forced || state.Pinned || pointer), content, rows.ToValueList());
        output.Show(View);
    }
}
