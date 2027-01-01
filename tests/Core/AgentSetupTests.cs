using System.Text;

namespace AgentReminders.Tests;

public sealed class AgentSetupTests : IDisposable
{
    private readonly TestFolder test = new();

    [Fact]
    public void GuideMatchesDocs()
    {
        Assert.Equal(File.ReadAllText(RepoPaths.Mac("docs", "agent-usage.md")).Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\r', '\n'),
            AgentSetup.Guide);
        Assert.StartsWith("---\nname: agent-reminders\n", AgentSetup.Skill);
        Assert.EndsWith("\n---\n" + AgentSetup.Guide + "\n", AgentSetup.Skill);
        Assert.Contains(AgentSetup.CliPath, AgentSetup.Prompt);
        Assert.Contains(AgentSetup.CliPath, AgentSetup.CodexBlock);

        var cases = Vector.Cases("cli");
        var claude = cases.Single(c => c.Name == "setup uninstall Claude").Input.At("files");
        var codex = cases.Single(c => c.Name == "setup uninstall Codex").Input.At("files");
        Assert.Equal(Json.Text(claude.At(".claude/skills/agent-reminders/SKILL.md")), AgentSetup.Skill);
        Assert.Equal(Json.Text(codex.At(".codex/AGENTS.md")), AgentSetup.CodexBlock);
    }

    [Fact]
    public void GuideKeepsItsRules()
    {
        foreach (var text in new[] { "Never set a reminder the user did not ask for", "Always pass `--json`", "Relay any `warning`",
            "--session-name", "--subject", "--push on", "--run-file", "--prompt-file", "agent-reminders seen",
            "agent-reminders done", "agent-reminders dismiss", "agent-reminders show" })
            Assert.Contains(text, AgentSetup.Guide);
    }

    [Fact]
    public void ClaudeInstallIsIdempotentAndUninstallRemovesOnlyItsFolder()
    {
        var config = test[".claude"];
        Assert.Equal(config, AgentSetup.ClaudeConfig(test.Env()));
        Assert.Equal(test["other"], AgentSetup.ClaudeConfig(test.Env(("CLAUDE_CONFIG_DIR", test["other"]))));
        Assert.Throws<AgentSetup.SetupError>(() => AgentSetup.InstallClaude(config));
        Assert.False(Directory.Exists(config));
        var other = test.Folder(".claude", "skills", "other");
        AgentSetup.InstallClaude(config);
        AgentSetup.InstallClaude(config);
        Assert.Equal(AgentSetup.Skill, test.Text(".claude", "skills", "agent-reminders", "SKILL.md"));
        Assert.True(AgentSetup.IsClaudeInstalled(config));
        AgentSetup.UninstallClaude(config);
        AgentSetup.UninstallClaude(config);
        Assert.False(AgentSetup.IsClaudeInstalled(config));
        Assert.True(Directory.Exists(other));
    }

    [Fact]
    public void RemovingTheCodexNoteLeavesNoEmptyFile()
    {
        var home = test.Folder("codex");
        AgentSetup.InstallCodex(home);
        AgentSetup.UninstallCodex(home);
        Assert.False(File.Exists(AgentSetup.AgentsFile(home)));
        test.Write("My own rule\n", "codex", "AGENTS.md");
        AgentSetup.InstallCodex(home);
        AgentSetup.UninstallCodex(home);
        Assert.Equal("My own rule\n", test.Text("codex", "AGENTS.md"));
    }

    [Fact(Skip = "Symbolic links require Windows Developer Mode", SkipWhen = nameof(IsWindows), SkipType = typeof(AgentSetupTests))]
    public void RemovingALinkedSkillFolderKeepsItsTarget()
    {
        var config = test.Folder("claude", "skills");
        var mine = test.Write("mine", "own", "SKILL.md");
        Directory.CreateSymbolicLink(Path.Combine(config, "agent-reminders"), Path.GetDirectoryName(mine)!);
        AgentSetup.UninstallClaude(test["claude"]);
        Assert.Equal("mine", File.ReadAllText(mine));
        Assert.Empty(Directory.EnumerateFileSystemEntries(config));
    }

    [Fact]
    public void RemovingClaudeSkillKeepsOtherFilesInItsFolder()
    {
        var config = test.Folder("claude");
        AgentSetup.InstallClaude(config);
        var extra = test.Write("keep", "claude", "skills", "agent-reminders", "other.txt");
        AgentSetup.UninstallClaude(config);
        Assert.False(AgentSetup.IsClaudeInstalled(config));
        Assert.Equal("keep", File.ReadAllText(extra));
        File.Delete(extra);
        AgentSetup.UninstallClaude(config);
        Assert.False(Directory.Exists(AgentSetup.SkillFolder(config)));
    }

    [Theory]
    [InlineData(AgentSetup.CodexStart)]
    [InlineData(AgentSetup.CodexEnd)]
    [InlineData(AgentSetup.CodexEnd + "\n" + AgentSetup.CodexStart)]
    [InlineData(AgentSetup.CodexStart + "\n" + AgentSetup.CodexStart + "\n" + AgentSetup.CodexEnd)]
    [InlineData(AgentSetup.CodexStart + "\n" + AgentSetup.CodexEnd + "\n" + AgentSetup.CodexEnd)]
    [InlineData(AgentSetup.CodexStart + "\n" + AgentSetup.CodexEnd + "\n" + AgentSetup.CodexStart + "\n" + AgentSetup.CodexEnd)]
    public void CodexRefusesInvalidMarkersWithoutChangingTheFile(string markers)
    {
        var before = "# My rules\n" + markers + "\nKeep this text.\n";
        var file = test.Write(before, "codex", "AGENTS.md");
        var home = test["codex"];
        var install = Assert.Throws<AgentSetup.SetupError>(() => AgentSetup.InstallCodex(home));
        Assert.Contains("markers", install.Message);
        var uninstall = Assert.Throws<AgentSetup.SetupError>(() => AgentSetup.UninstallCodex(home));
        Assert.Contains("markers", uninstall.Message);
        Assert.Equal(before, File.ReadAllText(file));
    }

