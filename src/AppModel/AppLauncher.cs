namespace AgentReminders;

/// <summary>A reminder becomes a plan, and the plan a window. The checks read folders, so they run off the app's own thread.</summary>
internal sealed class AppLauncher(ILauncher terminal, string runsDir, string home, IClock? clock = null,
    Func<IReadOnlyDictionary<string, string>>? environment = null) : IAppLauncher
{
    private readonly Func<IReadOnlyDictionary<string, string>> environment = environment ?? AgentRun.UserEnvironment;

    public bool IsInstalled(Launcher launcher) => terminal.IsInstalled(launcher);

    public async Task<LaunchOutcome> Launch(Reminder r, LaunchRequest request)
    {
        LaunchPlan plan;
        try
        {
            plan = await Task.Run(() =>
            {
                // Look up agent programs using what is saved in Windows now.
                var env = environment();
                LaunchPlanner.Preflight(r, env);
                return LaunchPlanner.Plan(r, request.Settings, request.RunID ?? Guid.NewGuid().ToString("D"), runsDir, home,
                    request.NewSessionID, (clock ?? SystemClock.Shared).Now, terminal.IsInstalled, request.Unavailable,
                    request.Automatic, env: env);
            });
        }
        finally { request.Confirm?.Invoke(); }
        request.HandOff?.Invoke();
        return await terminal.Launch(plan);
    }

}

/// <summary>A reminder's event becomes an ntfy message.</summary>
internal sealed class AppPhone(string home, IHttp? http = null) : IPhone
{
    public Task<bool> Send(PhoneEvent message)
    {
        var text = message.Kind switch
        {
            PhoneKind.Due => For(Ntfy.Event.Due), PhoneKind.Ran => For(Ntfy.Event.Ran),
            PhoneKind.Failed => For(Ntfy.Event.Failed), PhoneKind.Expired => For(Ntfy.Event.Expired),
            _ => new Ntfy.Message("Agent Reminders", "Phone pushes work.", 3, ["white_check_mark"], "test"),
        };
        return Ntfy.Send(text, new(message.Settings.NtfyServer, message.Settings.NtfyTopic, message.Token, message.FallbackURL), http);

        Ntfy.Message For(Ntfy.Event what) => Ntfy.For(message.Reminder!, what, home);
    }
}
