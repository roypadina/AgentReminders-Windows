namespace AgentReminders.Tests;

// The Mac frame test uses AppKit screen geometry. Windows placement belongs to the popup window.
public sealed class PopupBlockTests
{
    [Fact]
    public void EveryActionIsThere()
    {
        using var store = Fixtures.SampleStore(new Clock());
        var r = AlertItem.Due(store.Reminder("1a2b3c4d")!);
        var resume = NotificationContent.Card(store, r, PopupStyle.Hairline);
        Assert.Equal(new[] { "Resume Session", "Snooze", "Snooze Options", "Done", "Details", "Copy for Agent" }, Titles(resume));
        Assert.Equal("Resume", resume.Primary?.Short);
        Assert.True(resume.Primary?.Prominent);
        Assert.Equal("play.fill", resume.Primary?.Symbol);
        Assert.Equal(ButtonDisplay.TitleAndIcon, resume.Primary?.Display);
        Assert.Equal(("info.circle", ButtonDisplay.Icon), Face(resume, ActionKind.Details));
        Assert.Equal(Remind.Snooze.Count + 2, resume.Actions?[1].Menu?.Count);
        Assert.Equal("Check the deploy soak on staging", resume.Headline);
        Assert.Equal(new string?[] { "Resume Claude 0f3c… · deploy-soak · app", null, "now" }, new[] { resume.Place, resume.Subtitle, resume.When });
        var capsule = NotificationContent.Card(store, r, PopupStyle.Capsule);
        Assert.Equal(new[] { "Resume Claude session 0f3c… · ~/Code/app", "now · deploy-soak" }, new[] { capsule.Title, capsule.Subtitle });
        Assert.Equal(("info.circle", ButtonDisplay.Title), Face(capsule, ActionKind.Details));
        Assert.Equal(("moon.zzz", ButtonDisplay.Title), Face(capsule, ActionKind.Snooze));
        Assert.Equal(("moon.zzz", ButtonDisplay.Icon), Face(capsule, ActionKind.SnoozeOptions));
        Assert.Equal(("checkmark", ButtonDisplay.Title), Face(capsule, ActionKind.Done));
        Assert.Equal("Dismiss Reminder", resume.Close?.Label);
        Assert.Equal("xmark", resume.Close?.Symbol);
        var remind = NotificationContent.Card(store, AlertItem.Due(store.Reminder("3c4d5e6f")!), PopupStyle.Hairline);
        Assert.Equal(new[] { "Done", "Snooze", "Snooze Options", "Details", "Copy for Agent" }, Titles(remind));
        Assert.Equal("It expires on Friday; the renewal steps are in the team wiki.", remind.Quote);
        Assert.Equal(("checkmark", ButtonDisplay.TitleAndIcon), Face(remind, ActionKind.Done));
        var failed = NotificationContent.Card(store, AlertItem.Due(store.Reminder("4d5e6f70")!), PopupStyle.Hairline, row: true);
        Assert.Equal(new[] { "Try Again", "Start New Session", "Snooze", "Snooze Options", "Done", "Details", "Copy for Agent" }, Titles(failed));
        Assert.Equal(Tone.Fix, failed.Tone);
        Assert.Equal(("arrow.clockwise", ButtonDisplay.TitleAndIcon), Face(failed, ActionKind.Run));
        Assert.Equal(("plus.bubble", ButtonDisplay.Title), Face(failed, ActionKind.StartNewSession));
        Assert.Equal(("info.circle", ButtonDisplay.Icon), Face(failed, ActionKind.Details));
        Assert.Equal(store.Failures["4d5e6f70"].Message, failed.Quote);
        Assert.Equal(store.Reminder("4d5e6f70")?.Title, failed.Title);

        using var folder = new TestFolder();
        using var auto = Fixtures.AutomationStore(new Clock(), file: folder["reminders.json"]);
        Assert.Equal(new[] { "Run Again", "Show Output", "Snooze", "Snooze Options", "Done", "Details", "Copy for Agent" },
            Titles(NotificationContent.Card(auto, AlertItem.Due(auto.Reminder("c0de0002")!), PopupStyle.Hairline)));
        var ran = auto.Reminder("c0de0005")!;
        var ranCard = NotificationContent.Card(auto, new(ReminderNotices.Id(ran), NoticeKind.Ran, ran), PopupStyle.Hairline);
        Assert.Equal(new[] { "Show Output", "Details" }, Titles(ranCard));
        Assert.Equal(("doc.text", ButtonDisplay.TitleAndIcon), Face(ranCard, ActionKind.Output));
        Assert.Equal("terminal", ranCard.KindSymbol);
        Assert.Equal("bolt.circle", ranCard.Symbol);
    }

