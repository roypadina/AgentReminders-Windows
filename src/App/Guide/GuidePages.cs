using PadinaKit;

namespace AgentReminders.App;

internal static class GuidePages
{
    internal static readonly IReadOnlyList<GuidePage> Tour =
    [
        new()
        {
            Id = "agents-set", Introduced = "0.7.0", Title = "Reminders your agents set",
            Text = "An agent that has to come back later leaves a reminder here instead of asking you to remember. It runs agent-reminders add with a time and the prompt its next session needs.",
            Picture = "A terminal where an agent adds a reminder to resume its own session in 3 days.", Art = GuidePictures.AgentsSet,
        },
        new()
        {
            Id = "tray", Introduced = "0.7.0", Title = "It waits in the tray",
            Text = "The tray icon shows a dot when reminders are due, with a count if enabled in Settings. Click it to see what is due and what comes next, or right-click and choose Agent Reminders Guide to open this tour.",
            Picture = "The Agent Reminders panel with due reminders and the upcoming ones.", Art = GuidePictures.Panel,
        },
        new()
        {
            Id = "resume", Introduced = "0.7.0", Title = "One click brings the session back",
            Text = "Resume Session reopens the same conversation with the reminder’s prompt, while Start Session opens a fresh one. The panel can show where the reminder came from. Open its details to see the launch folder.",
            Picture = "An open Capsule with Resume Session, Snooze, Done and Details.", Art = GuidePictures.Resume,
        },
        new()
        {
            Id = "snooze-done-dismiss", Introduced = "0.7.0", Title = "Snooze, done or dismiss",
            Text = "Snooze brings it back later, Done means it happened, and Dismiss means it will not. Everything is also in the window and the menus, and agents can do the same with the agent-reminders command.",
            Picture = "A reminder-only pop-up with Done, Snooze and Details, and the Snooze choices.", Art = GuidePictures.Snooze,
        },
        new()
        {
            Id = "popup-styles", Introduced = "0.7.0", Title = "Choose how reminders look",
            Text = "Point at a due Capsule to open it, or drag any pop-up to move it. A reminder that comes back from snooze or is still due after 10 minutes opens fully. Group cards show up to five rows and “+n more” when there are others.",
            Picture = "A Capsule when a reminder comes due, a Hairline card when it comes back, and one card with several reminder rows.", Art = GuidePictures.Ladder,
        },
        new()
        {
            Id = "notification-history", Introduced = "0.8.0", Title = "See what happened",
            Text = "Open Notification History (Ctrl+H) to see what was shown, snoozed, missed or run. Open a card for the timeline and available actions. Settings › General chooses how many days to keep on this PC.",
            Picture = "Notification History with an open timeline for a dismissed reminder, and the actions Resume Session, Reopen and Copy for Agent.",
            Art = GuidePictures.History,
        },
        new()
        {
            Id = "add-your-own", Introduced = "0.7.0", Title = "Add your own",
            Text = "New Reminder takes a time, a folder and a prompt; or just a title to remind yourself. Open Agent Reminders lists every reminder, grouped by session, agent or folder, and has a Notification History page.",
            Picture = "The New Reminder sheet: a title, quick times and the four actions.", Art = GuidePictures.Editor,
        },
        new()
        {
            Id = "teach-agents", Introduced = "0.7.0", Title = "Teach your agents",
            Text = "Settings › Agents installs a Claude Code skill and a Codex note so they know the agent-reminders command. Nothing runs by itself unless you allow it.",
            Picture = "Settings › Agents, with the command on PATH, and options to install the Claude Code skill and Codex note.", Art = GuidePictures.Agents,
        },
        new()
        {
            Id = "automatic-runs", Introduced = "0.7.0", Title = "Let reminders run on their own",
            Text = "With Settings › Agents › Allow automatic runs on, reminders set to run automatically start sessions or run commands when due. The three latest Automation ran notices can stay until the agent answers. Agent marks show for about five seconds.",
            Picture = "A Capsule saying a command ran automatically, and a late reminder whose rule leaves it for you.", Art = GuidePictures.Automatic,
        },
        new()
        {
            Id = "phone", Introduced = "0.7.0", Title = "Get reminders on your phone",
            Text = "Reminders set to Send to phone go to the ntfy app. Set it up in Settings › Phone with your own server and token, or a public ntfy.sh topic. The notification never includes the prompt or command.",
            Picture = "Two phone notifications from Agent Reminders: a reminder that came due and an automatic run that worked.", Art = GuidePictures.Phone,
        },
    ];

    internal static readonly IReadOnlyList<GuidePage> News =
    [
        new()
        {
            Id = "update-notices", Introduced = "0.8.0", Title = "Update choices and movable pop-ups",
            Text = "Choose when to hear about updates in Settings › General. A found version always shows in the tray menu. Drag a pop-up to move it.",
            Picture = "The Updates settings with Once a week selected and a new version ready.",
            Art = GuidePictures.UpdateNotices, ShowInGuide = "popup-styles",
        },
        new()
        {
            Id = "notification-history", Introduced = "0.8.0", Title = "Notification history",
            Text = "Notification History (Ctrl+H) shows what happened, even if you missed the pop-up. Search the list, look at just the missed notifications, or resume a session directly from a dismissed reminder.",
            Picture = "Notification History with an open timeline for a dismissed reminder.",
            Art = GuidePictures.History, ShowInGuide = "notification-history",
        },
    ];
}
