using System.Globalization;
using PadinaDesign;
using PadinaKit;

namespace AgentReminders.App;

internal static class HistoryPage
{
    internal static NoticeHistoryPage Make(Store store, NoticeFeed feed, IHostActions host, PDSearch search) => new(feed, new()
    {
        Live = entry => entry.Kind == "update" ? host.UpdateHistory(entry) : HistoryActions.Reminder(entry, store),
        Words = step => NoticeUpdates.Words(step) ?? HistoryActions.Words(step),
        Icon = kind => kind switch
        {
            "update" => NoticeUpdates.Icon(kind),
            "resume" => (AppLook.Glyph("arrow.uturn.backward"), PDMark.Circle),
            "new" => (AppLook.Glyph("plus.bubble"), PDMark.Circle),
            "command" => (AppLook.Glyph("terminal"), PDMark.Circle),
            _ => (PDGlyph.Bell, PDMark.Circle),
        },
        Reload = () => store.RefreshForNoticeAction(),
    }, () => store.HistoryDays, search: search, clearSearch: () => store.Main.SetSearch(store, ""));
}

internal static class HistoryActions
{
    internal static NoticeLive Reminder(NoticeEntry entry, Store store)
    {
        var id = entry.Refs.GetValueOrDefault("reminder");
        if (id is null || store.Reminder(id) is not { } r)
            return new(Why: id is not null && store.DeletedHistoryReminders.Contains(id)
                ? "The reminder was deleted." : "The reminder is no longer kept.");

        var details = new NoticeButton("details", "Details", () =>
        {
            if (store.RefreshForNoticeAction() && store.Reminder(id) is not null) store.Reveal(id);
        }, AppLook.Glyph("info.circle"), "Show the reminder and its full prompt");
        if (entry.Refs.GetValueOrDefault("due") != ReminderNotices.Seconds(r.DueAt))
        {
            var moved = entry.Steps.LastOrDefault(step => step.What == NoticeWhat.Replaced || step.Code == "rescheduled")?.Code == "nextTime";
            return new([details], moved ? "It has moved on to its next time." : "Its time was changed.");
        }
        if (store.RunningAutomatically(id)) return new([details], "It is running automatically.");

        var state = r.State(store.CurrentTime);
        var busy = store.Launching.Contains(id);
        var blocked = store.FileProblem is not null;
        var failure = store.Failures.GetValueOrDefault(id);
        var failed = !busy && failure is not null && failure.Matches(r) && (state == ReminderState.Due || failure.ClosedRun is not null);
        // The kit rechecks the drawn action. A fresh file read also covers a CLI edit between polls.
        var stamp = HashCode.Combine(r, failure, store.DefaultSnooze).ToString("X8", CultureInfo.InvariantCulture);
        Action Checked(ActionKind kind, Action run) => () =>
        {
            if (store.RefreshForNoticeAction() && store.Reminder(id) is { } current &&
                NotificationContent.Matches(r, current, kind) && current == r &&
                current.State(store.CurrentTime) == state && !store.RunningAutomatically(id))
                run();
            else
                store.Notice(r, NoticeWhat.Interrupted, NoticeWho.You, "refused");
        };

        NoticeButton Button(string key, string title, string symbol, string tip, ActionKind kind, Action run,
            bool enabled = true, bool prominent = false) =>
            new(key, title, Checked(kind, run), AppLook.Glyph(symbol), tip, prominent, enabled, Stamp: stamp);
        var copy = Button("copy", store.CopiedForAgent == id && store.Feedback == Store.CopyFeedback.Menu ? "Copied" : Store.CopyForAgentTitle,
            "doc.on.doc", Store.CopyForAgentTip, ActionKind.CopyForAgent, () => _ = store.CopyForAgent(id), store.CanCopyForAgent(id));
        var reopen = Button("reopen", "Reopen", "arrow.clockwise", "Reopen the reminder", ActionKind.Reopen,
            () => store.ReopenShown([r]), !blocked && !busy);

        if (state == ReminderState.Due)
        {
            var style = global::AgentReminders.PopupStyles.Of(r, store.Now).Style(store.PopupStyleSettings);
            var (primary, other, close) = NotificationContent.ReminderButtons(store, r, style == PopupStyle.Hairline, fromHistory: true);
            var prominent = failed || entry.Outcome(false).Kind == NoticeOutcomeKind.Missed;
            var buttons = new[] { primary }.Concat(other).Append(close).Select(b =>
            {
                if (b.Kind == ActionKind.Details) return details;
                if (b.Kind == ActionKind.CopyForAgent) return copy;
                var menu = b.Menu?.Where(item => !item.Separator).Select(item => new NoticeMenuItem(
                    item.Option?.Raw() ?? "custom", item.Title, Checked(item.Kind, () => Invoke(item.Kind, item.Option)),
                    Enabled: item.Enabled, Stamp: stamp)).ToArray();
                return new NoticeButton(b.Kind.Raw(), b.Label, Checked(b.Kind, () => Invoke(b.Kind)),
                    b.Symbol is { } symbol ? AppLook.Glyph(symbol) : null, b.Tip ?? "",
                    prominent && b.Prominent, b.Enabled && !b.Busy && (!blocked || b.Kind == ActionKind.Output), menu, stamp);
            }).ToArray();
            var showing = store.AppMode == Store.Mode.Fixture
                ? !store.IsPaused && store.PanelDue.Any(candidate => candidate.Id == id)
                : store.Panels.IsShowing(r);
            return new(buttons, Showing: showing, CurrentFailure: failed && !blocked);
        }

        if (state is ReminderState.Snoozed or ReminderState.Dismissed or ReminderState.Expired)
        {
            var buttons = new List<NoticeButton>();
            var run = r.Effective;
            if (run.Action != ReminderAction.Remind)
                buttons.Add(Button("run", failed ? "Try Again" : Look.Primary(run), failed ? "arrow.clockwise" : "play.fill",
                    $"{Look.Primary(run)}: {Look.Context(run, store.Home)}", ActionKind.Run, () => Invoke(ActionKind.Run),
                    !blocked && !busy, failed));
            buttons.Add(state == ReminderState.Snoozed
                ? Button("done", "Done", "checkmark", "Mark as Done: it happened", ActionKind.Done, () => Invoke(ActionKind.Done), !blocked && !busy)
                : reopen);
            return new([.. buttons, copy, details], CurrentFailure: failed && !blocked);
        }

        if (state == ReminderState.Done)
        {
            var output = store.OutputLog(r);
            return new(output is null ? [reopen, copy, details] : [reopen, copy, details,
                Button("output", "Show Output", "doc.text", "Open the command's output", ActionKind.Output, () => store.ShowOutput(id))]);
        }

        return new([details]);

        void Invoke(ActionKind kind, Remind.Option? option = null)
        {
            switch (kind)
            {
                case ActionKind.Run:
                case ActionKind.StartNewSession: _ = store.Run(id, kind == ActionKind.StartNewSession, r, fromHistory: true); break;
                case ActionKind.Done: store.Close([id], ReminderStatus.Done, shown: [r]); break;
                case ActionKind.Dismiss: store.Close([id], ReminderStatus.Dismissed, shown: [r]); break;
                case ActionKind.Snooze: store.Snooze([id], option ?? store.DefaultSnooze, shown: r); break;
                case ActionKind.Output: store.ShowOutput(id); break;
                case ActionKind.Edit: store.Edit(id); break;
            }
        }
    }

