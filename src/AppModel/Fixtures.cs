using PadinaKit;

namespace AgentReminders;

internal static class Fixtures
{
    internal const string SessionA = "0f3c2a1e-5b7d-4c9e-8a10-2b4d6f8e1c3a";
    internal const string SessionB = "7d2e9b40-1c6a-4f3e-9b55-8e0a3c71d2f4";
    private const string SamplePrompt = "Check the result and report what changed since the reminder was set.";
    private const string Backup = "robocopy ~/Notes/ ~/Backups/Notes/";

    private static Reminder FromSession(Reminder r, string session)
    {
        var a = session == SessionA;
        return r with
        {
            SessionName = a ? "deploy-soak" : "db-migration-review",
            Subject = a ? "Shipping the staging deploy and watching its soak" : "Reviewing the orders table migration",
            OriginSessionID = session, OriginCwd = "~/Code/app", OriginAgent = AgentKind.Claude,
        };
    }

    internal static ValueList<Reminder> Reminders(DateTimeOffset now, TimeZoneInfo? calendar = null)
    {
        Reminder Make(string id, string title, double minutes, ReminderAction action, AgentKind agent = AgentKind.Claude,
            string? session = null, string? cwd = null, string notes = "", string by = SessionA)
        {
            var r = new Reminder(id, title, now.Plus(minutes * 60), now.Plus(-3 * 86_400), by)
            {
                Action = action, Agent = agent, SessionID = session, Cwd = cwd, Notes = notes,
                Prompt = action == ReminderAction.Remind ? "" : SamplePrompt,
            };
            return by is SessionA or SessionB ? FromSession(r, by) : r;
        }
        var tomorrow = Remind.Option.Tomorrow.Date(now, calendar).Since(now) / 60;
        return [
            Make("1a2b3c4d", "Check the deploy soak on staging", -0.3, ReminderAction.Resume, session: SessionA, cwd: "~/Code/app"),
            Make("2b3c4d5e", "Re-run the flaky integration suite", -130, ReminderAction.New, AgentKind.Codex, cwd: "~/Code/api", by: "cli"),
            Make("3c4d5e6f", "Renew the test certificate", -1500, ReminderAction.Remind,
                notes: "It expires on Friday; the renewal steps are in the team wiki.", by: "user"),
            Make("4d5e6f70", "Follow up on the database migration review and answer the open questions", -12, ReminderAction.Resume,
                session: SessionB, cwd: "~/Code/app", by: SessionB),
            Make("7a3c9eb2", "Look at the nightly benchmark trend", tomorrow, ReminderAction.Resume, session: SessionA, cwd: "~/Code/app"),
            Make("5e1a7c90", "Review the release notes draft", -60, ReminderAction.New, cwd: "~/Code/site", by: "user")
                with { SnoozedUntil = now.Plus(3 * 3600) },
            Make("8b4daf03", "Clean up old feature flags", 3 * 1440, ReminderAction.Remind, by: "user"),
            Make("6f2b8da1", "Rotate the staging API key", -2 * 1440, ReminderAction.Remind, by: "user")
                with { Status = ReminderStatus.Done, ClosedAt = now.Plus(-86_400), ClosedBy = "user" },
        ];
    }

    internal static IReadOnlyDictionary<string, LaunchFailure> Failures { get; } = new Dictionary<string, LaunchFailure>(StringComparer.Ordinal)
    {
        ["4d5e6f70"] = new(LaunchError.SessionGone(SessionB).Message, LaunchError.SessionGone(SessionB)),
    };

