# Changes in the Mac app, and what happens with them here

One line for each known gap and each change in the [Mac app](https://github.com/roypadina/AgentReminders) since the first Windows version.
Twin compares against `87b107d6d74db0869fed3ecab18ec9e49af64541`. The maintainer decides which changes come to Windows.

| What | Mac | Date | State |
|---|---|---|---|
| Choose when the update pop-up appears | – | 2027-01-01 | done `79b36b6` |
| See what's new in all missed versions together | – | 2027-01-01 | done `79b36b6` |
| Drag pop-ups to move them | – | 2027-01-01 | done `79b36b6` |
| Ghostex session launcher | – | 2027-01-01 | not for Windows: the session launcher is macOS-only |
| iTerm2 launcher | – | 2027-01-01 | not for Windows: iTerm2 runs on macOS |
| Ghostty launcher | – | 2027-01-01 | not for Windows: the Mac launcher depends on macOS terminal integration |
| cmux launcher | – | 2027-01-01 | not for Windows: the Mac launcher targets the macOS app |
| Test vectors from the Mac code, and one agents' guide for both systems | `53fa58e` | 2027-01-01 | done `e3fc712` |
| Notification History: every pop-up with what happened to it, and its buttons | `a46d368`, `341398c`, `d4bafa9`, `f629bbe`, `532f18a`, `01d7153`, `d27e6e7` | 2027-01-01 | done `561a063` |
| Test vectors: counted runs, marks during a launch, Windows line ends | `a2827a9`, `eb8e564`, `c674f3b` | 2027-01-01 | done `34bda30` |
| The app never waits long for a command that holds the reminders file, and says when a click was refused | `e323d62`, `f92795c` | 2027-01-01 | done `711fd88` |
| Automatic runs: decided again at their turn, told apart after a quit, one run per planned time | `4d1a051`, `4703836`, `5e40ae2`, `8dd195a` | 2027-01-01 | done `711fd88` |
| After a quit, a due command that was started by hand says that its result is not known | `4d1a051` | 2027-01-01 | done `4ed6774` |
| Undo never takes back what came after it | `17ba882` | 2027-01-01 | done `711fd88` |
| Save, Run Now and the menus act on the newest reminder; Exit asks first | `587d0a2` | 2027-01-01 | done `30bb3d6` |
| Pop-ups: nothing moves under the mouse, and nothing happens unseen | `150dd68` | 2027-01-01 | done `30bb3d6` |
| A session whose agent ends at once is not done | `0de63c2` | 2027-01-01 | done `ec667a8` |
| The ntfy token stays with its server; the demo and a second damaged file lose nothing | `371137a` | 2027-01-01 | done `c4baf63` |
| Removing the agent setup leaves the user's own files and text | `0f8a45a` | 2027-01-01 | done `ec667a8` |
| The smaller faults: clipboard, line ends, a full disk, old output, typing | `0a66992` | 2027-01-01 | done `30bb3d6` |
| One text for agents on both systems: Codex in its sandbox and its own session, no empty `AGENTS.md` | `97355e0` | 2027-01-01 | done `9755dcd` |
| One run for one planned time, also after Undo, an edit or a move while it runs; such a run is one of its `--times` | `ad0fb1f`, `8ff4127`, `c98ff34` | 2027-01-01 | done `9755dcd` |
| A new reminder shows no problem before something is typed | `2fa57c4` | 2027-01-01 | done `30bb3d6` |
| Undo and Redo start nothing: an overdue reminder comes back for a click | `3296a4b` | 2027-01-01 | done `d987fbf` |
| `--times` counts right after an early run: a moved time starts fresh, a time moved back keeps its run | `e2cfdfc` | 2027-01-01 | done `b71195f` |
| A planned time that had its run stays run after a move, a restart and Undo | `e54d586`, `72ef886` | 2027-01-02 | done `12ae2b1` |
| A run is remembered through a close, a snooze, a reopen, Undo of Done and a quit; a failed command and a cut-off run count too | `9f71799`, `0a00c78` | 2027-01-02 | done `ed9b445` |
| One record of runs, `reminders-runs.json`, decides what may start by itself; the marks of 0.7.0 are read once, when a store moves over | `5b20fdd`, `1eb9bd2` | 2027-01-02 | done `6cee21f` |
