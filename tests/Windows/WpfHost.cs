using System.IO;
using System.Windows;
using System.Windows.Threading;
using AgentReminders.App;
using PadinaDesign;

namespace AgentReminders.Tests;

/// <summary>All picture fixtures, WPF controls, and renders share one application and one STA dispatcher.</summary>
internal static class WpfHost
{
    private static readonly Lazy<Task<Dispatcher>> Host = new(Start);
    private static readonly SemaphoreSlim Turn = new(1, 1);

    public static Task Run(Action action) => Run(() =>
    {
        action();
        return Task.CompletedTask;
    });

    public static async Task Run(Func<Task> action)
    {
        var dispatcher = await Host.Value;
        await Turn.WaitAsync();
        try { await dispatcher.InvokeAsync(action).Task.Unwrap(); }
        finally { Turn.Release(); }
    }

    /// <summary>`name-light.png` and `name-dark.png`, and the same at 150 % as `name@150-…`.</summary>
    public static void Save(string name, Func<FrameworkElement> page, double width, double height)
    {
        var output = Environment.GetEnvironmentVariable("SCREENS_DIR") is { Length: > 0 } folder ? folder : Path.Combine(Path.GetTempPath(), "agent-reminders-pictures");
        Directory.CreateDirectory(output);
        foreach (var dark in new[] { false, true })
        {
            PDLook.Use(dark);
            foreach (var (scale, mark) in new[] { (1.0, ""), (1.5, "@150") })
                PDPicture.Save(page(), Path.Combine(output, $"{name}{mark}-{(dark ? "dark" : "light")}.png"), width, height, scale);
        }
    }

    private static Task<Dispatcher> Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                AppLook.Start(app, dark: false);
                ready.SetResult(app.Dispatcher);
                Dispatcher.Run();
            }
            catch (Exception error) { ready.TrySetException(error); }
        }) { IsBackground = true, Name = "WPF pictures" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }
}