    internal static Store HistoryStore(IClock? clock = null)
    {
        var store = EmptyStore(clock);
        var now = store.Now;
        var sample = Reminders(now);
        var dismissed = sample[0] with { DueAt = now.Plus(-75 * 60), Status = ReminderStatus.Dismissed, ClosedBy = "user" };
        var missed = sample[6] with { DueAt = now.Plus(-90 * 60) };
        var snoozed = sample[5] with { DueAt = now.Plus(-120 * 60), SnoozedUntil = now.Plus(55 * 60) };
        var done = sample[3] with { DueAt = now.Plus(-140 * 60), Status = ReminderStatus.Done, ClosedBy = "user" };
        var failed = sample[1] with { DueAt = now.Plus(-160 * 60) };
        store.Change(null, list => list.AddRange([dismissed, missed, snoozed, done, failed]));
        store.SetFixtureFailure(failed.Id, new("The folder could not be found.", LaunchError.FolderGone("example"), Automatic: true));

        void Record(Reminder r, params NoticeStep[] steps) =>
            store.History.BeginNow(ReminderNotices.Entry(r) with { Steps = steps });
        Record(dismissed, new(dismissed.DueAt, NoticeWhat.Shown, NoticeWho.App, "due"),
            new(dismissed.DueAt.Plus(5), NoticeWhat.PhoneSent, NoticeWho.App),
            new(dismissed.DueAt.Plus(120), NoticeWhat.Snoozed, NoticeWho.You, Until: now.Plus(-1800)),
            new(now.Plus(-1800), NoticeWhat.ShownAgain, NoticeWho.App, "returned"),
            new(now.Plus(-120), NoticeWhat.Dismissed, NoticeWho.You));
        Record(missed, new NoticeStep(missed.DueAt, NoticeWhat.NotShown, NoticeWho.App, "paused"));
        Record(snoozed, new(snoozed.DueAt, NoticeWhat.Shown, NoticeWho.App, "due"),
            new(snoozed.DueAt.Plus(120), NoticeWhat.Snoozed, NoticeWho.You, Until: snoozed.SnoozedUntil));
        Record(done, new(done.DueAt, NoticeWhat.Shown, NoticeWho.App, "due"),
            new(done.DueAt.Plus(180), NoticeWhat.AgentMark, NoticeWho.Agent, "done", "Claude"));
        Record(failed, new(failed.DueAt, NoticeWhat.RunFailed, NoticeWho.Rule, "folder"),
            new(failed.DueAt.Plus(2), NoticeWhat.Shown, NoticeWho.App, "failed"));
        return store;
    }

    internal static Store EmptyStore(IClock? clock = null, Prefs? prefs = null, string? file = null, IWindows? windows = null) =>
        new(new ReminderStore(file), Store.Mode.Fixture, foreign: false, prefs, clock, windows: windows);

    internal static Store SampleStore(IClock? clock = null, Prefs? prefs = null, string? file = null, IWindows? windows = null)
    {
        var store = EmptyStore(clock, prefs, file, windows);
        store.Change(null, list => list.AddRange(Reminders(store.Now, store.Calendar)));
        foreach (var (id, failure) in Failures) store.SetFixtureFailure(id, failure);
        return store;
    }

