using System.Globalization;
using System.Text.Json.Nodes;

// A stand-in for Claude and Codex. It records argv, cwd, and which variables reached it, without contacting a service.
if (Environment.GetEnvironmentVariable("FAKE_CLAUDE") is not { Length: > 0 } folder)
{
    Console.Error.WriteLine("FAKE_CLAUDE is not set");
    return 2;
}
Directory.CreateDirectory(folder);

if (args is ["agent-run", var id])
{
    // A starter can exit successfully without opening a terminal. The test decides when a confirmation arrives.
    if (Environment.GetEnvironmentVariable("FAKE_START_DELAY") is { } delay)
    {
        Thread.Sleep(int.Parse(delay, CultureInfo.InvariantCulture));
        try
        {
            using (File.Open(Path.Combine(folder, id + ".claimed"), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            File.WriteAllText(Path.Combine(folder, id + ".started"), "");
        }
        catch (IOException) { }
    }
    return 0;
}

// The real helper in this console, for what only a console shows.
if (args is ["real-agent-run", var real]) return AgentReminders.AgentRun.Run(real, shell: false, folder, AgentReminders.Paths.Environment);

if (Environment.GetEnvironmentVariable("FAKE_AGENT_SAYS") is { } says) Console.Error.WriteLine(says);
var variables = Environment.GetEnvironmentVariables().Keys.Cast<string>().Order(StringComparer.Ordinal);
var record = new JsonObject
{
    ["pid"] = Environment.ProcessId,
    ["cwd"] = Environment.CurrentDirectory,
    ["args"] = new JsonArray([.. args.Select(x => (JsonNode)x)]),
    ["variables"] = new JsonArray([.. variables.Select(x => (JsonNode)x)]),
    ["configDir"] = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR"),
};
File.AppendAllText(Path.Combine(folder, "starts.jsonl"), record.ToJsonString() + "\n");
if (double.TryParse(Environment.GetEnvironmentVariable("FAKE_CLAUDE_SECONDS"), CultureInfo.InvariantCulture, out var seconds))
    Thread.Sleep(TimeSpan.FromSeconds(seconds));
return int.TryParse(Environment.GetEnvironmentVariable("FAKE_AGENT_STATUS"), CultureInfo.InvariantCulture, out var status) ? status : 0;
