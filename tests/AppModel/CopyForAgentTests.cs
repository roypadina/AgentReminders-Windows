namespace AgentReminders.Tests;

// The app model tests the clipboard handoff and the pop-up action. Exact prompt and CLI read-only tests belong to Core.
public sealed class CopyForAgentTests
{
    [Fact]
    public async Task CopyOnlyChangesFeedbackAndKeepsPopup()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(folder["reminders.json"]);
        file.Mutate(data => data.Reminders = Fixtures.Reminders(clock.Now));
        using var store = fakes.Store(file, clock, Store.Mode.Fixture);
        foreach (var (id, failure) in Fixtures.Failures) store.SetFixtureFailure(id, failure);
        var bytes = System.IO.File.ReadAllBytes(file.Path!);
        var due = store.Due.ToArray();
        var panelDue = store.PanelDue.ToArray();
        var failures = store.Failures.ToArray();
        var launching = store.Launching.ToArray();
        var prefs = store.Prefs.Snapshot();
        var r = store.Reminder("4d5e6f70")!;
        store.Panels.Sync();
        var popup = AlertItem.Due(r);
        var action = NotificationContent.Card(store, popup, PopupStyle.Capsule).Actions![^1];
        Assert.Equal("Copy for Agent", action.Label);
        Assert.Equal(ActionKind.CopyForAgent, action.Kind);
        Assert.Equal("doc.on.doc", action.Symbol);
        Assert.Equal(ButtonDisplay.Icon, action.Display);
        Assert.False(action.Prominent);
        Assert.True(action.Enabled);
        var before = store.Panels.View.Item;
        Assert.True(await store.Panels.Invoke(popup, action));
        Assert.Equal(CopyForAgent.Prompt(r, store.Now, store.Binary, store.Calendar), Assert.Single(fakes.Clipboard));
        Assert.Equal(r.Id, store.CopiedForAgent);
        var copied = NotificationContent.Card(store, popup, PopupStyle.Capsule).Actions![^1];
        Assert.Equal("Copied", copied.Label);
        Assert.Equal("checkmark", copied.Symbol);
        Assert.Equal(before, store.Panels.View.Item);
        Assert.Empty(fakes.Ends);
        Assert.Equal(bytes, System.IO.File.ReadAllBytes(file.Path!));
        Assert.Equal(due, store.Due);
        Assert.Equal(panelDue, store.PanelDue);
        Assert.Equal(failures, store.Failures.ToArray());
        Assert.Equal(launching, store.Launching);
        Assert.False(store.UndoManager.CanUndo);
        Assert.Equal(prefs.ToJsonString(), store.Prefs.Snapshot().ToJsonString());

        clock.Now = clock.Now.Plus(0.3);
        Assert.True(await store.CopyForAgent(r.Id, Store.CopyFeedback.Editor));
        clock.Now = clock.Now.Plus(1.8);
        store.Tick();
        Assert.Equal(r.Id, store.CopiedForAgent);
        Assert.Equal(Store.CopyFeedback.Editor, store.Feedback);
        clock.Now = clock.Now.Plus(0.3);
        store.Tick();
        Assert.Null(store.CopiedForAgent);
    }

    [Fact]
    public void MenuTitlesAndEligibility()
    {
        using var store = Fixtures.SampleStore(new Clock());
        var r = store.Reminder("4d5e6f70")!;
        Assert.Equal(new[] { "Resume Session", "Start New Session", "Snooze", "Mark as Done", "Dismiss", "Copy for Agent", "Show Details" },
            Menus.Reminder(store, r).Select(i => i.Title));
        Assert.Equal(new[] { "Snooze", "Mark as Done", "Dismiss", "Copy for Agent", "Show Details" },
            Menus.Reminder(store, r, primary: false).Select(i => i.Title));
        var menu = Menus.Reminder(store, r);
        Assert.True(Assert.Single(menu, x => x.Kind == ActionKind.CopyForAgent).Enabled);
        Assert.True(Assert.Single(menu, x => x.Kind == ActionKind.Details).Enabled);

        using var one = Fixtures.EmptyStore(new Clock());
        foreach (var state in Enum.GetValues<ReminderState>())
        {
            var record = r with
            {
                DueAt = one.Now.Plus(state == ReminderState.Upcoming ? 3600 : -60),
                SnoozedUntil = state == ReminderState.Snoozed ? one.Now.Plus(3600) : null,
                Status = state switch
                {
                    ReminderState.Expired => ReminderStatus.Expired, ReminderState.Dismissed => ReminderStatus.Dismissed,
                    ReminderState.Done => ReminderStatus.Done, _ => ReminderStatus.Scheduled,
                },
            };
            one.Change(null, list => { list.Clear(); list.Add(record); });
            Assert.True(CopyEntry([r.Id]).Enabled);
            Assert.False(CopyEntry([]).Enabled);
            Assert.False(CopyEntry([r.Id, "missing"]).Enabled);
            Assert.False(CopyEntry(["missing"]).Enabled);
        }
        MenuEntry CopyEntry(string[] ids) => Assert.Single(Menus.Selection(one, ids), x => x.Kind == ActionKind.CopyForAgent);
    }

    [Fact]
    public void OnlyReminderNoticesOfferCopy()
    {
        using var store = Fixtures.SampleStore(new Clock());
        var r = store.Reminder("4d5e6f70")!;
        var id = ReminderNotices.Id(r);
        AlertItem[] items = [AlertItem.Due(store.Reminder("1a2b3c4d")!), new(id, NoticeKind.Ran, r), new(Guid.NewGuid(), NoticeKind.Note),
            new(id, NoticeKind.Mark, r, Mark: Reminder.AgentMark.Seen), new(Guid.NewGuid(), NoticeKind.Preview, Preview: PopupCase.Due)];
        Assert.Equal(new[] { true, false, false, false, false }, items.Select(item =>
            NotificationContent.Card(store, item, PopupStyle.Hairline, row: true).Buttons.Any(action => action.Kind == ActionKind.CopyForAgent)));
    }
}
