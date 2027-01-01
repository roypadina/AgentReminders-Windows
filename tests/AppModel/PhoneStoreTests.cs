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
    public async Task PhoneSecretsFollowTheServerAcrossRestartIncludingLegacyFiles()
    {
        const string first = "https://first.example.test";
        const string second = "https://second.example.test";
        var clock = new Clock();
        var transport = new ModelFakes();
        var prefs = Prefs.Memory((LaunchSettings.Key.NtfyServer, first), (LaunchSettings.Key.NtfyTopic, "made-up"));
        var secrets = new StoredSecrets();
        secrets.Set(Store.TokenKey, "sample-token");
        secrets.Set(Store.FallbackKey, "https://fallback.example.test/made-up");

        using (var store = new Store(new(null), Store.Mode.App, false, prefs, clock, phone: transport, secrets: secrets))
        {
            Assert.True(await store.SendTestPush());
            Assert.Equal("sample-token", transport.Pushes[^1].Token);
            Assert.True(store.SetPreference(LaunchSettings.Key.NtfyServer, second));
            Assert.Equal(first, store.PhoneSecretServer(Store.TokenKey));
            Assert.Equal(first, store.PhoneSecretServer(Store.FallbackKey));
            Assert.True(await store.SendTestPush());
            Assert.Empty(transport.Pushes[^1].Token);
            Assert.Empty(transport.Pushes[^1].FallbackURL);
        }

        using var reopened = new Store(new(null), Store.Mode.App, false, prefs, clock, phone: transport, secrets: secrets);
        Assert.True(await reopened.SendTestPush());
        Assert.Empty(transport.Pushes[^1].Token);
        Assert.Empty(transport.Pushes[^1].FallbackURL);
        Assert.True(reopened.SetPreference(LaunchSettings.Key.NtfyServer, first));
        Assert.True(await reopened.SendTestPush());
        Assert.Equal("sample-token", transport.Pushes[^1].Token);
        Assert.Equal("https://fallback.example.test/made-up", transport.Pushes[^1].FallbackURL);
        Assert.True(reopened.SetPhoneSecret(Store.TokenKey, "updated-token"));
        Assert.Equal("updated-token", reopened.NtfyToken);
    }

    [Fact]
    public async Task ServerChangeWaitsForLegacySecretToBePinned()
    {
        const string first = "https://first.example.test";
        const string second = "https://second.example.test";
        var prefs = Prefs.Memory((LaunchSettings.Key.NtfyServer, first), (LaunchSettings.Key.NtfyTopic, "made-up"));
        var secrets = new StoredSecrets();
        secrets.Set(Store.TokenKey, "legacy-sample-token");
        secrets.RejectWrites = true;
        var transport = new ModelFakes();
        using var store = new Store(new(null), Store.Mode.App, false, prefs, new Clock(), phone: transport, secrets: secrets);
        Assert.False(store.SetPreference(LaunchSettings.Key.NtfyServer, second));
        Assert.Equal(first, store.Settings.NtfyServer);
        Assert.True(await store.SendTestPush());
        Assert.Equal("legacy-sample-token", transport.Pushes[^1].Token);
        secrets.RejectWrites = false;
        Assert.True(store.SetPreference(LaunchSettings.Key.NtfyServer, second));
        Assert.True(await store.SendTestPush());
        Assert.Empty(transport.Pushes[^1].Token);
    }

    private sealed class StoredSecrets : ISecretStore
    {
        private readonly Dictionary<string, string> values = [];
        internal bool RejectWrites { get; set; }
        public string Get(string name) => values.GetValueOrDefault(name, "");
        public bool Set(string name, string value)
        {
            if (RejectWrites) return false;
            values[name] = value;
            return true;
        }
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

    [Theory]
    [InlineData(false, "off")]
    [InlineData(true, "off")]
    [InlineData(false, "deleted")]
    [InlineData(true, "deleted")]
    [InlineData(false, "on")]
    [InlineData(true, "on")]
    public async Task ChangedRunHonorsTheCurrentPhoneFlag(bool failed, string change)
    {
        var clock = new Clock();
        var row = new Reminder("abcd0001", "Sample reminder", clock.Now, clock.Now, "user")
        { Action = ReminderAction.New, Auto = true, Prompt = "Original prompt", Push = true };
        var file = new ReminderStore(null, lockWait: TimeSpan.Zero);
        file.Mutate(data => data.Reminders = [row]);
        var release = new TaskCompletionSource<(string?, string)>();
        var fakes = new ModelFakes { OnLaunch = (_, _) => release.Task };
        var prefs = Prefs.Memory((LaunchSettings.Key.AllowAutomaticRuns, true));
        prefs.Set(LaunchSettings.Key.NtfyTopic, "test-topic");
        using var store = fakes.Store(file, clock, prefs: prefs);
        store.Start();
        file.Mutate(data => data.Reminders = change == "deleted" ? [] : [row with
        {
            Prompt = "New prompt", Push = change == "on", HandledAt = clock.Now,
        }]);
        release.SetResult((failed ? "Test failure" : null, ""));
        await store.AutomaticDrain.WaitAsync(TimeSpan.FromSeconds(3));
        if (change == "on")
        {
            var push = Assert.Single(fakes.Pushes);
            Assert.Equal(failed ? PhoneKind.Failed : PhoneKind.Ran, push.Kind);
            Assert.Equal(row.Prompt, push.Reminder?.Prompt);
        }
        else Assert.DoesNotContain(fakes.Pushes, p => p.Kind is PhoneKind.Ran or PhoneKind.Failed);
    }
}
