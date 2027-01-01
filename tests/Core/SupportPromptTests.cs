using static AgentReminders.TestSupport;
using static AgentReminders.SupportPromptState;

namespace AgentReminders.Tests;

public sealed class SupportPromptTests
{
    private static bool MayAsk(SupportPromptState s, double day, int acted = 8, string version = "0.7.0") =>
        s.MayAsk(T0.Plus(day * Day), T0, acted, version);

    [Fact]
    public void FirstAskNeedsSevenDaysAndFiveRemindersActedOn()
    {
        var state = new SupportPromptState();
        Assert.False(MayAsk(state, 6.9));
        Assert.False(MayAsk(state, 60, acted: 4));
        Assert.True(MayAsk(state, 7, acted: 5));
    }

    [Fact]
    public void SnoozeHidesFourteenDays()
    {
        var state = new SupportPromptState().Record(Answer.Snooze, T0.Plus(10 * Day), "0.7.0");
        Assert.False(MayAsk(state, 23.9));
        Assert.True(MayAsk(state, 24));
    }

    [Fact]
    public void SupportQuietFor180Days()
    {
        var state = new SupportPromptState().Record(Answer.Support, T0.Plus(10 * Day), "0.7.0");
        Assert.False(MayAsk(state, 189));
        Assert.True(MayAsk(state, 190));
    }

    [Fact]
    public void NeverLastsUntilNextMajorAndNinetyDays()
    {
        var state = new SupportPromptState().Record(Answer.Never, T0.Plus(10 * Day), "0.7.0");
        Assert.False(MayAsk(state, 300, version: "0.9.0"));
        Assert.False(MayAsk(state, 50, version: "1.0.0"));
        Assert.True(MayAsk(state, 100, version: "1.0.0"));
    }

    [Fact]
    public void AtMostThreeAsksPerRolling365Days()
    {
        var state = new SupportPromptState();
        foreach (var day in new[] { 10, 40, 70 }) state = state.RecordShown(T0.Plus(day * Day));
        Assert.False(MayAsk(state, 300));
        Assert.True(MayAsk(state, 376));
    }

    [Fact]
    public void ShownButNeverAnsweredCountsAsASnooze()
    {
        var state = new SupportPromptState().RecordShown(T0.Plus(10 * Day));
        Assert.False(MayAsk(state, 10.1));
        Assert.True(MayAsk(state, 24));
    }

    [Fact]
    public void OldOrPartialStateDecodes()
    {
        Assert.Equal(new SupportPromptState(), FromJson(Json.Parse("{}")));
        var snoozed = FromJson(Json.Parse("""{"snoozedUntil":0}"""));
        Assert.Equal(new DateTimeOffset(2001, 1, 1, 0, 0, 0, TimeSpan.Zero), snoozed.SnoozedUntil);
        Assert.Empty(snoozed.ShownAt);
        Assert.Equal(snoozed, FromJson(snoozed.ToJson()));
    }
}