    internal static string? Words(NoticeStep step)
    {
        if (step.Who == NoticeWho.Elsewhere)
            return step.What == NoticeWhat.AgentMark
                ? step.Code == "seen" ? "Marked seen from the command line" : "Marked done from the command line"
                : NoticeWords.Sentence(step with { Who = NoticeWho.App }) + " from the command line";
        if (step.What == NoticeWhat.RunStarted && step.Who == NoticeWho.Rule)
            return step.Code switch
            {
                "resume" => step.Name is { } name ? $"Resumed the session “{name}” automatically" : "Resumed a session automatically",
                "new" => "Started a session automatically",
                "command" => "Ran the command automatically",
                _ => "Ran automatically",
            };
        if (step.What == NoticeWhat.RunFailed)
            return step.Code switch
            {
                "missed" => "Agent Reminders closed before it could run",
                "unknown" => "Agent Reminders closed before the result was known",
                _ => null,
            };
        if (step.What == NoticeWhat.Interrupted && step.Code == "refused")
            return "Your click did nothing: the reminder had changed";
        if (step.What is NoticeWhat.TimedOut or NoticeWhat.NotShown)
        {
            var reason = step.Code switch
            {
                "locked" => "the PC was locked",
                "away" => "you were away from the PC",
                "busy" => "Windows was holding pop-ups back",
                "fullScreen" => "a full-screen app was open",
                "presentation" => "a presentation was on",
                "quietTime" => "Windows was holding pop-ups back",
                "noDisplay" => "no display was on",
                _ => null,
            };
            if (reason is not null) return (step.What == NoticeWhat.TimedOut ? "Put away: " : "Not shown: ") + reason;
        }
        return step.What is NoticeWhat.Shown or NoticeWhat.ShownAgain ? step.Code switch
        {
            "due" => "Shown: it was due",
            "late" => "Shown late",
            "failed" => "Shown: the run failed",
            "returned" => "Shown again",
            "ran" => "Shown: it ran automatically",
            _ => null,
        } : null;
    }
}
