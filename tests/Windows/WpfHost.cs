using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Threading;
using AgentReminders.App;
using PadinaDesign;

namespace AgentReminders.Tests;

/// <summary>All picture fixtures, WPF controls, and renders share one application and one STA dispatcher.</summary>
internal static class WpfHost
{
    private static readonly Lazy<Task<Dispatcher>> Host = new(Start);
    private static readonly TaskCompletionSource<Exception> Dead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly SemaphoreSlim Turn = new(1, 1);
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(60);

    public static Task Run(Action action, [CallerMemberName] string name = "") => Run(() =>
    {
        action();
        return Task.CompletedTask;
    }, name);

    public static async Task Run(Func<Task> action, [CallerMemberName] string name = "")
    {
        using var limit = new CancellationTokenSource(TestLimit);
        var entered = false;
        try
        {
            await Turn.WaitAsync(limit.Token);
            entered = true;
            if (Dead.Task.IsCompleted) throw DeadDispatcher(name, await Dead.Task);
            var dispatcher = await Host.Value.WaitAsync(limit.Token);
            var test = dispatcher.InvokeAsync(action, DispatcherPriority.Normal, limit.Token).Task.Unwrap();
            if (await Task.WhenAny(test, Dead.Task).WaitAsync(limit.Token) == Dead.Task)
                throw DeadDispatcher(name, await Dead.Task);
            if (test.IsCanceled && dispatcher.HasShutdownStarted)
                throw DeadDispatcher(name, new InvalidOperationException("The WPF dispatcher shut down."));
            await test;
        }
        catch (OperationCanceledException error) when (limit.IsCancellationRequested)
        {
            var timeout = new TimeoutException($"The WPF dispatcher did not finish {name} within {TestLimit.TotalSeconds:0} seconds.", error);
            if (entered) Dead.TrySetResult(timeout);
            throw timeout;
        }
        finally { if (entered) Turn.Release(); }
    }

    private static InvalidOperationException DeadDispatcher(string name, Exception error) =>
        new($"The WPF dispatcher stopped before {name} could finish.", error);

    internal sealed class FakeClipboard : IWindows
    {
        public void OpenMain() { }
        public void ShowOutput(string path) { }
        public Task<bool> Copy(string text) => Task.FromResult(true);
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
                Dead.TrySetResult(new InvalidOperationException("The WPF dispatcher shut down."));
            }
            catch (Exception error)
            {
                Dead.TrySetResult(error);
                ready.TrySetException(DeadDispatcher("startup", error));
            }
        }) { IsBackground = true, Name = "WPF pictures" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }
}