    [Theory]
    [InlineData("9a000001", "arrow.uturn.backward")]
    [InlineData("9a000002", "plus.bubble")]
    [InlineData("9a000003", "bell")]
    [InlineData("9a000004", "terminal")]
    public void KindSymbolShowsTheReminderActionInACardAndARow(string id, string glyph)
    {
        using var store = Fixtures.GroupStore(new Clock());
        var notice = AlertItem.Due(store.Reminder(id)!);
        var card = NotificationContent.Card(store, notice, PopupStyle.Capsule);
        var row = NotificationContent.Card(store, notice, PopupStyle.Hairline, row: true);
        Assert.Equal(glyph, card.KindSymbol);
        Assert.Equal(glyph, row.KindSymbol);
        Assert.Equal("clock.arrow.circlepath", card.Symbol);
        Assert.Equal(card.Symbol, row.Symbol);
    }

    [Fact]
    public void NotesAndMarksUseTheirStateForTheSign()
    {
        using var store = Fixtures.SampleStore(new Clock());
        var r = store.Reminder("1a2b3c4d")!;
        var note = new AlertItem(Guid.NewGuid(), NoticeKind.Note, Title: "Reminders File Problem", File: "reminders.json");
        var mark = new AlertItem(ReminderNotices.Id(r), NoticeKind.Mark, r, Mark: Reminder.AgentMark.Seen);
        var noteCard = NotificationContent.Card(store, note, PopupStyle.Hairline);
        var markCard = NotificationContent.Card(store, mark, PopupStyle.Hairline);
        Assert.Equal((null, "exclamationmark.triangle"), (noteCard.KindSymbol, noteCard.Symbol));
        Assert.Equal((null, "eye"), (markCard.KindSymbol, markCard.Symbol));
    }

    [Theory]
    [InlineData((int)PopupCase.Due)]
    [InlineData((int)PopupCase.Returned)]
    [InlineData((int)PopupCase.RanAutomatically)]
    public async Task PreviewButtonsOnlyClose(int value)
    {
        using var store = Fixtures.SampleStore(new Clock());
        var @case = (PopupCase)value;
        store.Panels.ShowPreview(@case);
        var card = store.Panels.View.Content!;
        var ran = @case == PopupCase.RanAutomatically;
        Assert.Equal(ran ? "terminal" : "arrow.uturn.backward", card.KindSymbol);
        Assert.Equal(ran ? "doc.text" : "play.fill", card.Primary?.Symbol);
        foreach (var button in card.Buttons.Append(card.Close!))
        {
            store.Panels.ShowPreview(@case);
            var item = store.Panels.View.Item!;
            if (button.Menu is { } menu)
            {
                Assert.All(menu, entry => Assert.Equal(ActionKind.PreviewClose, entry.Kind));
                Assert.False(await store.Panels.Invoke(item, button));
                Assert.Equal(item, store.Panels.View.Item);
            }
            else
            {
                Assert.Equal(ActionKind.PreviewClose, button.Kind);
                Assert.True(await store.Panels.Invoke(item, button));
                Assert.True(store.Panels.IsEmpty);
            }
        }
        Assert.Equal(Fixtures.Reminders(store.Now, store.Calendar), store.Reminders);
    }

    [Fact]
    public void BlockRows()
    {
        using var store = Fixtures.GroupStore(new Clock());
        store.Panels.Sync();
        var view = store.Panels.View;
        Assert.Equal("7 reminders due", view.Content?.State);
        Assert.Equal("9a000005", Assert.Single(view.Rows, r => r.Urgent).Item.Reminder?.Id);
        Assert.Equal("Dismiss All", view.Content?.Close?.Label);
        Assert.Equal("macwindow", view.Content?.Primary?.Symbol);
        Assert.True(view.Content?.Close?.Enabled);
        Assert.True(view.Rows.Single(r => r.Item.Reminder?.Id == "9a000005").Expanded);
        Assert.False(view.Rows[0].Expanded);

        using var auto = Fixtures.AutomationStore(new Clock(), file: null);
        var ran = auto.Reminder("c0de0005")!;
        var mixed = new[] { AlertItem.Due(auto.Reminder("c0de0002")!), new(ReminderNotices.Id(ran), NoticeKind.Ran, ran),
            new(Guid.NewGuid(), NoticeKind.Note, Title: "Reminders File Problem", Text: "Made up.") };
        var rows = mixed.Select(item => new PopupRow(item, NotificationContent.Card(auto, item, PopupStyle.Hairline, row: true),
            NotificationPanels.Resolve(item, auto, new Dictionary<PopupCase, PopupStyle>()).Forced, false)).ToArray();
        Assert.Equal("1 reminder due", NotificationContent.Block(rows).State);
        Assert.Equal(new[] { true, false, true }, rows.Select(row => row.Urgent));
    }

