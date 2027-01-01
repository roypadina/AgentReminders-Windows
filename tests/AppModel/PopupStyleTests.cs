namespace AgentReminders.Tests;

// Accent contrast against the rendered design system tones belongs to the WPF kit.
public sealed class PopupStyleTests
{
    private static readonly Dictionary<PopupCase, PopupStyle> Defaults = new();

    [Fact]
    public void CaseOfAReminder()
    {
        var now = new Clock().Now;
        var r = new Reminder("0a0b0c0d", "Made up", now.Plus(-60), now, "user");
        Assert.Equal(PopupCase.Due, PopupStyles.Of(r, now));
        Assert.Equal(PopupCase.Returned, PopupStyles.Of(r with { DueAt = now.Plus(-PopupStyles.UnhandledAfter) }, now));
        Assert.Equal(PopupCase.Returned, PopupStyles.Of(r with { DueAt = now.Plus(-3600), SnoozedUntil = now.Plus(-5) }, now));
        Assert.Equal(new[] { PopupStyle.Capsule, PopupStyle.Hairline, PopupStyle.Capsule }, Enum.GetValues<PopupCase>().Select(c => c.Style(Defaults)));
    }

    [Fact]
    public void StylesDecodeLeniently()
    {
        Assert.Empty(PopupStyles.Decode(null));
        Assert.Empty(PopupStyles.Decode(Json.Parse("\"capsule\"")));
        Assert.Empty(PopupStyles.Decode(Json.Parse("""{"due":3}""")));
        var styles = PopupStyles.Decode(Json.Parse("""{"due":"hairline","returned":"island","bogus":"capsule","upcoming":"classic"}"""));
        Assert.Equal(KeyValuePair.Create(PopupCase.Due, PopupStyle.Hairline), Assert.Single(styles));
        Assert.Equal(new[] { PopupStyle.Hairline, PopupStyle.Hairline, PopupStyle.Capsule }, Enum.GetValues<PopupCase>().Select(c => c.Style(styles)));
        Assert.Equal(KeyValuePair.Create(PopupCase.Returned, PopupStyle.Capsule), Assert.Single(PopupStyles.Decode(Json.Parse("""{"returned":"capsule"}"""))));
    }

    [Fact]
    public void RestyleWaitsForThePointer()
    {
        var state = new PopupState(PopupStyle.Capsule) { Pinned = true };
        state.Hold(true, false, false);
        state.SetTarget(PopupStyle.Hairline);
        Assert.Equal(PopupStyle.Capsule, state.Style);
        state.Hold(false, true, false);
        Assert.Equal(PopupStyle.Capsule, state.Style);
        state.Hold(false, false, true);
        Assert.Equal(PopupStyle.Capsule, state.Style);
        Assert.True(state.Pinned);
        state.Hold(false, false, false);
        Assert.Equal(PopupStyle.Hairline, state.Style);
        Assert.False(state.Pinned);
        state.SetTarget(PopupStyle.Capsule);
        Assert.Equal(PopupStyle.Capsule, state.Style);
    }

    [Fact]
    public void Resolve()
    {
        using var store = Fixtures.SampleStore(new Clock());
        var fresh = AlertItem.Due(store.Reminder("1a2b3c4d")!);
        var old = AlertItem.Due(store.Reminder("2b3c4d5e")!);
        Assert.Equal((PopupStyle.Capsule, false), NotificationPanels.Resolve(fresh, store, Defaults));
        Assert.Equal((PopupStyle.Hairline, true), NotificationPanels.Resolve(old, store, Defaults));
        var styles = new Dictionary<PopupCase, PopupStyle> { [PopupCase.Due] = PopupStyle.Hairline, [PopupCase.Returned] = PopupStyle.Capsule };
        Assert.Equal((PopupStyle.Hairline, false), NotificationPanels.Resolve(fresh, store, styles));
        Assert.Equal((PopupStyle.Capsule, true), NotificationPanels.Resolve(old, store, styles));
        store.SetFixtureFailure("1a2b3c4d", new("Made up."));
        Assert.Equal((PopupStyle.Capsule, true), NotificationPanels.Resolve(fresh, store, Defaults));
        Assert.Equal((PopupStyle.Hairline, true), NotificationPanels.Resolve(new(Guid.NewGuid(), NoticeKind.Note), store, styles));
        Assert.Equal((PopupStyle.Hairline, true), NotificationPanels.Resolve(new(Guid.NewGuid(), NoticeKind.Preview, Preview: PopupCase.Returned), store, Defaults));
    }
}
