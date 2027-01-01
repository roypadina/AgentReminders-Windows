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
            Text = "The icon shows a dot and a count when something is due. Click it for the panel: what is due, and what comes next. Right-click it for the menu, where Agent Reminders Guide opens this guide again.",
            Picture = "The Agent Reminders panel with due reminders and the upcoming ones.", Art = GuidePictures.Panel,
        },
        new()
        {
            Id = "resume", Introduced = "0.7.0", Title = "One click brings the session back",
            Text = "Resume Session reopens the same conversation with the agent's own note; Start Session opens a fresh one. The panel names the agent, the session and the folder before you click. Settings › Sessions picks where it opens.",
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
            Text = "A reminder that comes due is a one-line Capsule; point at it to open it. One back from a snooze, or still due after 10 minutes, is a full Hairline card. Two or more share one card, a row each, with styles in Settings › Pop-ups.",
            Picture = "A Capsule when a reminder comes due, a Hairline card when it comes back, and one card with a row each when several are due.", Art = GuidePictures.Ladder,
        },
        new()
        {
            Id = "add-your-own", Introduced = "0.7.0", Title = "Add your own",
            Text = "New Reminder takes a time, a folder and a prompt; or just a title to remind yourself. Open Agent Reminders lists every reminder, grouped by session, agent or folder.",
            Picture = "The New Reminder sheet: a title, quick times and the four actions.", Art = GuidePictures.Editor,
        },
        new()
        {
            Id = "teach-agents", Introduced = "0.7.0", Title = "Teach your agents",
            Text = "Settings › Agents installs a Claude Code skill and a Codex note so they know the agent-reminders command. Nothing runs by itself unless you allow it.",
            Picture = "Settings › Agents, with the command on PATH, the Claude Code skill installed and the Codex note ready to install.", Art = GuidePictures.Agents,
        },
        new()
        {
            Id = "automatic-runs", Introduced = "0.7.0", Title = "Let reminders run on their own",
            Text = "Allow automatic runs in Settings › Agents, and choose PowerShell focus in Settings › Sessions. Automation ran shows until the agent answers. Late rules handle reminders the PC missed.",
            Picture = "A Capsule saying a command ran automatically, and a late reminder whose rule leaves it for you.", Art = GuidePictures.Automatic,
        },
        new()
        {
            Id = "phone", Introduced = "0.7.0", Title = "Get reminders on your phone",
            Text = "Reminders set to Send to phone go to the ntfy app. Set it up in Settings › Phone with your own server and token, or a public ntfy.sh topic. The notification never includes the prompt or command.",
            Picture = "Two phone notifications from Agent Reminders: a reminder that came due and an automatic run that worked.", Art = GuidePictures.Phone,
        },
    ];

    internal static readonly IReadOnlyList<GuidePage> News = [];
}