    [Fact]
    public void RowCloses()
    {
        using var store = Fixtures.GroupStore(new Clock(), count: 2);
        var ran = store.Reminder("9a000002")!;
        store.PopupPrefs = new PopupPrefs().Set(PopupPrefs.Kind.Due, null, false)
            .Set(PopupPrefs.Kind.Due, AgentKind.Claude, true);
        store.Change(null, list => list[1] = ran with { OriginAgent = null, Agent = AgentKind.Codex, SeenAt = store.Now });
        var current = store.Reminder(ran.Id)!;
        // The Mac fixture uses a scheduled record to prove that closing a success notice doesn't dismiss the reminder.
        store.Panels.ShowRan(current, current);
        store.Change(null, list => list[1] = current with { SeenAt = null });
        store.PopupPrefs = store.PopupPrefs.Set(PopupPrefs.Kind.Due, AgentKind.Codex, false);
        store.Panels.Sync();
        var rows = store.Panels.View.Rows;
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.True(store.Panels.Dismiss(row.Item)));
        Assert.Equal(ReminderStatus.Dismissed, store.Reminder("9a000001")?.Status);
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder("9a000002")?.Status);
    }

    [Fact]
    public void TargetHoldsUnderThePointer()
    {
        var a = new AlertItem(Guid.NewGuid(), NoticeKind.Reminder);
        var b = new AlertItem(Guid.NewGuid(), NoticeKind.Reminder);
        var group = new AlertItem(Guid.NewGuid(), NoticeKind.Block);
        var note = new AlertItem(Guid.NewGuid(), NoticeKind.Note);
        var preview = new AlertItem(Guid.NewGuid(), NoticeKind.Preview, Preview: PopupCase.Due);
        Assert.Null(NotificationPanels.Target([], a, held: true));
        Assert.Equal(a, NotificationPanels.Target([a], null, held: false));
        Assert.Equal(NoticeKind.Block, NotificationPanels.Target([a, b], a, held: false)?.Kind);
        Assert.Equal(a, NotificationPanels.Target([a, b], a, held: true));
        Assert.Equal(group, NotificationPanels.Target([b], group, held: true));
        Assert.Equal(b, NotificationPanels.Target([b], group, held: false));
        Assert.Null(NotificationPanels.Target([b, note], a, held: true));
        Assert.Null(NotificationPanels.Target([b], a, held: true));
        Assert.Equal(preview, NotificationPanels.Target([preview], group, held: true));
        Assert.Equal(preview, NotificationPanels.Target([preview], group, held: false));
        Assert.Equal(NoticeKind.Block, NotificationPanels.Target([a, b], preview, held: true)?.Kind);
    }

    [Fact]
    public void DismissAllEndsEachRowWithTheUserAsActor()
    {
        using var store = Fixtures.GroupStore(new Clock(), count: 2);
        store.Panels.ShowNote("Reminders File Problem", "Made up.", "reminders.json");
        Assert.Equal(3, store.Panels.View.Rows.Count);
        Assert.True(store.Panels.DismissAll());
        Assert.All(store.Reminders, r => Assert.Equal(ReminderStatus.Dismissed, r.Status));
        Assert.True(store.Panels.IsEmpty);
    }

    [Fact]
    public async Task DismissAllActsOnTheDrawnGroupIncludingOverflow()
    {
        using var store = Fixtures.GroupStore(new Clock());
        store.Panels.Sync();
        var drawn = store.Panels.View;
        const string newID = "9a000008";
        store.Change(null, list => list.Add(new(newID, "New arrival", store.Now, store.Now, "user")));
        store.Panels.Sync();

        Assert.True(await store.Panels.Invoke(drawn.Item!, drawn.Content!.Close!));
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder(newID)?.Status);
        Assert.All(store.Reminders.Where(r => r.Id != newID), r => Assert.Equal(ReminderStatus.Dismissed, r.Status));
    }

    [Fact]
    public async Task PopUpAndTrayButtonsRejectChangesToTheOccurrenceOrAction()
    {
        using var store = Fixtures.GroupStore(new Clock(), count: 2);
        store.Panels.Sync();
        var drawn = store.Panels.View;
        var row = drawn.Rows[0];
        var reminder = row.Item.Reminder!;
        var dismiss = Menus.Reminder(store, reminder).Single(entry => entry.Kind == ActionKind.Dismiss);
        store.Change(null, list => list[0] = reminder with { Prompt = "Replacement prompt", Cwd = "another-folder" });
        store.Panels.Sync();

        Assert.False(await store.Panels.Invoke(row.Item, row.Content.Primary!));
        Assert.False(await store.Panels.Invoke(row.Item, row.Content.Buttons.Single(b => b.Kind == ActionKind.Done)));
        Assert.False(await store.Panels.Invoke(drawn.Item!, drawn.Content!.Close!));
        Assert.False(await store.Panels.InvokeTray(reminder, dismiss));
        Assert.Empty(store.Failures);
        Assert.All(store.Reminders, r => Assert.Equal(ReminderStatus.Scheduled, r.Status));

        var moved = store.Reminder(reminder.Id)!;
        store.Change(null, list => list[0] = moved with { DueAt = store.Now.Plus(3600) });
        store.Panels.Sync();
        Assert.False(await store.Panels.InvokeTray(moved, dismiss));
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder(reminder.Id)?.Status);
    }

    [Fact]
    public async Task ATrayClickReadsAnExternalEditBeforeTheWatcherRuns()
    {
        using var home = new TestFolder();
        var clock = new Clock();
        var fakes = new ModelFakes();
        var path = home["reminders.json"];
        var file = new ReminderStore(path);
        var reminder = new Reminder("9a000001", "Run sample", clock.Now.WholeSecond(), clock.Now.WholeSecond(), "user")
        {
            Action = ReminderAction.New, Cwd = home["work"], Prompt = "Original prompt",
        };
        file.Mutate(data => data.Reminders = [reminder]);
        using var store = fakes.Store(file, clock, home: home[""]);
        var run = Menus.Reminder(store, store.Reminders.Single()).Single(entry => entry.Kind == ActionKind.Run);

        new ReminderStore(path).Mutate(data => data.Reminders = [reminder with { Prompt = "Replacement prompt" }]);
        Assert.Equal("Original prompt", store.Reminder(reminder.Id)?.Prompt);
        Assert.False(await store.Panels.InvokeTray(reminder, run));
        Assert.Equal("Replacement prompt", store.Reminder(reminder.Id)?.Prompt);
        Assert.Empty(fakes.Launches);

        // The write path must also check the snapshot on its own file read under the lock.
        Assert.False(store.Close([reminder.Id], ReminderStatus.Done, shown: [reminder]));
        Assert.Equal(ReminderStatus.Scheduled, store.Reminder(reminder.Id)?.Status);
    }

    [Fact]
    public void AReplacementWaitsAfterClosingTheSingleCardUnderThePointer()
    {
        using var store = Fixtures.GroupStore(new Clock(), count: 1);
        store.Panels.Sync();
        var first = store.Panels.View.Item!;
        store.Panels.Hold(true, false, false);
        store.Change(null, list => list.Add(new("9a000008", "Next reminder", store.Now, store.Now, "user")));
        store.Panels.Sync();
        Assert.Equal(first.ID, store.Panels.View.Item?.ID);
        Assert.True(store.Panels.Dismiss(first));

        store.Panels.Sync();
        Assert.True(store.Panels.IsEmpty);
        store.Panels.Hold(false, false, false);
        Assert.Equal("9a000008", store.Panels.View.Item?.Reminder?.Id);
    }

    [Fact]
    public void AGroupRowDoesNotAutoOpenUnderThePointer()
    {
        var clock = new Clock();
        using var store = Fixtures.GroupStore(clock, count: 3);
        store.Panels.Sync();
        var first = store.Panels.View.Rows[0];
        Assert.False(first.Expanded);
        store.Panels.Hold(true, false, false);
        clock.Now = clock.Now.Plus(90);
        store.Panels.Hold(true, false, false);

        Assert.True(store.Panels.View.Rows[0].Urgent);
        Assert.False(store.Panels.View.Rows[0].Expanded);
        store.Panels.ToggleRow(first.Item.ID);
        Assert.True(store.Panels.View.Rows[0].Expanded);
    }

    [Fact]
    public void ARealNoticeReplacesAPreviewAndThePageCanCloseAnotherPreview()
    {
        using var store = Fixtures.GroupStore(new Clock(), count: 1);
        store.Panels.Sync();
        store.Panels.ShowPreview(PopupCase.Due);
        store.Panels.ShowNote("Made-up file problem", "Test.");
        Assert.Equal(NoticeKind.Block, store.Panels.View.Item?.Kind);
        Assert.Contains(store.Panels.View.Rows, row => row.Item.Kind == NoticeKind.Note);
        store.Panels.ShowPreview(PopupCase.Due);
        store.Panels.ClosePreview();
        Assert.Equal(NoticeKind.Block, store.Panels.View.Item?.Kind);
    }

    private static (string? Symbol, ButtonDisplay Display) Face(CardContent card, ActionKind kind)
    {
        var button = Assert.Single(card.Buttons, b => b.Kind == kind);
        return (button.Symbol, button.Display);
    }

    private static string[] Titles(CardContent content) => content.Buttons.Select(button => button.Label).ToArray();
}
