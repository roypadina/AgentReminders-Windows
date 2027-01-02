# Changelog

All notable changes to Agent Reminders for Windows are recorded here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

## [0.8.0] - 2027-01-08

### Added

- **Notification History** (Ctrl+H) lists every reminder pop-up with what happened to it: shown, snoozed, missed, run, or marked by an agent. Its buttons still work there, and a reminder you dismissed by mistake can resume its session with one click. Settings › General sets how many days it is kept, from 1 to 365; it starts with 7.
- Choose when a pop-up tells you about a new version: when it is out, once a week or never. The tray menu and Settings always show it, with the changes of every version you missed.
- Drag reminder pop-ups where you want them, including grouped reminders.

### Changed

- The guide for agents and the Codex setup note now use the same instructions on Mac and Windows.

### Fixed

- Repeating reminders count each scheduled time that already ran, including runs interrupted when the app closed.
- An automatic reminder never starts a second time by itself for the same planned time: not after an edit, a snooze, a reopen, Undo, a quit or a restart. When it waits for your click, its pop-up always shows, also when due pop-ups are turned off. This also covers runs by hand before their planned time, runs from Notification History, and reminders moved or closed while they run.

## [0.7.0] - 2027-01-01

The first public version, a beta. Agent Reminders brings your coding sessions back. Ask Claude Code or Codex to check something later, and it leaves a reminder with a prompt. When the reminder is due, one click resumes that session or starts a new one.

### Added

- Reminders for one time or repeating, made in the window, or by you or an agent with the command `agent-reminders`. They can resume a Claude Code or Codex session, start a new one, run a PowerShell command, or just remind you.
- Pop-ups that do not take the keyboard from you. Run, snooze, mark as done or dismiss from there. Undo a snooze, done or dismiss in the main window with **Ctrl+Z**.
- Automatic runs, off until you turn them on in Settings. Then you choose for each reminder whether it runs by itself. Late rules say what happens when it is missed.
- If a run was cut off, or Undo brings back a reminder whose time has passed or that already ran, it waits for your click and does not run by itself.
- When an agent ends at once, the card shows its own last words.
- A skill for Claude Code and a note for Codex, so that your agent knows how to leave a reminder when you ask.
- **Copy for Agent** copies a prompt about a reminder for an agent session you already have open.
- Selected reminders on your phone with ntfy.
- PowerShell, Windows Terminal, VS Code for Claude Code, or your own command to open sessions.
- A Welcome, a guide, bug reports without a GitHub account, and anonymous usage data that you can look at and turn off.
- A setup for one user without administrator rights, and signed updates.

### Known limits

- The setup is not signed yet, so Windows warns before it runs.
- Two things come in a later version: a history of past notifications, and pop-ups that you can move.
- In a folder that Codex does not trust, Codex cannot show its question for approval, so it cannot save the reminder there. Start it with `codex -a on-request` to get the question.
