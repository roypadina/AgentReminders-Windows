using PadinaKit;

namespace AgentReminders.Tests;

public sealed class HistoryRunOrderTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SnoozedRunDoesNotRunAgainAfterCliDismissAndReopen(bool history) => Exercise(1, new Random(1), history);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ACommandDismissedWhileRunningStillCountsAgainstTheRepeat(bool history) => Exercise(2, new Random(2), history);

    [Fact]
    public Task AStartedClaimSurvivesACrashAndCountsAgainstTheRepeat() => Exercise(3, new Random(3));

    [Fact]
    public Task AnUnstartedClaimDoesNotSpendARepeat() => Exercise(3, new Random(3), started: false);

    [Fact]
    public Task UndoDeleteBringsBackTheCompletedRunWithItsReminder() => Exercise(4, new Random(4));

    [Fact]
    public Task UndoDeleteRestoresANewerSnoozeWithoutRearmingTheRun() => Exercise(4, new Random(4), restoreSnoozed: true);

    [Fact]
    public Task ReopenDoesNotSwallowTheNextTimeWhileTheOldRunFinishes() => Exercise(5, new Random(5));

    [Fact]
    public void OldStartMarkerStaysWhileTheClosedHistoryClaimNeedsIt()
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var file = new ReminderStore(folder["reminders.json"]);
        var r = new Reminder("abcd1234", "Example", clock.Now, clock.Now, "user");
        var token = Guid.NewGuid().ToString("D");
        var marker = folder.Write("", "runs", token + ".started");
        folder.Write(token + "\nclosed-history", "runs", Path.GetFileName(file.ClaimPath(r)!));
        File.SetLastWriteTimeUtc(marker, clock.Now.Plus(-9 * 86_400).UtcDateTime);
        TerminalLauncher.RemoveOldRuns(folder["runs"], clock.Now);
        Assert.True(File.Exists(marker));
    }

    internal static async Task Exercise(int order, Random random, bool history = true, bool started = true, bool restoreSnoozed = false)
    {
        using var folder = new TestFolder();
        var clock = new Clock();
        var due = clock.Now.WholeSecond();
        var shortSeries = order == 5;
        var interval = shortSeries ? 60 : 86_400;
        var first = new Reminder("abcd1234", "Example", due, due.Plus(-60), "user")
        {
            Action = ReminderAction.Command, Auto = true, Command = "echo example", Cwd = folder.Path,
            Repeating = order == 1 ? null : shortSeries
                ? new(new Repeat.Rule.Cron(new Cron("* * * * *")), Until: due.Plus(60), Left: 1)
                : new(new Repeat.Rule.Every(1, Repeat.Unit.D), Left: 1),
        };
        var file = new ReminderStore(folder["reminders.json"], lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [first]);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource<(int Status, bool TimedOut)>();
        var launches = new List<DateTimeOffset>();
        var commands = 0;
        var shown = new HashSet<DateTimeOffset>();
        var fake = new ModelFakes
        {
            OnCommand = async (_, _, log) =>
            {
                var id = Path.GetFileName(log).Split('-')[0];
                var current = new ReminderStore(file.Path).Load().Reminders.Single(r => r.Id == id);
                launches.Add(current.DueAt);
                if (++commands > 1) return (0, false);
                entered.TrySetResult();
                return await finish.Task;
            }
        };
        var prefs = Prefs.Memory();
        using var store = fake.Store(file, clock, prefs: prefs, home: folder.Path);
        store.Start();
        ShowDue(store);
        if (order == 1) Assert.True(store.Snooze([first.Id], due.Plus(120)));
        if (order >= 3) Assert.True(store.Close([first.Id], ReminderStatus.Dismissed));
        Assert.True(store.SetPreference(LaunchSettings.Key.AllowAutomaticRuns, true));
        if (shortSeries)
            store.PopupPrefs = store.PopupPrefs.Set(PopupPrefs.Kind.Due, agent: null, false);
        var run = store.Run(first.Id, shown: store.Reminder(first.Id), fromHistory: history);
        Assert.NotNull(run);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (random.Next(2) == 0)
        {
            store.Tick();
            ShowDue(store);
        }
        switch (order)
        {
            case 1:
                Cli("dismiss", first.Id);
                Cli("reopen", first.Id);
                break;
            case 2:
                Cli("dismiss", first.Id);
                break;
            case 3:
                Cli("reopen", first.Id);
                var marker = Assert.Single(Directory.GetFiles(folder["runs"], "*.started"));
                if (!started)
                {
                    Files.Delete(marker);
                    launches.Clear();
                }
                store.Dispose();
                using (var restarted = fake.Store(new(file.Path), clock, prefs: prefs, home: folder.Path))
                {
                    restarted.Start();
                    await Advance(restarted, 1);
                    await Advance(restarted, 2);
                }
                Check();
                return;
            case 4:
                if (restoreSnoozed)
                {
                    Cli("reopen", first.Id);
                    store.Tick();
                    Assert.True(store.Snooze([first.Id], due.Plus(120)));
                }
                Assert.True(store.Delete([first.Id]));
                break;
            case 5:
                Assert.True(store.ReopenShown([store.Reminder(first.Id)!]));
                clock.Now = due.Plus(interval + random.Next(1, 15));
                break;
        }
        if (random.Next(2) == 0)
        {
            store.Tick();
            ShowDue(store);
        }
        finish.SetResult((0, false));
        Assert.Null(await run.WaitAsync(TimeSpan.FromSeconds(5)));
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(5));
        if (order == 2) Cli("reopen", first.Id);
        if (order == 4)
        {
            store.Undo();
            if (restoreSnoozed)
            {
                Assert.Equal(due.Plus(120), store.Reminder(first.Id)!.SnoozedUntil);
                clock.Now = due.Plus(135);
                store.Tick();
                await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(5));
                await Advance(store, 1);
            }
            else
            {
                clock.Now = due.Plus(interval + random.Next(1, 14));
                Assert.True(store.ReopenShown([store.Reminder(first.Id)!]));
                var current = Assert.Single(store.Reminders);
                var second = store.Run(current.Id, shown: current);
                Assert.NotNull(second);
                Assert.Null(await second.WaitAsync(TimeSpan.FromSeconds(5)));
            }
        }
        if (order != 1)
        {
            if (order is 2 or 5) await Advance(store, 1);
            await Advance(store, 2);
        }
        Check();

        void Check()
        {
            Assert.Equal(launches.Count, launches.Distinct().Count());
            Assert.InRange(launches.Count, 1, order == 1 ? 1 : 2);
            if (order == 3 && !started) Assert.Equal(2, launches.Count);
            if (first.Repeating is not null)
                Assert.True(launches.Contains(due.Plus(interval)) || shown.Contains(due.Plus(interval)),
                    $"Occurrence at {due.Plus(interval):O} was neither shown nor run");
        }

        void Cli(params string[] args)
        {
            var result = CLI.Run(args, new(file.Path), folder.Env(), clock.Now, calendar: TimeZoneInfo.Utc);
            Assert.True(result.Status == 0, result.Error);
        }

        async Task Advance(Store model, int number)
        {
            clock.Now = due.Plus(number * interval + random.Next(15, 30));
            model.Tick();
            await model.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(5));
            ShowDue(model);
        }

        void ShowDue(Store model)
        {
            var view = model.Panels.View;
            foreach (var item in view.Rows.Select(row => row.Item).Append(view.Item))
                if (item is { Kind: NoticeKind.Reminder, Reminder: { } r }) shown.Add(r.DueAt);
            model.Panels.Shown(view.Rows.Count > 0 ? view.Rows.Select(row => row.Item.ID) :
                view.Item is { } target ? [target.ID] : []);
        }
    }
}
