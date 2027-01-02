# Agent Reminders for Windows

Agent Reminders is a Windows tray app for reminders that bring your coding sessions back. When you ask Claude Code or Codex to check something later, it can save a reminder with a prompt. When the reminder is due, you can resume the session, start a new one, or copy the prompt into a session you already have open. You can also schedule ordinary reminders and PowerShell commands.

## Install

Download [**AgentReminders-Setup.exe**](https://github.com/roypadina/AgentReminders-Windows/releases/latest/download/AgentReminders-Setup.exe) and run it on 64-bit Windows 11. What is new is in the [release notes](https://github.com/roypadina/AgentReminders-Windows/releases/latest). Setup installs for your account, needs no administrator rights and includes the .NET runtime.

This is a beta and the setup file is not signed yet. Windows may show “Windows protected your PC”. If you trust the download, choose **More info**, then **Run anyway**. Smart App Control can block the app completely. The SHA-256 of the file is in the release notes. To check the download, run this in PowerShell and compare:

```powershell
(Get-FileHash "$HOME\Downloads\AgentReminders-Setup.exe").Hash.ToLower()
```

Open **Agent Reminders** from Start and click its icon in the system tray. Create a reminder, then choose what should happen when it comes due. Reminders can repeat or use a different action when they are late. A reminder that comes due while the app is closed appears when you open it again. Turn on **Start with Windows** if you want reminders after a restart.

**Notification History (Ctrl+H).** See what was shown, snoozed, missed or run, and use the buttons of a pop-up you missed or dismissed.

Drag a reminder pop-up to move it, and drop it near its usual corner to put it back.

**Allow automatic runs** is off by default. Turn it on under **Settings → Agents** only if you trust the software running as your Windows user. **Pause Alerts** holds pop-ups and phone pushes. To pause automatic runs, turn off **Allow automatic runs**.

In **Settings → General → Updates**, choose **When it is out**, **Once a week** or **Never** for update pop-ups, and find the new version and the changes from missed versions in Settings or the tray menu.

## Use with Claude Code or Codex

On its first start, Agent Reminders adds `agent-reminders.exe` to your user PATH. Open a new terminal after starting the app. The command reads and updates the reminders file even when the tray app is closed.

```powershell
agent-reminders --help
agent-reminders setup install --claude
agent-reminders setup install --codex
agent-reminders setup status
```

Run the setup command for the agent you use. Claude Code gets a skill under `$env:CLAUDE_CONFIG_DIR\skills\agent-reminders` (by default, under `$HOME\.claude`). Codex gets a marked section in `AGENTS.md` under `$env:CODEX_HOME` (by default, `$HOME\.codex`). Start a new session and ask the agent to check something later.

In a folder that Codex does not trust, Codex cannot show its question for approval, so it cannot save the reminder there. Start it with `codex -a on-request` to get the question.

Use a UTF-8 file with `--prompt-file` to keep quotes and line breaks intact across shells. For example, from the folder where you want a new session to open:

```powershell
$prompt = @'
Check whether the sample build passed.
Report any failed checks.
'@
$promptFile = Join-Path $PWD.Path 'reminder prompt.txt'
[IO.File]::WriteAllText($promptFile, $prompt)
agent-reminders add --title "Check the sample build" --in 3d --new-session --agent codex --cwd "$($PWD.Path)" --session-name sample-build --subject "Checking the sample build" --prompt-file "$promptFile" --json
```

Use `list --json` to find a reminder, `show <id> --plan --json` to see what would run, and `edit`, `snooze`, `seen`, `done` or `dismiss` to update it. `agent-reminders setup guide` prints the full guide agents use. If the command is missing from PATH, call `%LOCALAPPDATA%\Programs\AgentReminders\bin\agent-reminders.exe` directly.

## Data and privacy

- Reminders and settings are local in `%LOCALAPPDATA%\AgentReminders\reminders.json` and `settings.json`. The file `reminders-runs.json` records which reminders may have run. The `runs` folder alongside them holds launch prompts and command output. Prompts and commands are readable by your Windows account. Keep secrets out of them.
- **Notification History is kept on this PC** in `notices.jsonl` beside the reminder store, for 7 days by default. It keeps titles, outcomes and the references needed to find current reminders. It is never sent anywhere.
- Phone push is optional. When configured, ntfy receives the reminder title, action, folder name and how late the reminder is. Tokens are encrypted for your Windows account.
- Official builds can send one anonymous report a day, after the first 24 hours: a random installation ID, the date, app and Windows versions, processor type, language, installation age, settings as on, off or a choice, grouped totals, counts such as reminders created or runs that worked, and which of my other Windows apps are installed. It has no titles, prompts, commands, notes, session IDs, folders, server addresses or topics. Turn it off in Welcome or **Settings › General › Usage Data**, which also deletes the ID and the counts not sent yet. **Show the last report** there shows what was sent.
- A bug report or feature request goes out only when you send it, and becomes a public GitHub issue.
- The command reads and writes local files. When a reminder opens an agent, the agent uses its provider as it does in any other session.
- Build and test setups can point to a test update feed or relay. A regular build from source leaves both off.

To uninstall, use `agent-reminders setup uninstall --claude` or `--codex` to remove the agent instructions first. Then uninstall **Agent Reminders** in Windows Settings. Setup asks whether to keep your reminder data.

## Differences from the Mac app

- The tray icon shows a dot for due reminders and can show a count. The panel opens at the bottom right. Shortcuts use **Ctrl**, and **Shift + right-click** shows alternate actions.
- The default launcher is a PowerShell window. You can also choose Windows Terminal, VS Code for Claude Code, or a custom launcher. **Open Without Showing** works with the PowerShell window. Resume opens a new window for the session.
- A command reminder uses PowerShell 7 when installed and Windows PowerShell otherwise. It runs without an interactive window, stops after 10 minutes and keeps up to 1 MB of output.
- The [Mac app](https://github.com/roypadina/AgentReminders) uses a different default data folder. See [MAC-CHANGES.md](MAC-CHANGES.md) for differences tracked for the Windows version.

## Build from source

Use Windows 11 x64 with Git, the .NET 10 SDK, PowerShell 7.2 or later and Visual Studio Build Tools with the **Desktop development with C++** workload for Native AOT.

```powershell
git submodule update --init --recursive
dotnet build AgentReminders.slnx
dotnet run --project tests/Core --no-build
dotnet run --project tests/AppModel --no-build
dotnet run --project tests/Windows --no-build
./publish.ps1 -Out ./out/program
./external/PadinaDesignSystem/windows/Setup/build-setup.ps1 -Script ./setup.iss -Source ./out/program -Out ./out/setup
```

The installer is `out\setup\AgentReminders-Setup.exe`. Publish to an empty folder for each build. See [CONTRIBUTING.md](CONTRIBUTING.md) for contributions and [LICENSE](LICENSE) for the MIT license.

## Support

[Support the project on Ko-fi](https://ko-fi.com/roypadina).
