namespace AgentReminders.Tests;

public sealed class PhoneStoreTests
{
    [Fact]
    public async Task FixtureStoreNeverTouchesTheSecretStore()
    {
        var fakes = new ModelFakes();
        var clock = new Clock();
        var file = new ReminderStore(null);
        using var store = fakes.Store(file, clock, Store.Mode.Fixture, Prefs.Memory((LaunchSettings.Key.NtfyTopic, "reminders")));
        store.Change(null, list => list.AddRange(Fixtures.Reminders(clock.Now).Select(r => r with { Push = true })));
        Assert.True(store.SetPhoneSecret(Store.TokenKey, "tk_1"));
        Assert.True(store.SetPhoneSecret(Store.FallbackKey, "https://ntfy.example/backup"));
        store.Start();
        store.Tick();
        Assert.False(await store.SendTestPush());
        Assert.Equal(0, fakes.SecretCalls);
        Assert.Empty(fakes.Pushes);
        Assert.Equal("tk_1", store.NtfyToken);
    }

    [Fact]
    public void DuplicateDropsHandlingAndLastRun()
    {
        var clock = new Clock();
        using var store = Fixtures.SampleStore(clock);
        var source = store.Reminder("1a2b3c4d")! with { HandledAt = clock.Now, LastRunAt = clock.Now, ExitStatus = 1, DueAt = clock.Now.Plus(3600) };
        var id = Assert.IsType<string>(store.Add(source));
        var added = store.Reminder(id)!;
        Assert.Null(added.HandledAt);
        Assert.Null(added.LastRunAt);
        Assert.Null(added.ExitStatus);
        Assert.NotEqual(source.Id, id);
    }

    [Fact]
    public async Task DueExpiredAndAutomaticResultsSendOneEventEach()
    {
        var clock = new Clock();
        var fakes = new ModelFakes();
        var file = new ReminderStore(null);
        var due = new Reminder("aaaa0001", "Due", clock.Now.Plus(-7200), clock.Now, "user") { Push = true };
        var expired = due with { Id = "aaaa0002", LateRules = [new(3600, LateRule.Kind.Expire)] };
        var automatic = due with { Id = "aaaa0003", Action = ReminderAction.New, Auto = true };
        var notPushed = due with { Id = "aaaa0004", Push = null };
        file.Mutate(data => data.Reminders = [due, expired, automatic, notPushed]);
        using var store = fakes.Store(file, clock, prefs: Prefs.Memory((LaunchSettings.Key.NtfyTopic, "reminders"),
            (LaunchSettings.Key.AllowAutomaticRuns, true)));
        fakes.OnLaunch = (_, _) => Task.FromResult<(string?, string)>(("Failed", ""));
        store.Start();
        await store.AutomaticDrain;
        Assert.Equal(new[] { PhoneKind.Due, PhoneKind.Expired, PhoneKind.Failed }, fakes.Pushes.Select(p => p.Kind));
        Assert.Equal(new[] { due, expired, automatic }.Select(ReminderNotices.Id), fakes.Pushes.Select(p => p.ID));
        store.Tick();
        Assert.Equal(3, fakes.Pushes.Count);
        store.Pause(clock.Now.Plus(600));
        Assert.True(await store.SendTestPush());
        Assert.Equal(PhoneKind.Test, fakes.Pushes[^1].Kind);
        Assert.Null(fakes.Pushes[^1].Reminder);
    }
}
