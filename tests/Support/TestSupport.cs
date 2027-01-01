using System.Text;

namespace AgentReminders;

/// <summary>The helpers of the Mac's TestSupport.swift under the same names: `using static AgentReminders.TestSupport;`.</summary>
internal static class TestSupport
{
    /// <summary>Whole seconds: survives ISO 8601 round trips.</summary>
    internal static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
}

/// <summary>Scripted HTTP: `handler` sees every request; `delay` keeps a request in flight.</summary>
internal sealed class FakeTransport(Func<HttpCall, HttpReply> handler, TimeSpan delay = default) : IHttp
{
    private readonly Lock gate = new();
    private readonly List<HttpCall> log = [];

    internal IReadOnlyList<HttpCall> Requests { get { lock (gate) return [.. log]; } }

    public async Task<HttpReply> Send(HttpCall call)
    {
        lock (gate) log.Add(call);
        if (delay > TimeSpan.Zero) await Task.Delay(delay);
        return handler(call);
    }

    internal static HttpReply Reply(int status, string body, params (string Name, string Value)[] headers) => new(status, ValueMap.Of<string, string>(headers), Encoding.UTF8.GetBytes(body));
}
