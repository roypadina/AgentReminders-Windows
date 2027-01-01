using System.ComponentModel;
using System.IO;
using System.Security;
using PadinaKit;

namespace AgentReminders.App;

internal static class CleanUp
{
    internal static bool IsOwnCopy => Paths.Variable(Paths.Environment, AppHome.Variable) is null &&
        Paths.Variable(Paths.Environment, "AGENT_REMINDERS_STORE") is null &&
        Environment.GetEnvironmentVariable(Store.DemoVariable) != "1";

    internal static SignInStart SignIn() => new(AppLook.Name, Environment.ProcessPath!, Program.Background);

    internal static int Run()
    {
        if (!IsOwnCopy) return 0;
        // The Claude skill and Codex note are files the user chose to install.
        var startup = Try("could not remove the startup entry", () => SignIn().TurnOff());
        var path = Try("could not remove the command from PATH", () => UserPath.Unregister(AppHome.Folder));
        return startup && path ? 0 : 1;
    }

    internal static bool Try(string message, Action change)
    {
        try { change(); return true; }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or SecurityException)
        {
            EventLog.Error("app", message, error);
            return false;
        }
    }
}
