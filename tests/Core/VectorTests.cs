using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentReminders;

public sealed partial class VectorTests
{
    private static string VectorFolder => Environment.GetEnvironmentVariable("AGENT_REMINDERS_VECTORS") is { Length: > 0 } folder
        ? folder : Directory.Exists(RepoPaths.Windows("external-vectors")) ? RepoPaths.Windows("external-vectors") : RepoPaths.Mac("vectors");

    private static void Each(string name, Action<Vector.Case, JsonObject> test)
    {
        if (VectorFolder == RepoPaths.Mac("vectors") && File.Exists(Path.Combine(AppContext.BaseDirectory, "vectors", name + ".json")))
        {
            Vector.Each(name, c => test(c, Json.Object(c.Input)));
            return;
        }

        var rows = Json.Array(Json.Parse(File.ReadAllBytes(Path.Combine(VectorFolder, name + ".json"))).At("cases"));
        Assert.NotEmpty(rows);
        var failures = new List<string>();
        foreach (var row in rows.Select(Json.Object))
        {
            var c = new Vector.Case(S(row, "name"), row["input"], row["expected"], B(row, "machine"));
            try { test(c, Json.Object(c.Input)); }
            catch (Exception e) { failures.Add($"{c.Name}: {e.Message}"); }
        }
        Assert.True(failures.Count == 0, $"{failures.Count} of {rows.Count} cases of {name}:\n{string.Join('\n', failures)}");
    }

    [Fact]
    public void Cli() => Each("cli", (c, i) =>
    {
        using var temp = new TestFolder();
        var home = temp.Path;
        var args = Json.Texts(i["args"]).Select(s => Expand(s, home)).ToArray();
        var env = temp.Env();
        foreach (var (key, value) in Json.Object(i["env"])) env[key] = Expand(Json.Text(value), home);
        temp.Folder("work");
        foreach (var folder in Json.Texts(i["folders"])) temp.Folder(folder);
        foreach (var (name, value) in Json.Object(i["files"]))
        {
            var program = name == "bin/agent-reminders";
            temp.Write(Expand(Json.Text(value), home, json: name.EndsWith(".jsonl", StringComparison.Ordinal)),
                program ? name + ".exe" : name);
        }
        foreach (var executable in Json.Texts(i["executableFiles"]))
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp[executable == "bin/agent-reminders" ? executable + ".exe" : executable], UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var path = Expand(S(i, "store"), home);
        var before = Json.AsText(i["file"]);
        if (before is not null) temp.Write(Expand(before, home, json: true, slashes: true), "state", "reminders.json");
        var store = new ReminderStore(path, repair: false);
        var existing = new ReminderStore(path, repair: false).Load().Reminders.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var settings = new LaunchSettings
        {
            Launcher = S(i, "launcher") == "vscode" ? Launcher.Vscode : Launcher.Powershell,
            AllowAutomaticRuns = B(i, "allowAutomaticRuns"),
            NtfyServer = "https://example.invalid",
            NtfyTopic = B(i, "phoneReady") ? "sample-topic" : "",
        };
        var result = CLI.Run(args, store, env, D(i, "now"), () => B(i, "appRunning"), _ => B(i, "installed"), () => settings,
            S(i, "version"), () => Bytes(i["stdin"])!, c.Name is "plan command" or "plan command text" or "plan Codex" or "plan Claude text" ? new CLIFakeLaunch() : CLI.HostLaunch(env), temp["work"], Zone(i), Culture(i));

        var generated = store.Load().Reminders.Select(r => r.Id).Where(id => !existing.Contains(id)).ToArray();
        Assert.InRange(generated.Length, 0, 1);
        var expected = Json.Object(c.Expected);
        var output = S(expected, "output");
        var error = S(expected, "error");
        if (c.Machine) (output, error) = MachineWords(c.Name, output, error);
        Assert.Equal(Json.Int(expected["status"]), result.Status);
        Assert.Equal(Expand(error, home), Normalize(result.Error));
        Assert.Equal(Expand(output, home, json: output.StartsWith('{') || output.StartsWith('[')), Normalize(result.Output));
        var saved = File.Exists(path) ? new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path)) : null;
        var after = Json.AsText(expected["file"]);
        Assert.Equal(after is null ? null : Expand(after, home, json: true, slashes: true), saved is null ? null : Normalize(saved));

