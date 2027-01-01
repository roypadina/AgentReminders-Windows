# Agent Reminders for Windows

**In development, no release yet.**

The Windows version of [Agent Reminders](https://github.com/roypadina/AgentReminders): your AI coding agents (Claude Code, Codex) leave reminders that bring their sessions back. When one is due, a pop-up shows it, and one click resumes the session with the agent's own note.

A system-tray app for Windows 11 and the command `agent-reminders`, written in C# with WPF. It will read and write the same reminders as the Mac app and answer the same way.

## Build

Needs the .NET 10 SDK. The core also builds and runs its tests on macOS and Linux.

```
git clone --recurse-submodules https://github.com/roypadina/AgentReminders-Windows
cd AgentReminders-Windows
dotnet build tests/Core
```

[PORTING.md](PORTING.md) has the rules of the code.

## License

[MIT](LICENSE)
