namespace AgentReminders;

internal sealed record TrayLook(int Count, bool Dot, bool Paused, string SpokenText, string? IconCount)
{
    internal static TrayLook For(Store store)
    {
        var count = store.Due.Count();
        var text = count > 0 ? $"{count} reminder{(count == 1 ? "" : "s")} due"
            : store.Upcoming.FirstOrDefault() is { } r ? $"next reminder {Remind.Label(r.FireAt, store.Now, store.Calendar)}" : "no reminders";
        return new(count, count > 0, store.IsPaused, $"Agent Reminders, {text}" + (store.IsPaused ? ", alerts paused" : ""),
            store.ShowCount && count > 0 ? count.ToString(System.Globalization.CultureInfo.CurrentCulture) : null);
    }
}
