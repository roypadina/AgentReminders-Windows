using System.Windows.Threading;

namespace AgentReminders.App;

internal sealed class DispatcherTimers : ITimers
{
    private readonly DispatcherTimer tick = new(), next = new();
    private Action? repeat, fire;

    internal DispatcherTimers()
    {
        // Store.Tick compares the wall clock with the reminder dates, also after a Modern Standby gap.
        tick.Tick += (_, _) => repeat?.Invoke();
        next.Tick += (_, _) =>
        {
            next.Stop();
            fire?.Invoke();
        };
    }

    public void Tick(TimeSpan interval, Action? callback)
    {
        tick.Stop();
        repeat = callback;
        if (callback is null) return;
        tick.Interval = interval;
        tick.Start();
    }

    public void Next(DateTimeOffset? at, Action? callback)
    {
        next.Stop();
        fire = callback;
        if (at is null || callback is null) return;
        var delay = at.Value - DateTimeOffset.UtcNow;
        next.Interval = TimeSpan.FromMilliseconds(Math.Clamp(delay.TotalMilliseconds, 1, int.MaxValue));
        if (delay.TotalMilliseconds > int.MaxValue) fire = () => Next(at, callback);
        next.Start();
    }
}
