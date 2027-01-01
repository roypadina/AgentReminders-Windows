namespace AgentReminders;

internal static class ReminderTestSupport
{
    internal const string SessionA = "1a2b3c4d-0000-4000-8000-000000000001";
    internal const string SessionB = "5e6f7a8b-0000-4000-8000-000000000002";

    internal static Reminder Sample(string id = "aaaa0001", string title = "Check the soak", DateTimeOffset? due = null,
        ReminderAction action = ReminderAction.Remind, string? cwd = null) =>
        new(id, title, due ?? TestSupport.T0.Plus(3600), TestSupport.T0, SessionA)
        {
            Action = action, Cwd = cwd, Prompt = action == ReminderAction.Remind ? "" : "Look at the dashboard.",
            SessionID = action == ReminderAction.Resume ? SessionA : null,
        };

    internal static Reminder ReadReminder(string json) => Reminder.FromJson(Json.Parse(json));
    internal static Reminder RoundTrip(Reminder reminder) => ReadReminder(Json.Write(reminder.ToJson(), JsonStyle.Pretties));
}