    [Fact(Skip = "Symbolic links require Windows Developer Mode", SkipWhen = nameof(IsWindows), SkipType = typeof(AgentSetupTests))]
    public void ClaudeConfigFollowsSymlinks()
    {
        var shared = test.Folder("shared-skills");
        var profile = test.Folder("profile");
        Directory.CreateSymbolicLink(test["profile", "skills"], shared);
        AgentSetup.InstallClaude(profile);
        Assert.True(test.Has("shared-skills", "agent-reminders", "SKILL.md"));
        Assert.NotNull(new DirectoryInfo(test["profile", "skills"]).LinkTarget);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void CodexBlockReplaceKeepsTheRest(string newline)
    {
        var codex = test[".codex"];
        Assert.Equal(codex, AgentSetup.CodexHome(test.Env()));
        Assert.Equal(test["other"], AgentSetup.CodexHome(test.Env(("CODEX_HOME", test["other"]))));
        Assert.Throws<AgentSetup.SetupError>(() => AgentSetup.InstallCodex(codex));
        var before = string.Join(newline, "# My rules", "", "Be kind.", "");
        var file = test.Write(before, ".codex", "AGENTS.md");
        var block = AgentSetup.CodexBlock.Replace("\n", newline, StringComparison.Ordinal);
        AgentSetup.InstallCodex(codex);
        Assert.Equal(before + newline + block + newline, File.ReadAllText(file));
        var after = newline + "After." + newline;
        var oldBlock = block[..block.IndexOf("It saves outside the workspace", StringComparison.Ordinal)] + """
            On Windows it saves outside the workspace: unless you may write there, ask for approval to run it outside the sandbox when
            it changes a reminder, and never change the sandbox settings yourself. To come back to this session in Codex, use `--resume` with your own thread id
            (`CODEX_THREAD_ID`) and `--agent codex`; `--resume-self` works only in Claude Code.
            <!-- agent-reminders:end -->
            """.ReplaceLineEndings(newline);
        File.WriteAllText(file, before + newline + oldBlock + newline + after);
        Assert.True(AgentSetup.IsCodexInstalled(codex));
        AgentSetup.InstallCodex(codex);
        Assert.Equal(before + newline + block + newline + after, File.ReadAllText(file));
        Assert.True(AgentSetup.IsCodexInstalled(codex));
        AgentSetup.UninstallCodex(codex);
        Assert.Equal(before + after, File.ReadAllText(file));
        AgentSetup.UninstallCodex(codex);
        Assert.False(AgentSetup.IsCodexInstalled(codex));
        var fresh = test.Folder("fresh");
        AgentSetup.InstallCodex(fresh);
        Assert.Equal(AgentSetup.CodexBlock + "\n", test.Text("fresh", "AGENTS.md"));
    }

    [Fact]
    public void CodexRefusesAnUnreadableFileAndAReadOnlyFile()
    {
        byte[] latin1 = [0x23, 0x20, 0xE9, 0x0A];
        var file = test.Write(latin1, "codex", "AGENTS.md");
        var home = test["codex"];
        Assert.Throws<AgentSetup.SetupError>(() => AgentSetup.InstallCodex(home));
        Assert.Throws<AgentSetup.SetupError>(() => AgentSetup.UninstallCodex(home));
        Assert.False(AgentSetup.IsCodexInstalled(home));
        Assert.Equal(latin1, File.ReadAllBytes(file));
        File.WriteAllText(file, "# Mine\n");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            Assert.Throws<AgentSetup.SetupError>(() => AgentSetup.InstallCodex(home));
            AgentSetup.UninstallCodex(home);
            Assert.Equal(Encoding.UTF8.GetBytes("# Mine\n"), File.ReadAllBytes(file));
        }
        finally { File.SetAttributes(file, FileAttributes.Normal); }
    }

    [Fact(Skip = "Symbolic links require Windows Developer Mode", SkipWhen = nameof(IsWindows), SkipType = typeof(AgentSetupTests))]
    public void CodexKeepsASymlinkAndRefusesADanglingOne()
    {
        var codex = test.Folder("codex");
        var agents = test["codex", "AGENTS.md"];
        var missing = test["gone", "AGENTS.md"];
        File.CreateSymbolicLink(agents, missing);
        Assert.Throws<AgentSetup.SetupError>(() => AgentSetup.InstallCodex(codex));
        Assert.Equal(missing, new FileInfo(agents).LinkTarget);
        AgentSetup.UninstallCodex(codex);
        File.Delete(agents);
        var shared = test.Write("# Shared\n", "shared.md");
        File.CreateSymbolicLink(agents, shared);
        AgentSetup.InstallCodex(codex);
        Assert.Equal(shared, new FileInfo(agents).LinkTarget);
        Assert.Contains(AgentSetup.CodexStart, File.ReadAllText(shared));
        AgentSetup.UninstallCodex(codex);
        Assert.Equal(shared, new FileInfo(agents).LinkTarget);
        Assert.Equal("# Shared\n", File.ReadAllText(shared));
    }

    public static bool IsWindows => OperatingSystem.IsWindows();
    public void Dispose() => test.Dispose();
}
