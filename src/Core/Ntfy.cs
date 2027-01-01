using System.Globalization;
using System.Text.Json.Nodes;

namespace AgentReminders;

internal sealed record NtfyConfig(string Server, string Topic, string Token, string FallbackURL)
{
    internal const string TokenName = "ntfy-token", FallbackName = "ntfy-fallback";

    internal static NtfyConfig Read(LaunchSettings settings, ISecretStore secrets) =>
        new(settings.NtfyServer, settings.NtfyTopic, secrets.Get(TokenName), secrets.Get(FallbackName));

    // Config may hold two credentials.
    public override string ToString() => nameof(NtfyConfig);
}

internal static class Ntfy
{
    internal enum Event { Due, Ran, Failed, Expired }

    internal sealed record Message(string Title, string Body, int Priority, ValueList<string> Tags, string Flow)
    {
        internal int Priority { get; init; } = Math.Min(Priority, 4);
    }

    /// <summary>Public topics get the title, action, folder's name, and how late it was. The home folder's name is private.</summary>
    internal static Message For(Reminder reminder, Event what, string? home = null)
    {
        home ??= Paths.Home(Paths.Environment);
        var r = reminder.Effective;
        var action = r.Action switch
        {
            ReminderAction.Resume => $"Resume {r.Agent.Title()} session",
            ReminderAction.New => $"New {r.Agent.Title()} session",
            ReminderAction.Command => "Run a command",
            _ => "Reminder",
        };
        if (r.Cwd is { Length: > 0 } cwd && r.Action != ReminderAction.Remind
            && !IsHome(cwd, home) && Paths.Parts(cwd).LastOrDefault() is { } folder && !folder.EndsWith(':'))
            action += $" · {folder}";

        var body = what switch
        {
            Event.Ran => "Ran automatically: " + action,
            Event.Failed => "Automatic run failed: " + action,
            Event.Expired => "Expired by its late rule: " + action,
            _ => action,
        };
        if (reminder.Lateness is >= 60 and var late)
        {
            body += $"\nLate by {When.FiresIn(DateTimeOffset.UnixEpoch.Plus(late), DateTimeOffset.UnixEpoch)}";
            if (reminder.AppliedRule is { } rule) body += $" · rule: {rule.Summary}";
        }
        var (priority, tag, flow) = what switch
        {
            Event.Ran => (3, "white_check_mark", "automatic-run"),
            Event.Failed => (4, "warning", "automatic-run"),
            Event.Expired => (2, "hourglass", "reminder-expired"),
            _ => (3, "alarm_clock", "reminder-due"),
        };
        return new($"Agent Reminders · {reminder.Title}", body, priority, [tag], flow);
    }

    private static bool IsHome(string cwd, string home)
    {
        var expanded = LaunchPlanner.Expand(cwd, home);
        if (Paths.Same(expanded, home)) return true;
        if (!Paths.IsAbsolute(expanded)) return false;
        try { return Paths.Same(AppHome.Resolved(expanded), AppHome.Resolved(home)); }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return false; }
    }

    internal static async Task<bool> Send(Message message, NtfyConfig config, IHttp? http = null, DateTimeOffset? now = null,
        string? host = null, Action<string>? log = null)
    {
        http ??= WebHttp.Shared;
        log ??= text => EventLog.Info("ntfy", text);
        var id = EventID(now ?? DateTimeOffset.Now);
        if (config.Topic.Length > 0 && Target(config.Server) is not null &&
            await Post(message, config.Server, config.Topic, config.Token, id, "primary", host, http, log))
            return true;
        return FallbackTarget(config.FallbackURL) is { } fallback &&
            await Post(message, fallback.Root, fallback.Topic, "", id, "fallback", host, http, log);
    }

    internal static JsonObject Payload(Message message, string topic, string id, string? host = null) =>
        Json.Object(("topic", topic), ("title", message.Title), ("message", message.Body + Footer(message.Flow, id, host)),
            ("priority", message.Priority), ("tags", Json.Array(new[] { "agent-reminders" }.Concat(message.Tags))));

    internal static string Footer(string flow, string id, string? host = null)
    {
        var shortHost = (host ?? Environment.MachineName).Split('.', 2)[0];
        return $"\n\nsender: agent-reminders@{shortHost}\nflow: {flow}\nevent: {id}\nlog: agent-reminders.log";
    }

    internal static string EventID(DateTimeOffset now) =>
        $"{now.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Random.Shared.Next(0x10000):x4}";

    internal static (string Root, string Topic)? FallbackTarget(string text)
    {
        if (Target(text) is not { } url) return null;
        var path = url.AbsolutePath.TrimEnd('/');
        if (path.Length == 0) return null;
        var topic = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
        return (url.GetLeftPart(UriPartial.Authority), topic);
    }

    private static Uri? Target(string text) => Uri.TryCreate(text, UriKind.Absolute, out var url)
        && url.Scheme is "https" or "http" && url.Host.Length > 0 && url.UserInfo.Length == 0 ? url : null;

    private static async Task<bool> Post(Message message, string url, string topic, string token, string id, string target,
        string? host, IHttp http, Action<string> log)
    {
        var request = new HttpCall("POST", url, [], Json.Bytes(Payload(message, topic, id, host), JsonStyle.Compact), 15)
            .With("Content-Type", "application/json");
        if (token.Length > 0) request = request.With("Authorization", $"Bearer {token}");
        HttpReply? reply;
        try { reply = await http.Send(request); }
        catch (Exception e) when (e is OfflineException or HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or ArgumentException)
        { reply = null; }
        var remote = reply is null ? null : Json.AsText(Json.TryParse(reply.Body).At("id"));
        // Don't put a topic, credential or arbitrary server text in the app log.
        if (remote is null || remote.Length != 12 || !remote.All(char.IsAsciiLetterOrDigit) || remote == topic || remote == token) remote = "-";
        log($"event={id} topic={target} http={reply?.Status.ToString(CultureInfo.InvariantCulture) ?? "timeout"} id={remote}");
        return reply?.IsOk == true;
    }
}
