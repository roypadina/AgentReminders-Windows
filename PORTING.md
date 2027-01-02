# The Windows app: rules

Agent Reminders for Windows is a second app in C# that behaves and looks like the Mac app. The Swift code in `external/AgentReminders` is the reference for decisions, stored forms, the command line and wording. A change to what the app decides is done when both sides have it and both pass the vectors.

## Shape
- `src/Core` (model, file store, command line, launch plans), `src/AppModel` (the app's own logic without a window), `src/Cli` (`agent-reminders.exe`, native code), `src/App` (WPF, look from `external/PadinaDesignSystem/windows`).
- One C# file per Swift file, same name, same order inside, same names in C# case. A Swift enum used as a namespace becomes a static class. Everything is `internal`.
- Port behaviour, not syntax. Keep the comments that say why. No features, options or layers that Swift does not have.
- `Core`, `AppModel` and `Cli` build and are tested on macOS too. Windows parts sit behind `OperatingSystem.IsWindows()`.
- No packages. No reflection: `Core` and `Cli` are compiled to native code. The one exception is `src/App`, where the shared kit stores its own small file by reflection.
- `Store` (AppModel) is what Swift's `@MainActor` class is: used on one thread only, the one with the app's `SynchronizationContext`. Slow work goes to `Task.Run` and touches no state. Never `ConfigureAwait(false)`, `.Result` or `.Wait()`.
- Every notification (pop-up, row of a group, note, mark) gets its `Guid` where it is made, and keeps it through snooze, button and late result.

## Values
- Swift structs are `sealed record` with `init` or `set` properties, changed with `with { … }`. Lists in them are `ValueList` (`Values.cs`), so `==` compares whole values. Swift `inout` on a list is a `List<T>` that the method changes.
- `Date` -> `DateTimeOffset` (UTC), `TimeInterval` -> `double` seconds. `now` and the time zone are parameters wherever Swift has `now` and `calendar`.
- `sorted` in Swift keeps equal items in order: `OrderBy`, never `List.Sort`.
- Add and subtract dates through `Dates.Plus`: .NET throws where Swift goes on.

## Text
- Texts shown to people or agents are the Mac's, character for character. Words about the machine: this Mac -> this PC, menu bar -> tray, keychain -> encrypted for your Windows account, System Settings -> Windows Settings, ⌘N -> Ctrl+N, ⌫ -> Delete, VoiceOver -> screen reader, Launch at login -> Start with Windows, /bin/zsh -> PowerShell.
- `count` and `prefix` on a String: `Text.Count`, `Text.Prefix`. `utf8.count` and byte caps are bytes.
- `\r\n` is one character in Swift. `.whitespaces`: `Text.TrimSpaces`. `.whitespacesAndNewlines`: `Text.Trim`.
- Regular expressions: a whole match is `\A(?:…)\z`; `[0-9]`, never `\d`; `RegexOptions.CultureInvariant`; source-generated.
- Compare ids and paths with `StringComparison.Ordinal`, paths through `Paths`. Stored and machine-read text: invariant culture. For people: the user's culture, as Swift does.

## JSON
- `reminders.json` has the Mac's form: keys and their order, two spaces, `"key" : value`, dates as whole seconds in ISO 8601, nil left out. Lenient where Swift is lenient, strict where it throws. `--json` is the same, with `/` not escaped.
- A value that does not decode never crashes: go through the helpers in `Json.cs`.

- `reminders-runs.json` holds run attempts and series links. Under `reminders.lock`, save it before `reminders.json`, which marks migration with `"runRecord": 1`. Only migration reads the old run fields and Windows claim files.

## Files and programs
- Only `Files.cs` touches files of the app. Read its comment first. Under the lock: read again, change, save, and only then act. A lock or a save that fails means that nothing starts.
- Nothing may depend on clean-up code: Windows ends programs without running it.
- Start programs with `ProcessStartInfo.ArgumentList`. Text that an agent wrote never becomes a program, an option, a folder that was not checked, a file name or a log line of its own, and never passes through a shell. The one exception is the command of a command reminder, which is meant to be one.
- Secrets: `ISecretStore`. Never in a log, an error, an argument or a stored file.

## Different on purpose
- Both apps require the lock before writing. On Windows, a temporarily busy reminders or run record file is retried.
- A launch has worked when the agent started, not when a window opened: `agent-run` says so in the run folder.
- A prompt too long for a Windows command line goes as "Read <file> and act on it".
- Prompt and command files: a byte order mark is dropped and UTF-16 with a mark is read, because Windows PowerShell 5.1 writes both.
- With `AGENT_REMINDERS_HOME` or `AGENT_REMINDERS_STORE` set, the app runs nothing by itself and takes no own commands from the settings.

## Tests
- xunit v3. One file per Swift test file, same test names in C# case, every assertion kept. What cannot apply is listed at the top of the file with the reason. A test is never weakened to pass.
- Vectors: `VectorTests` includes the CLI, file, reminder and run record cases. They are written by the Swift tests; never edit them here.
- Folders come from `TestFolder`. Never the real home, `~/.claude`, `~/.codex`, the Mac app's data, a real agent or a real ntfy server. Outside Windows the program refuses to run without `AGENT_REMINDERS_HOME`.
- No names, hosts, topics or folders of real people.
