using System.Windows;
using PadinaKit;

namespace AgentReminders.App;

internal static class Program
{
    internal const string Quit = "--quit", Background = "--background", Cleanup = "--cleanup", InstallUpdate = "--install-update";
    private const string UpdatedFrom = "--updated-from", UpdateFailed = "--update-failed";

    [STAThread]
    private static int Main(string[] args)
    {
        var first = Message(args);
        try
        {
            if (args is [Cleanup]) return CleanUp.Run();
            var name = AppPresence.Name(AppHome.Folder);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var host = new AppHost(app, first);
            // SingleInstance supplies the user and Local namespace. The CLI also needs the exact presence name.
            using var claim = SingleInstance.Claim(name[@"Local\".Length..], first,
                message => app.Dispatcher.BeginInvoke(() => host.Receive(message)));
            if (claim is null || first == Quit) return 0;
            using var presence = new Mutex(false, name);
            host.Ending = claim.StopTaking;
            app.Startup += (_, _) => host.Start();
            try { return app.Run(); }
            finally { host.Stop(); }
        }
        catch (Exception error)
        {
            StartupError(first, error);
            return 1;
        }
    }

    internal static void StartupError(string first, Exception error)
    {
        EventLog.Error("app", "could not start", error);
        // The installer watches the exit code to decide whether to roll back.
        if (first != Quit && Outcome(first) is null)
            MessageBox.Show($"Agent Reminders could not start.\n\n{error.Message}", AppLook.Name, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    internal static string Message(string[] args) => args switch
    {
        [Quit] or [Background] or [InstallUpdate] => args[0],
        [UpdatedFrom or UpdateFailed, _] or [UpdatedFrom or UpdateFailed, _, Background]
            when UpdateOutcome.From(args) is not null => string.Join(' ', args),
        _ => "",
    };

    internal static UpdateOutcome? Outcome(string message) =>
        message.Split(' ') is [UpdatedFrom or UpdateFailed, ..] words && Message(words) == message ? UpdateOutcome.From(words) : null;

    internal static bool IsSilent(string message) => message == Background ||
        (Outcome(message) is not null && message.EndsWith(' ' + Background, StringComparison.Ordinal));
}
