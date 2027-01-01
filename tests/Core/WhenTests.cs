using System.Globalization;
using static AgentReminders.TestSupport;

namespace AgentReminders.Tests;

public sealed class WhenTests
{
    private static readonly TimeZoneInfo Ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute) =>
        Dates.FromWall(new(year, month, day, hour, minute, 0), Ny);

    [Fact]
    public void Durations()
    {
        Assert.Equal(5400, When.Duration("90m"));
        Assert.Equal(10_800, When.Duration("3h"));
        Assert.Equal(259_200, When.Duration("3d"));
        Assert.Equal(604_800, When.Duration("1w"));
        Assert.Equal(129_600, When.Duration("1d12h"));
        Assert.Equal(60, When.Duration("1m"));
        Assert.Equal(366 * 86_400, When.Duration("366d"));
        foreach (var bad in new[] { "", "0m", "367d", "53w", "3", "d3", "3x", "3d 2h", "-3d", "3.5h", "1d12" })
            Assert.Throws<When.Invalid>(() => When.Duration(bad));
    }

    [Fact]
    public void AtForms()
    {
        var now = Local(2026, 12, 9, 14, 5);
        Assert.Equal(Local(2026, 12, 12, 9, 30), When.Date("2026-12-12 09:30", now, Ny));
        Assert.Equal(Local(2026, 12, 12, 9, 0), When.Date("2026-12-12", now, Ny));
        Assert.Equal(Local(2026, 12, 9, 15, 0), When.Date("15:00", now, Ny));
        Assert.Equal(Local(2026, 12, 10, 9, 0), When.Date("09:00", now, Ny));
        var expected = DateTimeOffset.FromUnixTimeSeconds(1_797_058_800);
        Assert.Equal(expected, When.Date("2026-12-12T07:00:00Z", now, Ny));
        Assert.Equal(expected, When.Date("2026-12-12T09:00:00+02:00", now, Ny));
    }

    [Fact]
    public void AtRefusesPastAndNonsense()
    {
        var now = Local(2026, 12, 9, 14, 5);
        foreach (var bad in new[] { "2026-12-09 14:05", "2026-12-08", "2025-01-01T00:00:00Z", "2026-02-30", "2026-12-12 24:00",
            "25:00", "tomorrow", "in 3 days", "2026-12-12T07:00:00", "12/12/2026" })
            Assert.Throws<When.Invalid>(() => When.Date(bad, now, Ny));
    }

    [Fact]
    public void FiresIn()
    {
        Assert.Equal("2d 23h", When.FiresIn(T0.Plus(2 * 86_400 + 23 * 3600), T0));
        Assert.Equal("3d", When.FiresIn(T0.Plus(3 * 86_400), T0));
        Assert.Equal("5h 10m", When.FiresIn(T0.Plus(5 * 3600 + 600), T0));
        Assert.Equal("1h", When.FiresIn(T0.Plus(3600), T0));
        Assert.Equal("45m", When.FiresIn(T0.Plus(45 * 60 + 10), T0));
        Assert.Equal("now", When.FiresIn(T0.Plus(20), T0));
        Assert.Equal("now", When.FiresIn(T0.Plus(-600), T0));
    }

    [Fact]
    public void SnoozeOptionsAtDayEdges()
    {
        var late = Local(2026, 12, 31, 23, 55);
        Assert.Equal(Local(2027, 1, 1, 0, 5), Remind.Option.Minutes10.Date(late, Ny));
        Assert.Equal(Local(2027, 1, 1, 9, 0), Remind.Option.Tomorrow.Date(late, Ny));
        var early = Local(2026, 12, 10, 0, 30);
        Assert.Equal(Local(2026, 12, 11, 9, 0), Remind.Option.Tomorrow.Date(early, Ny));
        Assert.Equal(Local(2026, 12, 13, 9, 0), Remind.Option.Days3.Date(early, Ny));
        Assert.Equal(Local(2026, 12, 17, 9, 0), Remind.Option.Week.Date(early, Ny));
    }

    [Fact]
    public void SnoozeOptionsAcrossDST()
    {
        var spring = Local(2026, 3, 7, 20, 0);
        var tomorrow = Remind.Option.Tomorrow.Date(spring, Ny);
        Assert.Equal(Local(2026, 3, 8, 9, 0), tomorrow);
        Assert.Equal(12 * 3600, tomorrow.Since(spring));
        Assert.Equal(spring.Plus(3 * 3600), Remind.Option.Hours3.Date(spring, Ny));
        var fall = Local(2026, 10, 31, 20, 0);
        Assert.Equal(Local(2026, 11, 1, 9, 0), Remind.Option.Tomorrow.Date(fall, Ny));
        Assert.Equal(Local(2026, 11, 7, 9, 0), Remind.Option.Week.Date(fall, Ny));
    }

    [Fact]
    public void OptionLists()
    {
        Assert.Equal(["10 Minutes", "1 Hour", "3 Hours", "Tomorrow at 9:00"], Remind.Snooze.Select(x => x.Title()));
        Assert.Equal([Remind.Option.Hour1, Remind.Option.Tomorrow, Remind.Option.Days3, Remind.Option.Week], Remind.Quick.AsEnumerable());
    }

    [Fact]
    public void Label()
    {
        var now = Local(2026, 12, 9, 14, 5);
        var us = CultureInfo.GetCultureInfo("en-US");
        var gb = CultureInfo.GetCultureInfo("en-GB");
        string LabelAt(int day, int hour, CultureInfo locale) => Remind.Label(Local(2026, 12, day, hour, 0), now, Ny, locale);
        Assert.Equal("Today, 3:00\u202FPM", LabelAt(9, 15, us));
        Assert.Equal("Tomorrow, 9:00\u202FAM", LabelAt(10, 9, us));
        Assert.Equal("Mon, 9:00\u202FAM", LabelAt(14, 9, us));
        Assert.Equal("Dec 24, 9:00\u202FAM", LabelAt(24, 9, us));
        Assert.Equal("Today, 14:00", LabelAt(9, 14, gb));
        Assert.Equal("Tomorrow, 09:00", LabelAt(10, 9, gb));
        Assert.Equal("Mon, 09:00", LabelAt(14, 9, gb));
        Assert.Equal("24 Dec, 09:00", LabelAt(24, 9, gb));
        Assert.Equal("Wed, Dec 9 at 2:05\u202FPM", Remind.Formatted(now, Ny, us));
        Assert.Equal("Wed 9 Dec at 14:05", Remind.Formatted(now, Ny, gb));
    }

    // These UTC instants were checked against Foundation's Calendar with .gregorian and each named zone.
    [Theory]
    [InlineData("America/New_York", "2026-03-08", "2026-03-08T07:00:00Z", "2026-11-01", "01:30", "2026-11-01T05:30:00Z")]
    [InlineData("Europe/Berlin", "2026-03-29", "2026-03-29T01:00:00Z", "2026-10-25", "02:30", "2026-10-25T00:30:00Z")]
    public void FoundationMatchingAtBothTransitions(string zone, string spring, string gapEnd, string fall, string repeatedTime, string firstTime)
    {
        var calendar = TimeZoneInfo.FindSystemTimeZoneById(zone);
        var end = Dates.ParseIso(gapEnd)!.Value;
        var first = Dates.ParseIso(firstTime)!.Value;
        var second = first.Plus(3600);
        var nextDay = second.Plus(86_400);
        var daily = new Repeat(Repeat.Every("1d"));
        var beforeGap = end.Plus(-86_400 + 1800);
        var afterGap = end.Plus(86_400 - 1800);

        Assert.Equal(end.Plus(1800), When.Date(spring + " 02:30", beforeGap, calendar));
        Assert.Equal(end, When.Date("02:30", beforeGap, calendar));
        Assert.Equal(afterGap, When.Date("02:30", end, calendar));
        Assert.Equal(end.Plus(1800), daily.Next(beforeGap, beforeGap, calendar));
        Assert.Equal(afterGap, daily.Next(beforeGap, end.Plus(1800), calendar));
        Assert.Equal(afterGap, new Cron("30 2 * * *").Next(beforeGap, calendar));

        Assert.Equal(first, When.Date(fall + " " + repeatedTime, first.Plus(-1), calendar));
        Assert.Equal(first, When.Date(repeatedTime, first.Plus(-1), calendar));
        Assert.Equal(nextDay, When.Date(repeatedTime, first, calendar));
        Assert.Equal(second, When.Date(repeatedTime, first.Plus(1), calendar));
        Assert.Equal(second, When.Date(repeatedTime, second.Plus(-1), calendar));
        Assert.Equal(nextDay, When.Date(repeatedTime, second, calendar));
        Assert.Equal(first, daily.Next(first.Plus(-86_400), first.Plus(-86_400), calendar));
        var cron = new Cron($"30 {repeatedTime[..2]} * * *");
        Assert.Equal(first, cron.Next(first.Plus(-1), calendar));
        Assert.Equal(nextDay, cron.Next(first, calendar));
        Assert.Equal(first, cron.Previous(second, calendar));
    }
}
