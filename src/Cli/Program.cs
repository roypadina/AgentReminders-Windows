using System.Diagnostics;
using System.Text;
using AgentReminders;

Console.OutputEncoding = new UTF8Encoding(false);
try
{
    var env = Paths.Environment;
    var home = AppHome.Folder;
    if (args is ["agent-run", var id]) return AgentRun.Run(id);

    var store = new ReminderStore(ReminderStore.DefaultPath, repair: false);
    var result = CLI.Run(args, store, env, DateTimeOffset.UtcNow,
        appRunning: () => AppPresence.Running(home), installed: new TerminalLauncher(store.RunsDirectory!).IsInstalled, settings: () => LaunchSettings.CliSnapshot(),
        version: CliHost.Version(), stdin: CliHost.ReadStdin, launch: CLI.HostLaunch(env), clock: SystemClock.Shared);
    if (result.Output.Length > 0) Console.Out.Write(result.Output + "\n");
    if (result.Error.Length > 0) Console.Error.Write(result.Error + "\n");
    return result.Status;
}
catch (Exception e)
{
    Console.Error.Write($"agent-reminders: {e.GetType().Name}\n");
    return 1;
}

internal static class CliHost
{
    internal static string Version()
    {
        // A development build has the managed program beside the app host. Native builds are a single file.
        var program = Path.Combine(AppContext.BaseDirectory, "agent-reminders.dll");
        if (!File.Exists(program)) program = Environment.ProcessPath ?? program;
        return FileVersionInfo.GetVersionInfo(program).ProductVersion?.Split('+', 2)[0] ?? "";
    }

    internal static byte[] ReadStdin()
    {
        using var stream = Console.OpenStandardInput();
        var limit = Reminder.PromptMaxBytes * 2 + 3;
        var buffer = new byte[limit];
        var count = stream.ReadAtLeast(buffer, limit, false);
        return buffer[..count];
    }
}
