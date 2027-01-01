using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace AgentReminders;

/// <summary>The helpers of the Mac's TestSupport.swift under the same names: `using static AgentReminders.TestSupport;`.</summary>
internal static class TestSupport
{
    /// <summary>Whole seconds: survives ISO 8601 round trips.</summary>
    internal static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    /// <summary>What an agent's sandbox does to the folder: reading works, writing and new files are denied. Until disposed.</summary>
    internal static IDisposable NoWriting(string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            var files = Directory.GetFiles(folder);
            foreach (var file in files) File.SetUnixFileMode(file, UnixFileMode.UserRead);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return new Undo(() =>
            {
                if (OperatingSystem.IsWindows()) return;
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                foreach (var file in files) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            });
        }
        var info = new DirectoryInfo(folder);
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.Write,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Deny);
        var rights = info.GetAccessControl();
        rights.AddAccessRule(rule);
        info.SetAccessControl(rights);
        return new Undo(() =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var now = info.GetAccessControl();
            now.RemoveAccessRuleSpecific(rule);
            info.SetAccessControl(now);
        });
    }

    private sealed class Undo(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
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
