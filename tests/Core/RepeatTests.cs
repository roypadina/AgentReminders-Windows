using System.Text;
using static AgentReminders.ReminderTestSupport;
using static AgentReminders.TestSupport;

namespace AgentReminders.Tests;

// CLIAddEditDoneDismiss, CLIRefusals, CLICronStartAndEnd and DateOnlyUntilAndFrom require the CLI.
public sealed class RepeatTests
{
    private static readonly TimeZoneInfo Ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute = 0) =>
        Dates.FromWall(new(year, month, day, hour, minute, 0), Ny);
    private static readonly Repeat Daily = Every(1, Repeat.Unit.D);
    private static Repeat Every(int count, Repeat.Unit unit) => new(new Repeat.Rule.Every(count, unit));
    private static Repeat WithCron(string text) => new(new Repeat.Rule.Cron(new(text)));

    [Fact]
    public void Parse()
    {
        Assert.Equal(Daily.Schedule, Repeat.Every("1d"));
        Assert.Equal(Every(12, Repeat.Unit.H).Schedule, Repeat.Every("12h"));
        Assert.Equal(Every(2, Repeat.Unit.W).Schedule, Repeat.Every("2W"));
        foreach (var bad in new[] { "", "0d", "1000d", "1d12h", "1m", "d", "1", "-1d", "1.5d" })
            Assert.Throws<When.Invalid>(() => Repeat.Every(bad));
        Assert.Equal("every day", Daily.Title);
        Assert.Equal("every 12 hours", Every(12, Repeat.Unit.H).Title);
    }

    [Fact]
    public void DailyKeepsWallClockAcrossDST()
    {
        var spring = Local(2026, 3, 7, 9);
        Assert.Equal(Local(2026, 3, 8, 9), Daily.Next(spring, spring, Ny));
        var fall = Local(2026, 10, 31, 21);
        Assert.Equal(Local(2026, 11, 1, 21), Daily.Next(fall, fall, Ny));
        var weekly = Every(1, Repeat.Unit.W);
        var before = Local(2026, 3, 2, 9);
        Assert.Equal(Local(2026, 3, 9, 9), weekly.Next(before, before, Ny));
    }

    [Fact]
    public void HoursAreFixed()
    {
        var start = Local(2026, 3, 8, 0);
        Assert.Equal(start.Plus(6 * 3600), Every(6, Repeat.Unit.H).Next(start, start, Ny));
    }

    [Fact]
    public void NonexistentTimeDoesNotDrift()
    {
        var start = Local(2026, 3, 7, 2, 30);
        var moved = Assert.IsType<DateTimeOffset>(Daily.Next(start, start, Ny));
        Assert.NotEqual(2, Dates.Wall(moved, Ny).Hour);
        Assert.Equal(Local(2026, 3, 9, 2, 30), Daily.Next(start, moved, Ny));
    }

    [Fact]
    public void LongSleepSkipsToTheNextFutureSlot()
    {
        var start = Local(2026, 3, 1, 9);
        Assert.Equal(Local(2026, 3, 21, 9), Daily.Next(start, Local(2026, 3, 20, 10), Ny));
        Assert.Equal(Local(2026, 3, 20, 9), Daily.Next(start, Local(2026, 3, 20, 8), Ny));
        Assert.Equal(Local(2026, 3, 21, 9), Daily.Next(start, Local(2026, 3, 20, 9), Ny));
        var hourly = Every(1, Repeat.Unit.H);
        Assert.Equal(start.Plus(366 * 86_400 + 3600), hourly.Next(start, start.Plus(366 * 86_400 + 1), Ny));
        Assert.Equal(Local(2026, 3, 2, 9), Daily.Next(start, Local(2026, 2, 1, 9), Ny));
    }

    private static Reminder Repeating(DateTimeOffset due) => Sample(due: due, action: ReminderAction.Resume) with
    {
        SessionID = SessionA, Prompt = "Run the digest.", Auto = true, CloseWhenDone = true, Repeating = Daily,
    };

    [Fact]
    public void DoneSchedulesTheNextFromThePlannedTime()
    {
        var due = Local(2026, 3, 7, 9);
        List<Reminder> list = [Repeating(due).Launched(null, due.Plus(2400), automatic: true)];
        Reminder.FollowSeries(list, due.Plus(2400), Ny);
        Assert.Equal(2, list.Count);
        Assert.Null(list[0].Repeating);
        var next = list[1];
        Assert.NotEqual(list[0].Id, next.Id);
        Assert.Equal(Local(2026, 3, 8, 9), next.DueAt);
        Assert.Equal(ReminderStatus.Scheduled, next.Status);
        Assert.Equal(Daily, next.Repeating);
        Assert.Equal([SessionA, "Run the digest."], new[] { next.SessionID, next.Prompt });
        Assert.True(next.Auto && next.CloseWhenDone);
        Assert.Null(next.LaunchedAt);
        Assert.Null(next.AutomaticRunAt);
        Reminder.FollowSeries(list, due.Plus(2500), Ny);
        Assert.Equal(2, list.Count);
        list[0] = list[0].MarkedDone("agent", "ok", due.Plus(3000));
        Reminder.FollowSeries(list, due.Plus(3000), Ny);
        Assert.Equal(2, list.Count);
    }

    [Fact]
    public void DoneAfterASleepSkipsMissedSlots()
    {
        var woke = Local(2026, 3, 5, 12);
        List<Reminder> list = [Repeating(Local(2026, 3, 1, 9)).Closed(ReminderStatus.Done, "user", woke)];
        Reminder.FollowSeries(list, woke, Ny);
        Assert.Equal([Local(2026, 3, 1, 9), Local(2026, 3, 6, 9)], list.Select(x => x.DueAt));
    }

    [Fact]
    public void ExpiredContinuesDismissedEnds()
    {
        var due = Local(2026, 3, 7, 9);
        List<Reminder> expired = [Repeating(due).Closed(ReminderStatus.Expired, "rule", due)];
        Reminder.FollowSeries(expired, due, Ny);
        Assert.Equal(2, expired.Count);
        List<Reminder> dismissed = [Repeating(due).Closed(ReminderStatus.Dismissed, "user", due)];
        Reminder.FollowSeries(dismissed, due, Ny);
        Assert.Single(dismissed);
    }

    [Fact]
    public void StillOpenMovesToTheLatestSlotOnce()
    {
        var due = Local(2026, 3, 1, 21);
        List<Reminder> list = [Repeating(due) with { HandledAt = due, SeenAt = due.Plus(60) }];
        Assert.False(list[0].NeedsRoll(Local(2026, 3, 2, 20, 59), Ny));
        var woke = Local(2026, 3, 4, 8);
        Assert.True(list[0].NeedsRoll(woke, Ny));
        var pass = Reminder.HandleDue(list, woke, true, calendar: Ny);
        Assert.Equal(list[0].Id, Assert.Single(pass.Runs));
        Assert.Equal(Local(2026, 3, 3, 21), list[0].DueAt);
        Assert.Equal(woke, list[0].HandledAt);
        Assert.Null(list[0].SeenAt);
        Assert.Empty(Reminder.HandleDue(list, woke.Plus(60), true, calendar: Ny).Runs);
    }

    [Fact]
    public void SnoozedOccurrenceIsNotMoved()
    {
        var due = Local(2026, 3, 1, 21);
        var r = Repeating(due).Snoozed(Local(2026, 3, 3, 9), due.Plus(60));
        Assert.False(r.NeedsRoll(Local(2026, 3, 2, 22), Ny));
    }

    [Fact]
    public void FileRoundTripAndBadValue()
    {
        var r = Repeating(T0) with { Repeating = Every(12, Repeat.Unit.H) with { Until = T0.Plus(86_400), Left = 3 } };
        var data = ReminderStore.Encode(new([r]));
        Assert.Equal(r.Repeating, Assert.Single(ReminderStore.Decode(data).Reminders).Repeating);
        var c = r with { Repeating = WithCron("0 9 * * 1-5") };
        var cronData = ReminderStore.Encode(new([c]));
        Assert.Equal(c.Repeating, Assert.Single(ReminderStore.Decode(cronData).Reminders).Repeating);
        var badCron = Encoding.UTF8.GetString(cronData).Replace("0 9 * * 1-5", "0 25 * * *", StringComparison.Ordinal);
        Assert.Null(Read(badCron).Repeating);
        var json = Encoding.UTF8.GetString(data);
        var bad = json.Replace("\"count\" : 12", "\"count\" : 0", StringComparison.Ordinal);
        Assert.NotEqual(json, bad);
        Assert.Null(Read(bad).Repeating);

        static Reminder Read(string text) => Assert.Single(ReminderStore.Decode(Encoding.UTF8.GetBytes(text)).Reminders);
    }

    [Fact]
    public void CronFields()
    {
        var weekdays9 = new Cron("0 9 * * 1-5");
        Assert.Equal(Local(2026, 3, 9, 9), weekdays9.Next(Local(2026, 3, 6, 9), Ny));
        Assert.Equal(Local(2026, 3, 6, 9), weekdays9.Next(Local(2026, 3, 6, 8, 59), Ny));
        Assert.Equal(Local(2026, 3, 6, 9, 15), new Cron("*/15 * * * *").Next(Local(2026, 3, 6, 9, 1), Ny));
        Assert.Equal(Local(2026, 3, 6, 20, 30), new Cron("30 8,20 * * *").Next(Local(2026, 3, 6, 9), Ny));
        Assert.Equal(Local(2026, 7, 1, 0), new Cron("0 0 1 jan,jul *").Next(Local(2026, 3, 6, 9), Ny));
        Assert.Equal(Local(2026, 3, 8, 12), new Cron("0 12 * * sun").Next(Local(2026, 3, 6, 9), Ny));
        Assert.Equal(Local(2026, 3, 8, 12), new Cron("0 12 * * 7").Next(Local(2026, 3, 6, 9), Ny));
        Assert.Equal(Local(2026, 3, 7, 0), new Cron("@daily").Next(Local(2026, 3, 6, 9), Ny));
        Assert.Equal(Local(2026, 3, 3, 0), new Cron("0 0 */2 * *").Next(Local(2026, 3, 1, 1), Ny));
        Assert.Equal(Local(2026, 3, 6, 0), new Cron("0 0 13 * 5").Next(Local(2026, 3, 1, 1), Ny));
        Assert.Equal(Local(2028, 2, 29, 0), new Cron("0 0 29 2 *").Next(Local(2026, 3, 1, 0), Ny));
        Assert.Null(new Cron("0 0 30 2 *").Next(Local(2026, 3, 1, 0), Ny));
        foreach (var bad in new[] { "", "* * * *", "60 * * * *", "* 24 * * *", "* * 0 * *", "* * * 13 *", "* * * * 8", "*/0 * * * *", "5-1 * * * *", "x * * * *", "@often" })
            Assert.Throws<When.Invalid>(() => new Cron(bad));
    }

    [Fact]
    public void CronSkipsTheDSTGap()
    {
        Assert.Equal(Local(2026, 3, 9, 2, 30), new Cron("30 2 * * *").Next(Local(2026, 3, 7, 3), Ny));
    }

    [Fact]
    public void CronSeriesAndLatest()
    {
        var series = WithCron("0 9,21 * * *");
        Assert.Equal(Local(2026, 3, 6, 21), series.Next(Local(2026, 3, 6, 9), Local(2026, 3, 6, 12), Ny));
        Assert.Equal(Local(2026, 3, 6, 9), series.Latest(Local(2026, 3, 1, 21), Local(2026, 3, 6, 12), Ny));
        series = series with { Until = Local(2026, 3, 4, 0) };
        Assert.Equal(Local(2026, 3, 3, 21), series.Latest(Local(2026, 3, 1, 21), Local(2026, 3, 6, 12), Ny));
        Assert.Null(series.Next(Local(2026, 3, 3, 21), Local(2026, 3, 3, 21), Ny));
    }

    [Fact]
    public void TimesAndUntilEndTheSeries()
    {
        var due = Local(2026, 3, 7, 9);
        List<Reminder> list = [(Repeating(due) with { Repeating = Daily with { Left = 1 } }).Closed(ReminderStatus.Done, "user", due)];
        Reminder.FollowSeries(list, due, Ny);
        Assert.Equal(2, list.Count);
        Assert.Equal(0, list[1].Repeating?.Left);
        list[1] = list[1].Closed(ReminderStatus.Done, "user", list[1].DueAt);
        Reminder.FollowSeries(list, list[1].DueAt, Ny);
        Assert.Equal(2, list.Count);

        List<Reminder> ending = [(Repeating(due) with { Repeating = Daily with { Until = Local(2026, 3, 8, 8) } }).Closed(ReminderStatus.Done, "user", due)];
        Reminder.FollowSeries(ending, due, Ny);
        Assert.Single(ending);
    }

    [Fact]
    public void SnoozePastASlotKeepsItsTime()
    {
        var due = Local(2026, 3, 1, 21);
        var r = (Repeating(due) with { HandledAt = due }).Snoozed(Local(2026, 3, 2, 22), due.Plus(60));
        Assert.False(r.NeedsRoll(Local(2026, 3, 2, 22, 1), Ny));
        Assert.True(r.NeedsRoll(Local(2026, 3, 3, 21), Ny));
    }

    [Fact]
    public void CronLatestSearchesBackward()
    {
        var series = WithCron("*/5 * * * *");
        var start = Local(2026, 3, 1, 0);
        var woke = Local(2026, 4, 1, 10, 7);
        Assert.Equal(Local(2026, 4, 1, 10, 5), series.Latest(start, woke, Ny));
        Assert.Null(series.Latest(woke, woke.Plus(60), Ny));
    }
}
