using System.Text.Json.Nodes;

namespace AgentReminders.Tests;

// The Windows secret seam replaces the Mac's Keychain CLI.
public sealed class NtfyTests : IDisposable
{
    private readonly TestFolder test = new();
    private static Reminder Reminder => new("aaaa0001", "Check the soak", LaunchPlannerTests.Now, LaunchPlannerTests.Now, "user");

    [Fact]
    public void MessageNeverCarriesPrivateText()
    {
        foreach (var action in Enum.GetValues<ReminderAction>())
        foreach (var kind in Enum.GetValues<Ntfy.Event>())
        {
            var r = Reminder with
            {
                Action = action, Cwd = test["private-client", "app"], Prompt = "PROMPT-SECRET", Command = "COMMAND-SECRET",
                ConfigDir = test[".claude-work"], SessionID = LaunchPlannerTests.Session, Notes = "NOTES-SECRET",
                SessionName = "NAME-SECRET", Subject = "SUBJECT-SECRET", OriginCwd = test["origin-folder"],
                OriginSessionID = LaunchPlannerTests.NewId, HandledAt = Reminder.FireAt.AddMinutes(130),
                LateRules = [new(3600, action is ReminderAction.New or ReminderAction.Resume ? LateRule.Kind.Prompt : LateRule.Kind.Command, "RULE-SECRET")],
            };
            var message = Ntfy.For(r, kind, test.Path);
            var payload = Ntfy.Payload(message, "test-topic", "event");
            var sent = string.Join("\n", payload["title"], payload["message"], payload["tags"]);
            foreach (var secret in new[] { "SECRET", test.Path, "private-client", LaunchPlannerTests.Session,
                LaunchPlannerTests.Session[..8], ".claude-work", LaunchPlannerTests.NewId, "origin-folder" })
                Assert.DoesNotContain(secret, sent);
            Assert.Equal("Agent Reminders · Check the soak", Json.Text(payload["title"]));
            Assert.Equal("agent-reminders", Json.List(payload["tags"], Json.Text)[0]);
            Assert.Contains("Late by 2h 10m · rule: ", message.Body);
            if (action != ReminderAction.Remind) Assert.Contains(" · app", message.Body);
        }
        Assert.Equal("Run a command · work", Ntfy.For(Reminder with { Action = ReminderAction.Command, Cwd = test["work"] }, Ntfy.Event.Due, test.Path).Body);
        Assert.Equal("Reminder", Ntfy.For(Reminder, Ntfy.Event.Due, test.Path).Body);
        Assert.Equal("New Claude session", Ntfy.For(Reminder with { Action = ReminderAction.New, Cwd = "~" }, Ntfy.Event.Due, test.Path).Body);
    }

    [Fact]
    public void PrioritiesAndNoHostName()
    {
        Assert.Equal([3, 3, 4, 2], Enum.GetValues<Ntfy.Event>().Select(kind => Ntfy.For(Reminder, kind, test.Path).Priority));
        Assert.Equal(4, new Ntfy.Message("t", "b", 5, [], "f").Priority);
        foreach (var kind in Enum.GetValues<Ntfy.Event>())
        {
            var payload = Ntfy.Payload(Ntfy.For(Reminder, kind, test.Path), "test-topic", "event");
            Assert.Contains("\nsender: agent-reminders@pc\n", Json.Text(payload["message"]));
            Assert.DoesNotContain(Environment.MachineName.Split('.')[0], Json.Text(payload["message"]));
            Assert.EndsWith("\nlog: agent-reminders.log", Json.Text(payload["message"]));
        }
    }

    [Fact]
    public async Task PublishWithToken()
    {
        var http = new FakeHttp(200);
        List<string> logs = [];
        var config = new NtfyConfig("https://first.example.test", "private-topic", "made-up-token", "");
        Assert.True(await Ntfy.Send(Ntfy.For(Reminder, Ntfy.Event.Due, test.Path), config, http, LaunchPlannerTests.Now, logs.Add));
        var call = Assert.Single(http.Calls);
        Assert.Equal("POST", call.Method);
        Assert.Equal("https://first.example.test", call.Url);
        Assert.Equal("Bearer made-up-token", call.Header("Authorization"));
        Assert.Equal("application/json", call.Header("Content-Type"));
        Assert.Equal(15, call.TimeLimit);
        var sent = Json.Object(Json.Parse(call.Body!));
        Assert.Equal("private-topic", Json.Text(sent["topic"]));
        Assert.Equal(["agent-reminders", "alarm_clock"], Json.List(sent["tags"], Json.Text));
        var content = Json.Text(sent["message"]);
        Assert.StartsWith("Reminder\n\nsender: agent-reminders@pc\nflow: reminder-due\nevent: ", content);
        var eventPrefix = Ntfy.EventID(LaunchPlannerTests.Now)[..15];
        Assert.Contains(eventPrefix, content);
        Assert.StartsWith("event=" + eventPrefix, Assert.Single(logs));
        Assert.DoesNotContain("private-topic", logs[0]);
        Assert.DoesNotContain("made-up-token", logs[0]);
        Assert.DoesNotContain(Reminder.Title, logs[0]);
    }