    internal static Store AutomationStore(IClock? clock = null, bool allowed = true, string? file = null, IWindows? windows = null)
    {
        var store = SampleStore(clock, Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, allowed)), file, windows);
        var now = store.Now;
        var tomorrow = Remind.Option.Tomorrow.Date(now, store.Calendar).Since(now) / 60;
        Reminder Make(string id, string title, double minutes, ReminderAction action, string command = "", ValueList<LateRule>? rules = null, bool handled = false) =>
            new(id, title, now.Plus(minutes * 60), now.Plus(-86_400), SessionA)
            {
                Action = action, Command = command, Auto = true, LateRules = rules ?? [], Cwd = "~/Code/app",
                SessionID = action == ReminderAction.Resume ? SessionA : null,
                Prompt = action is ReminderAction.Resume or ReminderAction.New ? SamplePrompt : "",
                HandledAt = handled ? now : null,
            };
        var failed = Make("c0de0002", "Sync the staging snapshot", -0.5, ReminderAction.Command, "./scripts/sync-snapshot.ps1 staging", handled: true)
            with { LastRunAt = now.Plus(-20), ExitStatus = 23 };
        var ran = Make("c0de0005", "Rotate the build cache", -2, ReminderAction.Command, "make clean-cache", handled: true)
            .RanCommand(0, now.Plus(-90), now.Plus(-60));
        var expired = Make("c0de0006", "Post the weekly summary", -6 * 1440, ReminderAction.New,
            rules: [new(5 * 86_400, LateRule.Kind.Expire)], handled: true)
            .Closed(ReminderStatus.Expired, "rule", now.Plus(-3600));
        store.Change(null, list => list.AddRange([
            Make("c0de0001", "Back up the notes folder", tomorrow, ReminderAction.Command, Backup,
                [new(3600, LateRule.Kind.Remind), new(86_400, LateRule.Kind.Expire)]),
            failed,
            Make("c0de0003", "Resume the deploy check by itself", -0.2, ReminderAction.Resume, handled: true),
            Make("c0de0004", "Re-run the nightly report", -130, ReminderAction.New, rules: [
                new(3600, LateRule.Kind.Remind), new(86_400, LateRule.Kind.Prompt, "The window passed; check the status and report instead."),
                new(5 * 86_400, LateRule.Kind.Expire)], handled: true),
            ran, expired,
        ]));
        var output = store.File.RunsDirectory is { } folder ? Path.Combine(folder, "c0de0002.log") : "c0de0002.log";
        store.SetFixtureFailure(failed.Id, new("The command exited with status 23", Automatic: true, Output: output));
        return store;
    }

    internal static Store GroupStore(IClock? clock = null, int count = 7)
    {
        var store = EmptyStore(clock);
        var now = store.Now;
        (string ID, string Title, int Minutes, ReminderAction Action)[] items = [
            ("9a000001", "Check the deploy soak on staging", -9, ReminderAction.Resume),
            ("9a000002", "Re-run the flaky integration suite", -8, ReminderAction.New),
            ("9a000003", "Renew the test certificate", -7, ReminderAction.Remind),
            ("9a000004", "Back up the notes folder", -6, ReminderAction.Command),
            ("9a000005", "Review the release notes draft", -5, ReminderAction.New),
            ("9a000006", "Look at the nightly benchmark trend", -3, ReminderAction.Resume),
            ("9a000007", "Clean up old feature flags", -1, ReminderAction.Remind),
        ];
        store.Change(null, list => list.AddRange(items.Take(count).Select(item =>
        {
            var r = FromSession(new(item.ID, item.Title, now.Plus(item.Minutes * 60), now.Plus(-86_400), SessionA), SessionA) with
            {
                Action = item.Action, Cwd = "~/Code/app",
                SessionID = item.Action == ReminderAction.Resume ? SessionA : null,
                Prompt = item.Action is ReminderAction.Resume or ReminderAction.New ? SamplePrompt : "",
                Command = item.Action == ReminderAction.Command ? Backup : "",
            };
            return item.ID == "9a000005" ? r with { DueAt = now.Plus(-3600), SnoozedUntil = r.DueAt } : r;
        })));
        return store;
    }

    internal static Store MarksStore(IClock? clock = null)
    {
        var store = AutomationStore(clock);
        store.PopupPrefs = store.PopupPrefs.Set(PopupPrefs.Kind.Ran, null, false);
        var now = store.Now;
        Reminder Launched(string id, string title) => new Reminder(id, title, now.Plus(-120), now.Plus(-86_400), SessionA)
        {
            Action = ReminderAction.Resume, SessionID = SessionA, Cwd = "~/Code/app", Prompt = "Check the soak and report.",
            Auto = true, SessionName = "deploy-soak",
        }.Launched(SessionA, now.Plus(-60), automatic: true);
        store.Change(null, list => list.AddRange([
            Launched("a9e00001", "Check the deploy soak on staging"),
            Launched("a9e00002", "Check the deploy soak on staging").MarkedSeen(SessionA, "on it: checking the error rate first", now),
            Launched("a9e00003", "Rotate the staging keys").MarkedDone(SessionA, "keys rotated, old ones revoked", now),
        ]));
        return store;
    }
}
