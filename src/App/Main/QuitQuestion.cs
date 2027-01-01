using System.Windows;
using PadinaDesign;

namespace AgentReminders.App;

/// <summary>Asked when the user chooses Exit and something would be lost. Setup and an update end the app without it.</summary>
internal static class QuitQuestion
{
    internal static PDSetupSheet Page(string title, string text, PDButton cancel, PDButton quit) => new(title, text, null, [cancel, quit]);

    /// <summary>True: end the app.</summary>
    internal static bool Ask(Application app, (string Title, string Text) warning)
    {
        PDWindow? window = null;
        var accepted = false;
        var quit = new PDButton("Quit Anyway", () => { accepted = true; window!.Close(); }, "Quit Agent Reminders now", PDButtonKind.Danger);
        var cancel = new PDButton("Cancel", () => window!.Close(), "Keep Agent Reminders open (Esc)").Cancel();
        cancel.IsDefault = true;
        // The tray panel closes when it loses the focus and would take the question with it.
        var owner = app.Windows.OfType<PDWindow>().FirstOrDefault(w => w.IsActive && w.IsVisible);
        window = new PDWindow(AppLook.Name, Page(warning.Title, warning.Text, cancel, quit), 460)
        {
            Owner = owner, ShowInTaskbar = owner is null, Topmost = owner is null,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        window.ContentRendered += (_, _) =>
        {
            window.Activate();
            cancel.Focus();
        };
        window.ShowDialog();
        return accepted;
    }
}