        string Normalize(string value) => generated.Length == 0 ? value : value.Replace(generated[0], "{id}", StringComparison.Ordinal);
    });

    // Setup, refusals and checks run on the real launch code. In the four plan scenes a fake supplies the Windows command
    // and prompt (HostLaunchTests has the real ones). The fixture still checks
    // the CLI's own formatting, warning, focus, rule, timeout, log and status fields byte for byte.
    private static readonly (string Case, string Mac, string Windows)[] Machine =
    [
        ("help", "/bin/zsh -l -c", "PowerShell"),
        ("help", "the Mac slept", "this PC slept"),
        ("help", "~/Library/Application Support/Agent Reminders/reminders.json", @"%LOCALAPPDATA%\AgentReminders\reminders.json"),
        ("help", "{credits}", "Made by Roy Padina · Support Agent Reminders on Ko-fi: https://ko-fi.com/roypadina"),
        ("plan command", """
                "/bin/zsh",
                "-l",
                "-c"
            """, """
                "PowerShell",
                "-NoProfile",
                "-NonInteractive",
                "-EncodedCommand"
            """),
        ("plan command text", "/bin/zsh -l -c", "PowerShell -NoProfile -NonInteractive -EncodedCommand"),
        ("plan Codex", "\"launcher\" : \"terminal\"", "\"launcher\" : \"powershell\""),
        ("plan Claude text", "opens in: Terminal", "opens in: PowerShell"),
        ("plan Claude text", """\claude --resume 'example-session-001' "$(< '{home}/state/runs/beef0003-1800000000.prompt.md')" """.TrimEnd(), "claude --resume example-session-001"),
        ("plan Claude text", "open -a Terminal '{home}/state/runs/beef0003-1800000000.command'", "powershell.exe -NoExit -Command agent-reminders.exe agent-run beef0003-1800000000"),
        ("plan unavailable launcher", "Terminal is not installed", "PowerShell is not installed"),
        ("setup status text", "/Applications/AgentReminders.app/Contents/MacOS/AgentReminders", @"%LOCALAPPDATA%\Programs\AgentReminders\bin\agent-reminders.exe"),
        ("setup status CLI on PATH", "{home}/bin/agent-reminders", "{home}/bin/agent-reminders.exe"),
    ];

    private static (string Output, string Error) MachineWords(string name, string output, string error)
    {
        var key = name.EndsWith("help", StringComparison.Ordinal) || name == "help command" ? "help" : name;
        foreach (var (scene, mac, windows) in Machine)
        {
            if (scene != key) continue;
            output = output.Replace(mac.ReplaceLineEndings("\n"), windows.ReplaceLineEndings("\n"), StringComparison.Ordinal);
            error = error.Replace(mac, windows, StringComparison.Ordinal);
        }
        if (name == "plan Codex")
        {
            output = PlanField().Replace(output, match => match.Groups[1].Value + (match.Groups[2].Value switch
            {
                "command" => "\"codex\"",
                "launch_line" => "\"powershell.exe -NoExit -Command agent-reminders.exe agent-run beef0002-1800000000\"",
                "script" => "\"agent-reminders.exe agent-run beef0002-1800000000\"",
                _ => "\"Check this.\"",
            }));
        }
        if (name == "plan Claude text")
        {
            var end = output.IndexOf("\nThis is a reminder", StringComparison.Ordinal);
            Assert.True(end >= 0);
            output = output[..end] + "\nA different prompt";
        }
        return (output, error);
    }

    [GeneratedRegex("(?m)^(  \"(command|launch_line|script|prompt)\" : )\".*\"(?=,?$)", RegexOptions.CultureInvariant)]
    private static partial Regex PlanField();

    private static string Expand(string text, string home, bool json = false, bool slashes = false) =>
        HomePath().Replace(text, match =>
        {
            var tail = match.Value["{home}".Length..].Replace(@"\/", "/", StringComparison.Ordinal);
            var path = home + tail.Replace('/', Path.DirectorySeparatorChar);
            if (!json) return path;
            return Json.Write((JsonNode)path, slashes ? JsonStyle.Compact : JsonStyle.Line)[1..^1];
        });

    [GeneratedRegex(@"\{home\}(?:(?:\\?/)[A-Za-z0-9_.-]+)*", RegexOptions.CultureInvariant)]
    private static partial Regex HomePath();

    private static byte[]? Bytes(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o => Convert.FromBase64String(S(o, "base64")),
        _ => Encoding.UTF8.GetBytes(Json.Text(node)),
    };

    private static string Stamp(DateTimeOffset date) => date == date.WholeSecond() ? date.Iso()
        : date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string S(JsonObject input, string key) => input.Need(key, Json.Text);
    private static bool B(JsonObject input, string key) => input.Read(key, Json.Flag) ?? false;
    private static DateTimeOffset D(JsonObject input, string key) => input.Need(key, Json.IsoDate);
    private static TimeZoneInfo Zone(JsonObject input) => TimeZoneInfo.FindSystemTimeZoneById(S(input, "zone"));
    private static CultureInfo Culture(JsonObject input) => CultureInfo.GetCultureInfo(S(input, "locale").Replace('_', '-'));
    private static void Equal(JsonNode? expected, JsonNode? actual) =>
        Assert.Equal(Json.Write(expected, JsonStyle.Line), Json.Write(actual, JsonStyle.Line));

    [Fact]
    public void WhenCases() => Each("when", (c, i) =>
    {
        try
        {
            JsonNode value = S(i, "operation") == "duration" ? When.Duration(S(i, "text")) : Stamp(When.Date(S(i, "text"), D(i, "now"), Zone(i)));
            Equal(c.Expected, value);
        }
        catch (When.Invalid e) { Equal(c.Expected, Json.Object(("error", e.Message))); }
    });

    [Fact]
    public void RepeatCases() => Each("repeat", (c, i) =>
    {
        try
        {
            var start = D(i, "base");
            var now = D(i, "now");
            var zone = Zone(i);
            var raw = S(i, "text");
            var rule = S(i, "operation") == "cron" ? new Repeat.Rule.Cron(new Cron(raw)) : Repeat.Every(raw);
            var series = new Repeat(rule, i.Read("until", Json.IsoDate), i.Read("left", Json.Long));
            var nextFive = new List<JsonNode?>();
            var cursor = start;
            for (var n = 0; n < 5; n++)
            {
                var next = series.Next(start, cursor, zone);
                if (next is { } at) cursor = at;
                nextFive.Add(next?.Iso());
            }
            Equal(c.Expected, new JsonObject
            {
                ["stored"] = series.ToJson(), ["title"] = series.Title, ["nextFive"] = Json.Array(nextFive),
                ["next"] = series.Next(start, now, zone)?.Iso(), ["latest"] = series.Latest(start, now, zone)?.Iso(),
            });
        }
        catch (When.Invalid e) { Equal(c.Expected, Json.Object(("error", e.Message))); }
    });

    [Fact]
    public void Labels() => Each("labels", (c, i) =>
    {
        JsonNode answer = S(i, "operation") switch
        {
            "label" => Remind.Label(D(i, "date"), D(i, "now"), Zone(i), Culture(i)),
            "option" => Option(),
            "optionOrder" => Json.Object(("snooze", Json.Array(Remind.Snooze.Select(o => o.Raw()))), ("quick", Json.Array(Remind.Quick.Select(o => o.Raw())))),
            "firesIn" => When.FiresIn(D(i, "date"), D(i, "now")),
            "durationText" => LateRule.DurationText(Json.Double(i["seconds"])),
            _ => throw new InvalidOperationException("unknown label operation"),
        };
        Equal(c.Expected, answer);

        JsonObject Option()
        {
            var option = Json.Word<Remind.Option>(i["option"]);
            return Json.Object(("title", option.Title()), ("date", option.Date(D(i, "now"), Zone(i)).Iso()));
        }
    });

    [Fact]
    public void Prompts() => Each("prompts", (c, i) =>
    {
        using var temp = new TestFolder();
        var home = temp.Path;
        var reminder = Reminder.FromJson(ExpandNode(i["reminder"], home));
        var settings = new LaunchSettings { CloseInstruction = Json.AsText(i["closeInstruction"]) ?? "" };
        if (S(i, "operation") == "promptText")
        {
            if (S(i, "launcher") == "ghostex" && settings.CloseInstruction.Length == 0) return;  // That app's own closing words: no such launcher here.
            var text = Expand(Json.Text(c.Expected), home).Replace("a reminder app on this Mac", "a reminder app on this PC", StringComparison.Ordinal);
            Assert.Equal(text, LaunchPlanner.PromptText(reminder, settings, D(i, "now"), automatic: B(i, "automatic"), timeZone: Zone(i)));
            return;
        }
        var detail = Expand(S(i, "detail"), home);
        var error = S(i, "error") switch
        {
            "folderGone" => LaunchError.FolderGone(detail), "sessionGone" => LaunchError.SessionGone(detail),
            "nothingToLaunch" => LaunchError.NothingToLaunch(), "badSessionID" => LaunchError.BadSessionID(), var other => throw new InvalidOperationException($"unknown launch error {other}"),
        };
        var fallback = LaunchPlanner.Fallback(reminder, error, home);
        JsonNode? answer = fallback is not { } found ? null : Json.Object(("reminder", found.Reminder.ToJson()), ("unavailable", found.Unavailable),
            ("prompt", LaunchPlanner.PromptText(found.Reminder, settings, D(i, "now"), found.Unavailable, timeZone: Zone(i))));
        var expected = ExpandNode(c.Expected, home) as JsonObject;
        if (Json.AsText(expected?["prompt"]) is { } prompt) expected!["prompt"] = prompt.Replace("on this Mac", "on this PC", StringComparison.Ordinal);
        Equal(expected, answer);
    });

    [Fact]
    public void Phone() => Each("ntfy", (c, i) =>
    {
        switch (S(i, "operation"))
        {
            case "message":
                using (var temp = new TestFolder())
                {
                    var event_ = Json.Word<Ntfy.Event>(i["event"]);
                    Equal(c.Expected, Said(Ntfy.For(Reminder.FromJson(ExpandNode(i["reminder"], temp.Path)), event_, Expand(S(i, "home"), temp.Path))));
                }
                break;
            case "payload":
                var m = Json.Object(i["message"]);
                var expected = Json.Object(Json.Copy(c.Expected));
                expected["message"] = S(expected, "message").Replace("agent-reminders@mac", "agent-reminders@pc", StringComparison.Ordinal)
                    .Replace("log: macOS log, subsystem com.padina.agentreminders", "log: agent-reminders.log", StringComparison.Ordinal);
                Equal(expected, Ntfy.Payload(new(S(m, "title"), S(m, "body"), m.Need("priority", Json.Int), Json.Texts(m["tags"]).ToValueList(), S(m, "flow")), S(i, "topic"), S(i, "event")));
                break;
            case "fallbackTarget":
                if (S(i, "url").Contains("[::1]", StringComparison.Ordinal)) break;  // The Mac loses the brackets and sends nothing. Here it works (NtfyTests).
                var target = Ntfy.FallbackTarget(S(i, "url"));
                Equal(c.Expected, target is { } t ? Json.Object(("root", t.Root), ("topic", t.Topic)) : null);
                break;
            case var other: throw new InvalidOperationException($"unknown phone operation {other}");
        }

        static JsonObject Said(Ntfy.Message m) => Json.Object(("body", m.Body), ("flow", m.Flow), ("priority", m.Priority), ("tags", Json.Array(m.Tags)), ("title", m.Title));
    });

    [Fact]
    public void FilesMatch() => Each("file", (c, i) =>
    {
        using var temp = new TestFolder();
        var home = temp.Path;
        var path = Expand(S(i, "path"), home);
        var folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        var before = VectorBytes(i["before"]);
        if (before is not null) File.WriteAllBytes(path, before);
        var store = new ReminderStore(path, repair: B(i, "repair"));
        var expected = Json.Object(c.Expected);
        Equal(ExpandNode(expected["loaded"], home), store.Load().ToJson());
        store.Mutate(_ => { });
        Assert.Equal(VectorBytes(expected["afterNoChange"]), ReadBytes(path));
        store.Mutate(file => file.Reminders = file.Reminders.Add(Reminder.FromJson(i["append"])));
        Assert.Equal(VectorBytes(expected["after"]), ReadBytes(path));
        Assert.Equal(VectorBytes(expected["broken"]), ReadBytes(Path.Combine(folder, "reminders.broken.json")));
        Assert.Equal(B(expected, "repaired"), store.Repaired);
        Assert.Equal(Json.AsText(expected["failure"]) is { } error ? Expand(error, home) : null, store.Failure);

        byte[]? VectorBytes(JsonNode? node) => Json.AsText(node) is { } value
            ? Encoding.UTF8.GetBytes(Expand(value, home, json: true, slashes: value.Contains(@"{home}\/", StringComparison.Ordinal)))
            : Bytes(node);
    });

    private static byte[]? ReadBytes(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;

    private static JsonNode? ExpandNode(JsonNode? node, string home) =>
        node is null ? null : Json.Parse(Expand(Json.Write(node, JsonStyle.Line), home, json: true));

    [Fact]
    public void Runs() => Each("runs", (c, input) =>
    {
        var operation = S(input, "operation");
        var record = input["runs"] is JsonObject json ? RunRecord.FromJson(json) : new();
        JsonNode? result;
        switch (operation)
        {
            case "blocks":
                result = record.Blocks(Reminder.FromJson(input["reminder"]), input.Read("except", Json.Guid));
                break;
            case "spentSlots":
                var r = Reminder.FromJson(input["reminder"]);
                result = Json.Object(("spent", record.IsSpent(r)),
                    ("slots", Json.Array(record.SpentSlots(r, D(input, "before"), Zone(input)).Select(time => time.Iso()))));
                break;
            case "cutOff":
                result = record.CutOff(Json.Array(input["except"]).Select(Json.Guid).ToHashSet()).ToJson();
                break;
            case "prune":
                result = record.Prune(Json.Array(input["reminders"]).Select(Reminder.FromJson).ToArray(), D(input, "now")).ToJson();
                break;
            case "decode":
                try { result = RunRecord.FromJson(Json.Parse(S(input, "text"))).ToJson(); }
                catch (Exception e) when (e is DecodeException or ReminderFile.TooNew or ReminderFile.ForeignFile)
                {
                    result = Json.Object(("error", true));
                }
                break;
            case "movedOver":
                var bytes = Encoding.UTF8.GetBytes(S(input, "reminders"));
                result = Json.Array(record.MovedOver(Json.TryParse(bytes)).Runs.Select(run =>
                {
                    var row = run.ToJson();
                    row.Remove("id");
                    return row;
                }));
                break;
            case "open":
                CheckOpeningRunFiles(input, Json.Object(c.Expected));
                return;
            default:
                throw new InvalidOperationException($"unknown run operation {operation}");
        }
        Equal(c.Expected, result);
    });

    private static void CheckOpeningRunFiles(JsonObject input, JsonObject expected)
    {
        using var temp = new TestFolder();
        var home = temp.Path;
        var expectedFailure = expected["afterAppend"].At("failure");
        var firstPath = Json.AsText(expectedFailure);
        var relative = firstPath is not null
            ? firstPath.Split('/')[1]
            : "state";
        var path = temp[relative, "reminders.json"];
        var recordPath = temp[relative, "reminders-runs.json"];
        var original = Json.AsText(input["runs"]);
        if (Json.AsText(input["reminders"]) is { } rows) temp.Write(rows, relative, "reminders.json");
        if (original is not null) temp.Write(original, relative, "reminders-runs.json");
        var store = new ReminderStore(path, repair: B(input, "repair"));
        store.Mutate(_ => { });
        Check(Json.Object(expected["afterNoChange"]));
        store.Mutate(file => file.Reminders = file.Reminders.Add(Reminder.FromJson(input["append"])));
        Check(Json.Object(expected["afterAppend"]));

        void Check(JsonObject phase)
        {
            string? TextAt(string name) => File.Exists(name) ? File.ReadAllText(name) : null;
            Assert.Equal(Json.AsText(phase["reminders"]), TextAt(path));
            var actual = TextAt(recordPath);
            if (phase["runs"] is JsonObject expectedRuns)
            {
                Assert.NotNull(actual);
                var node = Json.Object(Json.Parse(actual));
                var index = 0;
                foreach (var row in Json.Array(node["runs"]).Select(Json.Object))
                    row["id"] = FormattableString.Invariant($"00000000-0000-0000-0000-{++index:000000000000}");
                Equal(expectedRuns, node);
            }
            else Assert.Equal(Json.AsText(phase["runs"]), actual);
            var names = Directory.Exists(temp[relative])
                ? Directory.GetFiles(temp[relative], "*.broken*.json").Select(Path.GetFileName).Order().ToArray() : [];
            Assert.Equal(Json.Texts(phase["moved"]), names);
            Assert.Equal(Json.AsText(phase["failure"]) is { } error ? Expand(error, home) : null, store.Failure);
        }
    }

    [Fact]
    public void Reminders() => Each("reminders", (c, i) =>
    {
        using var temp = new TestFolder();
        var home = temp.Path;
        var now = i.Read("now", Json.IsoDate) ?? DateTimeOffset.UnixEpoch;
        var op = S(i, "operation");
        var a = Json.Object(ExpandNode(i, home));
        var p = a["params"] as JsonObject ?? new();
        var recordInput = a["runs"] is { } runsInput ? RunRecord.FromJson(runsInput) : new();
        var expected = ExpandNode(c.Expected, home);
        if (a["reminder"] is { } record)
        {
            // These fixtures were made from in-memory Swift values, including deliberately unclean titles.
            var r = Reminder.FromJson(record) with { Title = Json.Text(record["title"]) };
            var result = ReminderAnswer(r);
            Equal(expected, result);
            return;
        }

        var rows = a["reminders"] is { } inputList ? ReadRows(inputList) : [];
        JsonNode resultList;
        switch (op)
        {
            case "handleDue":
                var (runs, skipped, _) = Reminder.HandleDue(rows, now, B(a, "allowed"), Json.Int(a["maxRuns"]), Zone(a), record: recordInput);
                resultList = Json.Object(("reminders", StoredRows(rows)), ("runs", Json.Array(runs)), ("skipped", Json.Array(skipped)));
                break;
            case "followSeries":
                var existing = rows.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
                Reminder.FollowSeries(rows, now, Zone(a), runs: recordInput);
                resultList = StoredRows(rows.Select(r => existing.Contains(r.Id) ? r : r with { Id = "{id}" }));
                break;
            case "agentMarks":
                resultList = Json.Array(Reminder.AgentMarks(ReadRows(a["before"]), ReadRows(a["after"]), now, Json.Double(a["fresh"]))
                    .Select(mark => Json.Object(("id", mark.Id), ("mark", mark.Mark.Raw()))));
                break;
            case "swap":
                var records = Json.Object(a["records"]).ToDictionary(x => x.Key, x => x.Value is null ? null : Reminder.FromJson(x.Value));
                var replaced = Reminder.Swap(rows, records);
                resultList = Json.Object(("reminders", StoredRows(rows)), ("replaced", Json.Map(replaced, r => r?.ToJson())));
                break;
            case "changes":
                resultList = Json.Map(Reminder.Changes(ReadRows(a["before"]), ReadRows(a["after"])), r => r?.ToJson());
                break;
            case "prune":
                Reminder.Prune(rows, now);
                resultList = StoredRows(rows);
                break;
            case "sorted":
                resultList = StoredRows(Reminder.Sorted(rows, now));
                break;
            default: throw new InvalidOperationException($"unknown reminder operation {op}");
        }
        Equal(expected, resultList);

        JsonNode ReminderAnswer(Reminder r)
        {
            try
            {
                return op switch
                {
                    "snoozed" => Changed(r.Snoozed(D(p, "until"), now)),
                    "closed" => Changed(r.Closed(Json.Word<ReminderStatus>(p["status"]), S(p, "by"), now)),
                    "markedSeen" => Changed(r.MarkedSeen(S(p, "by"), Json.AsText(p["note"]), now)),
                    "markedDone" => Changed(r.MarkedDone(S(p, "by"), Json.AsText(p["note"]), now)),
                    "reopened" => Changed(r.Reopened()),
                    "launched" => Changed(r.Launched(Json.AsText(p["sessionID"]), now, B(p, "automatic"),
                        p["beforeLaunch"] is JsonObject before ? Reminder.FromJson(before) : null)),
                    "edited" => Changed(r.Edited(row => row with
                    {
                        DueAt = Json.Object(p["patch"]).Read("dueAt", Json.IsoDate) ?? row.DueAt,
                        Title = Json.AsText(p["patch"].At("title")) ?? row.Title,
                    }, now, home)),
                    "state" => new JsonObject
                    {
                        ["state"] = r.State(now).Raw(), ["overdue"] = r.IsOverdue(now), ["phase"] = r.AgentPhase?.Raw(),
                        ["seenThisFire"] = r.SeenThisFire, ["awaitsAgent"] = r.AwaitsAgent(now), ["wasLaunched"] = r.WasLaunched,
                    },
                    "ranCommand" => Ran(r.RanCommand(Json.Int(p["status"]), D(p, "startedAt"), now)),
                    "problems" => Json.Array(r.Problems(now, home).Select(problem => Json.Object(("field", problem.Field.Raw()), ("message", problem.Message)))),
                    "handling" => Handling(r, Json.Double(p["lateness"]), B(p, "allowed")),
                    "keepingRunState" => r.KeepingRunState(Reminder.FromJson(p["current"])).ToJson(),
                    _ => throw new InvalidOperationException($"unknown reminder operation {op}"),
                };
            }
            catch (Reminder.Refusal e) { return Json.Object(("error", e.Message)); }
        }

        static JsonObject Changed(Reminder r) => Json.Object(("reminder", r.ToJson()));
        static JsonObject Ran(Reminder r) => new() { ["reminder"] = r.ToJson(), ["logName"] = r.LastLogName };
        static JsonObject Handling(Reminder r, double lateness, bool allowed)
        {
            var rule = r.LateRule(lateness);
            return new()
            {
                ["handling"] = r.HandlingAt(lateness, allowed).Raw(), ["rule"] = rule?.ToJson(),
                ["effective"] = r.Applying(rule).ToJson(), ["automatic"] = r.RunsAutomatically(rule),
            };
        }
        static List<Reminder> ReadRows(JsonNode? rows) => Json.Array(rows).Select(Reminder.FromJson).ToList();
        static JsonArray StoredRows(IEnumerable<Reminder> rows) => Json.Array(rows.Select(r => r.ToJson()));
    });
}
