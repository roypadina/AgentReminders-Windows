namespace AgentReminders.Tests;

public sealed class PopupPrefsStoreTests
{
    [Fact]
    public void PanelDueFollowsShowSettings()
    {
        var clock = new Clock();
        using var store = Fixtures.EmptyStore(clock);
        var claude = new Reminder("aaaa0001", "Claude one", clock.Now.Plus(-60), clock.Now, "user") { OriginAgent = AgentKind.Claude };
        var mine = claude with { Id = "aaaa0002", Title = "Mine", OriginAgent = null };
        var seen = mine with { Id = "aaaa0003", Title = "Seen", SeenAt = clock.Now };
        store.Change(null, list => list.AddRange([claude, mine, seen]));
        Assert.Equal(new[] { claude.Id, mine.Id }, store.PanelDue.Select(r => r.Id));
        store.PopupPrefs = new PopupPrefs().Set(PopupPrefs.Kind.Due, AgentKind.Claude, false);
        Assert.Equal(mine.Id, Assert.Single(store.PanelDue).Id);
        store.PopupPrefs = new PopupPrefs().Set(PopupPrefs.Kind.Due, null, false);
        Assert.Empty(store.PanelDue);
        store.SetFixtureFailure(claude.Id, new("boom"));
        store.SetFixtureFailure(seen.Id, new("boom"));
        Assert.Equal(new[] { claude.Id, seen.Id }, store.PanelDue.Select(r => r.Id));
    }
}