    [Fact]
    public async Task FallbackOnFailureWithoutToken()
    {
        var http = new FakeHttp(500, 200);
        var config = new NtfyConfig("https://first.example.test", "topic-a", "made-up-token", "https://fallback.example.test:8443/other/topic-b");
        var message = Ntfy.For(Reminder, Ntfy.Event.Failed, test.Path);
        Assert.True(await Ntfy.Send(message, config, http, log: _ => { }));
        Assert.Equal(2, http.Calls.Count);
        var fallback = http.Calls[1];
        Assert.Equal("https://fallback.example.test:8443", fallback.Url);
        Assert.Null(fallback.Header("Authorization"));
        Assert.Equal("topic-b", Json.Text(Json.Parse(fallback.Body!).At("topic")));
        Assert.Equal(Json.Text(Json.Parse(http.Calls[0].Body!).At("message")), Json.Text(Json.Parse(fallback.Body!).At("message")));
        Assert.Null(Ntfy.FallbackTarget("https://fallback.example.test/"));
        Assert.Null(Ntfy.FallbackTarget("not a URL"));
        var failed = new FakeHttp(500);
        Assert.False(await Ntfy.Send(message, config with { FallbackURL = "" }, failed, log: _ => { }));
        Assert.Single(failed.Calls);
    }

    [Fact]
    public void SendDecisionAndOldFilesDecode()
    {
        var r = Reminder;
        Assert.False(new LaunchSettings().Pushes(r));
        var settings = new LaunchSettings { NtfyTopic = "example" };
        Assert.False(settings.Pushes(r));
        Assert.True(settings.Pushes(r with { Push = true }));
        Assert.False(settings.Pushes(r with { Push = false }));
        Assert.False((settings with { NtfyServer = "invalid" }).Pushes(r with { Push = true }));
        var read = new LaunchSettings(Json.Object(Json.Parse("""{"pushToPhone":true,"ntfyTopic":"x","ntfyServer":""}""")));
        Assert.Equal("https://ntfy.sh", read.NtfyServer);
        Assert.True(read.PhoneReady);
        Assert.False(read.Pushes(r));
        Assert.True(read.Pushes(r with { Push = true }));
        var old = """{"version":1,"reminders":[{"id":"aaaa0001","title":"Old","dueAt":"2027-01-15T08:00:00Z"}]}""";
        Assert.Null(Assert.Single(ReminderFile.FromJson(Json.Parse(old)).Reminders).Push);
        Assert.False(Reminder.FromJson((r with { Push = false }).ToJson()).Push);
    }

    [Fact]
    public void SecretStoreSeamUsesBothNames()
    {
        var store = new MemorySecrets();
        Assert.Equal("", NtfyConfig.Read(new(), store).Token);
        Assert.True(store.Set("ntfy-token", "made-up-token"));
        Assert.True(store.Set("ntfy-fallback", "https://fallback.example.test/topic-b"));
        var config = NtfyConfig.Read(new() { NtfyServer = "https://first.example.test", NtfyTopic = "topic-a" }, store);
        Assert.Equal("made-up-token", config.Token);
        Assert.Equal("https://fallback.example.test/topic-b", config.FallbackURL);
        Assert.DoesNotContain(config.Token, config.ToString());
        Assert.DoesNotContain(config.FallbackURL, config.ToString());
        Assert.True(store.Set("ntfy-token", ""));
        Assert.Equal("", NtfyConfig.Read(new(), store).Token);
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<string, string> values = [];
        public string Get(string name) => values.GetValueOrDefault(name, "");
        public bool Set(string name, string value)
        {
            if (value.Length == 0) values.Remove(name);
            else values[name] = value;
            return true;
        }
    }

    private sealed class FakeHttp(params int[] statuses) : IHttp
    {
        internal List<HttpCall> Calls { get; } = [];
        public Task<HttpReply> Send(HttpCall call)
        {
            Calls.Add(call);
            return Task.FromResult(new HttpReply(statuses[Calls.Count - 1], [], """{"id":"ABC123ABC123"}"""u8.ToArray()));
        }
    }

    public void Dispose() => test.Dispose();

    [Fact]
    public void FallbackOnAnIPv6Address() => Assert.Equal(("https://[::1]:8443", "topic"), Ntfy.FallbackTarget("https://[::1]:8443/topic"));
}
