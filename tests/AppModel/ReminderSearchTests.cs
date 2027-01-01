namespace AgentReminders.Tests;

public sealed class ReminderSearchTests
{
    private readonly ValueList<Reminder> all = Fixtures.Reminders(new Clock().Now);
    private string[] IDs(string query) => all.Where(r => ReminderSearch.Matches(r, query)).Select(r => r.Id).ToArray();

    [Fact]
    public void Words()
    {
        Assert.Equal(new[] { "1a2b3c4d", "7a3c9eb2" }, IDs("DEPLOY soak"));
        Assert.Equal("4d5e6f70", Assert.Single(IDs("db-migration-review")));
        Assert.Equal("4d5e6f70", Assert.Single(IDs("orders table")));
        Assert.Equal("4d5e6f70", Assert.Single(IDs("7d2e9b40")));
        Assert.Equal("2b3c4d5e", Assert.Single(IDs("codex")));
        Assert.Equal("3c4d5e6f", Assert.Single(IDs("wiki")));
        Assert.Equal(all.Count, IDs("").Length);
    }

    [Fact]
    public void Tokens()
    {
        Assert.Equal("4d5e6f70", Assert.Single(IDs($"session:{Fixtures.SessionB}")));
        Assert.Equal("4d5e6f70", Assert.Single(IDs("session:7d2e9b40")));
        Assert.Equal(new[] { "1a2b3c4d", "4d5e6f70", "7a3c9eb2" }, IDs("folder:~/Code/app"));
        Assert.Equal("7a3c9eb2", Assert.Single(IDs("folder:~/Code/app nightly")));
        Assert.Empty(IDs("folder:\"~/My Code\""));
        Assert.Empty(IDs("session:"));
        Assert.Empty(IDs("session:7D2E9B40"));
        Assert.Equal(new[] { "1a2b3c4d", "7a3c9eb2" }, IDs($"session:{Fixtures.SessionA}"));
        var hasSpace = all[0] with { Cwd = "~/My Code" };
        Assert.True(ReminderSearch.Matches(hasSpace, "folder:\"~/My Code\" soak"));
    }

    [Fact]
    public void HeaderToken()
    {
        var resume = Assert.Single(all, r => r.Id == "1a2b3c4d");
        Assert.Equal($"session:{Fixtures.SessionA}", ReminderSearch.Token(resume, MainGroup.Session)?.Query);
        Assert.Equal("folder:~/Code/app", ReminderSearch.Token(resume, MainGroup.Folder)?.Query);
        var remind = Assert.Single(all, r => r.Id == "3c4d5e6f");
        Assert.Null(ReminderSearch.Token(remind, MainGroup.Session));
    }

    [Fact]
    public void FiltersGroupsAndRevealPruneSelection()
    {
        using var store = Fixtures.SampleStore(new Clock());
        var main = store.Main;
        Assert.Equal(MainFilter.Due, main.Current(store));
        Assert.Equal(4, Assert.Single(main.Filters(store), f => f.Filter == MainFilter.Due).Count);
        main.SetGroup(store, MainGroup.Session);
        Assert.Equal("deploy-soak", main.Sections(store)[^1].Title);
        store.Selection.Add("1a2b3c4d");
        main.SetSearch(store, "wiki");
        Assert.Empty(store.Selection);
        store.Reveal("7a3c9eb2");
        Assert.Equal("7a3c9eb2", Assert.Single(store.Selection));
        Assert.Empty(main.Search);
        Assert.Equal(MainFilter.Upcoming, main.Current(store));
        Assert.Contains(main.Sections(store), group => group.Token?.Query == $"session:{Fixtures.SessionA}");
    }
}
