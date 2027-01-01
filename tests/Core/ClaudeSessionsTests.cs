namespace AgentReminders.Tests;

public sealed class ClaudeSessionsTests : IDisposable
{
    private readonly TestFolder test = new();
    private const string Session = LaunchPlannerTests.Session;

    private string Transcript(string text, string config = ".claude", string id = Session) =>
        test.Write(text, config, "projects", "example", id + ".jsonl");
    private static string CwdLine(string path) => Json.Write(Json.Object(("cwd", path)), JsonStyle.Compact);

    [Fact]
    public void FirstCwdAfterACwdLessLine()
    {
        var cwd = test.Folder("workspace & א");
        Transcript("invalid\n{}\n\n" + CwdLine(cwd) + "\n" + CwdLine(test.Path));
        Assert.Equal(cwd, ClaudeSessions.LaunchDirectory(Session, test.Env()));
        Assert.Null(ClaudeSessions.LaunchDirectory("../example", test.Env()));
    }

    [Fact]
    public void PrefersClaudeConfigDir()
    {
        Transcript(CwdLine(test["first"]));
        Transcript(CwdLine(test["second"]), "profile");
        Assert.Equal(test["second"], ClaudeSessions.LaunchDirectory(Session, test.Env(("CLAUDE_CONFIG_DIR", test["profile"]))));
        Assert.Equal(test["first"], ClaudeSessions.LaunchDirectory(Session, test.Env(("CLAUDE_CONFIG_DIR", ""))));
    }

    [Fact]
    public void ReadsOnlyTheFirstLinesAndBytes()
    {
        Transcript(string.Concat(Enumerable.Repeat("{}\n", ClaudeSessions.MaxLines)) + CwdLine(test.Path));
        Assert.Null(ClaudeSessions.LaunchDirectory(Session, test.Env()));
        Transcript(new string(' ', ClaudeSessions.MaxBytes) + "\n" + CwdLine(test.Path));
        Assert.Null(ClaudeSessions.LaunchDirectory(Session, test.Env()));
    }

    [Fact]
    public void TranscriptPath()
    {
        var path = Transcript(CwdLine(test.Path));
        Assert.Equal(path, ClaudeSessions.TranscriptPath(Session, test.Env()));
        Assert.Null(ClaudeSessions.TranscriptPath("not-found", test.Env()));
        Assert.Null(ClaudeSessions.TranscriptPath("-unsafe", test.Env()));
    }

    [Fact(Skip = "Symbolic links require Windows Developer Mode", SkipWhen = nameof(IsWindows), SkipType = typeof(ClaudeSessionsTests))]
    public void ProjectDirectoriesDedupeSymlinks()
    {
        Transcript(CwdLine(test.Path));
        Directory.CreateSymbolicLink(test["alias"], test[".claude"]);
        Assert.Equal([test["alias", "projects"]], ClaudeSessions.ProjectDirectories(test.Env(("CLAUDE_CONFIG_DIR", test["alias"]))));
    }

    [Fact]
    public void RecentNewestFirstWithFolderAndTitle()
    {
        var cd = test.Folder("workspace & א");
        var older = Transcript("{}", id: "older");
        var newer = Transcript(CwdLine(cd) + "\n" + """{"type":"summary","summary":"  Demo\nnotes  "}""", "profile");
        Transcript("{}", id: "-not-a-session");
        File.SetLastWriteTimeUtc(newer, LaunchPlannerTests.Now.UtcDateTime);
        File.SetLastWriteTimeUtc(older, LaunchPlannerTests.Now.AddHours(-1).UtcDateTime);
        var env = test.Env(("CLAUDE_CONFIG_DIR", test["profile"]));
        var recent = ClaudeSessions.Recent(env);
        Assert.Equal(new ClaudeSessions.RecentSession(Session, cd, "Demo notes", LaunchPlannerTests.Now), recent[0]);
        Assert.Equal(new ClaudeSessions.RecentSession("older", null, null, LaunchPlannerTests.Now.AddHours(-1)), recent[1]);
        Assert.Equal(recent[0], Assert.Single(ClaudeSessions.Recent(env, 1)));
    }

    public static bool IsWindows => OperatingSystem.IsWindows();
    public void Dispose() => test.Dispose();
}
