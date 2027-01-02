using HagiCode.Libs.Skills.Global;

namespace HagiCode.Libs.Skills.Tests;

public sealed class GlobalSkillAgentDirectoriesTests
{
    private const string Home = "/home/dev";

    private static readonly Func<string, string?> NoProcessEnvironment = static _ => null;

    [Test]
    public void Default_homes_are_below_the_user_home_and_the_shared_folder_comes_first()
    {
        var roots = Resolve(new() { ["HOME"] = Home });

        roots[0].Path.ShouldBe(P(Home, ".agents", "skills"));
        roots[0].IsShared.ShouldBeTrue();
        roots[0].Agents.ShouldBe(["Codex", "GitHub Copilot", "OpenCode", "Pi", "Deep Agents", "Qwen Code", "Kimi Code CLI"]);

        FolderOf(roots, "Claude Code").ShouldBe(P(Home, ".claude", "skills"));
        FolderOf(roots, "Codex").ShouldBe(P(Home, ".codex", "skills"));
        FolderOf(roots, "GitHub Copilot").ShouldBe(P(Home, ".copilot", "skills"));
        FolderOf(roots, "CodeBuddy").ShouldBe(P(Home, ".codebuddy", "skills"));
        FolderOf(roots, "OpenCode").ShouldBe(P(Home, ".config", "opencode", "skills"));
        FolderOf(roots, "Qoder").ShouldBe(P(Home, ".qoder", "skills"));
        FolderOf(roots, "Pi").ShouldBe(P(Home, ".pi", "agent", "skills"));
        FolderOf(roots, "Hermes Agent").ShouldBe(P(Home, ".hermes", "skills"));
        FolderOf(roots, "Kiro CLI").ShouldBe(P(Home, ".kiro", "skills"));
        FolderOf(roots, "Junie").ShouldBe(P(Home, ".junie", "skills"));
        FolderOf(roots, "Grok Build").ShouldBe(P(Home, ".grok", "skills"));
        FolderOf(roots, "Antigravity").ShouldBe(P(Home, ".gemini", "config", "skills"));
        FolderOf(roots, "Deep Agents").ShouldBe(P(Home, ".deepagents", "agent", "skills"));
        FolderOf(roots, "Qwen Code").ShouldBe(P(Home, ".qwen", "skills"));
        roots.Where(static root => !root.IsShared).ShouldNotContain(static root => root.Agents.Contains("Kimi Code CLI"));
    }

    [Test]
    [TestCase("CLAUDE_CONFIG_DIR", "/cfg/claude", "Claude Code", "/cfg/claude/skills")]
    [TestCase("CODEX_HOME", "/data/codex", "Codex", "/data/codex/skills")]
    [TestCase("HERMES_HOME", "/cfg/hermes", "Hermes Agent", "/cfg/hermes/skills")]
    [TestCase("XDG_CONFIG_HOME", "/xdg", "OpenCode", "/xdg/opencode/skills")]
    [TestCase("PI_CODING_AGENT_DIR", "/cfg/pi", "Pi", "/cfg/pi/skills")]
    [TestCase("JUNIE_HOME", "/cfg/junie", "Junie", "/cfg/junie/skills")]
    [TestCase("GROK_HOME", "/cfg/grok", "Grok Build", "/cfg/grok/skills")]
    [TestCase("QWEN_HOME", "/cfg/qwen", "Qwen Code", "/cfg/qwen/skills")]
    public void An_absolute_home_variable_replaces_the_default_home(string variable, string value, string agent, string expected)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The test uses Unix absolute paths.");
        }

        var roots = Resolve(new() { ["HOME"] = Home, [variable] = value });

        FolderOf(roots, agent).ShouldBe(expected);
        roots.Where(static root => !root.IsShared).Count(root => root.Agents.Contains(agent)).ShouldBe(1);
    }

    [Test]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("relative/codex")]
    [TestCase("./codex")]
    public void An_empty_or_relative_home_variable_is_ignored(string value)
    {
        var roots = Resolve(new() { ["HOME"] = Home, ["CODEX_HOME"] = value });

        FolderOf(roots, "Codex").ShouldBe(P(Home, ".codex", "skills"));
    }

    [Test]
    public void A_blank_key_falls_back_to_the_process_environment()
    {
        var roots = GlobalSkillAgentDirectories.ResolveRoots(
            new Dictionary<string, string?> { ["HOME"] = Home, ["CODEX_HOME"] = " " },
            isWindows: false,
            name => name == "CODEX_HOME" ? "/from/process" : null);

        if (!OperatingSystem.IsWindows())
        {
            FolderOf(roots, "Codex").ShouldBe("/from/process/skills");
        }
    }

    [Test]
    public void Windows_home_prefers_USERPROFILE_over_HOME()
    {
        var environment = new Dictionary<string, string?> { ["USERPROFILE"] = @"C:\Users\dev", ["HOME"] = @"C:\other" };

        GlobalSkillAgentDirectories.ResolveUserHome(environment, isWindows: true, NoProcessEnvironment).ShouldBe(@"C:\Users\dev");
        GlobalSkillAgentDirectories.ResolveUserHome(environment, isWindows: false, NoProcessEnvironment).ShouldBe(@"C:\other");
    }

    [Test]
    public void Windows_home_falls_back_to_HOME_then_HOMEDRIVE_and_HOMEPATH()
    {
        GlobalSkillAgentDirectories
            .ResolveUserHome(new Dictionary<string, string?> { ["HOME"] = @"D:\home" }, isWindows: true, NoProcessEnvironment)
            .ShouldBe(@"D:\home");
        GlobalSkillAgentDirectories
            .ResolveUserHome(new Dictionary<string, string?> { ["HOMEDRIVE"] = "C:", ["HOMEPATH"] = @"\Users\dev" }, isWindows: true, NoProcessEnvironment)
            .ShouldBe(@"C:\Users\dev");
        GlobalSkillAgentDirectories
            .ResolveUserHome(new Dictionary<string, string?>(), isWindows: true, NoProcessEnvironment)
            .ShouldBeNull();
    }

    [Test]
    public void Windows_style_environment_puts_every_folder_below_USERPROFILE()
    {
        var environment = new Dictionary<string, string?> { ["userprofile"] = @"C:\Users\dev" };

        var roots = GlobalSkillAgentDirectories.ResolveRoots(environment, isWindows: true, NoProcessEnvironment);

        roots.ShouldNotBeEmpty();
        roots.ShouldAllBe(static root => root.Path.StartsWith(@"C:\Users\dev", StringComparison.Ordinal));
        roots[0].Path.ShouldBe(P(@"C:\Users\dev", ".agents", "skills"));
        FolderOf(roots, "Claude Code").ShouldBe(P(@"C:\Users\dev", ".claude", "skills"));
    }

    [Test]
    public void No_user_home_and_no_variables_gives_no_roots()
    {
        GlobalSkillAgentDirectories.ResolveRoots(new Dictionary<string, string?>(), isWindows: false, NoProcessEnvironment).ShouldBeEmpty();
    }

    [Test]
    public void Folders_with_the_same_real_path_share_one_root()
    {
        using var home = new TempSkillFolder();
        Directory.CreateDirectory(home.Combine(".agents", "skills"));
        Directory.CreateDirectory(home.Combine(".claude"));
        SkillFolderScannerLinkAndFingerprintTests.CreateLink(home.Combine(".claude", "skills"), home.Combine(".agents", "skills"));

        var roots = Resolve(new() { ["HOME"] = home.Root });

        var shared = roots.Single(root => root.Agents.Contains("Claude Code"));
        shared.IsShared.ShouldBeTrue();
        shared.Path.ShouldBe(home.Combine(".agents", "skills"));
        shared.Agents.ShouldContain("Codex");
        roots.Count(static root => root.IsShared).ShouldBe(1);
    }

    [Test]
    public void Every_home_variable_is_listed()
    {
        GlobalSkillAgentDirectories.EnvironmentVariables.ShouldBe(
            ["HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "CLAUDE_CONFIG_DIR", "CODEX_HOME", "XDG_CONFIG_HOME", "PI_CODING_AGENT_DIR", "HERMES_HOME", "JUNIE_HOME", "GROK_HOME", "QWEN_HOME"],
            ignoreOrder: true);
    }

    internal static IReadOnlyList<GlobalSkillRoot> Resolve(Dictionary<string, string?> environment) =>
        GlobalSkillAgentDirectories.ResolveRoots(environment, OperatingSystem.IsWindows(), NoProcessEnvironment);

    private static string FolderOf(IReadOnlyList<GlobalSkillRoot> roots, string agent) =>
        roots.Single(root => !root.IsShared && root.Agents.Contains(agent)).Path;

    private static string P(params string[] parts) => Path.Combine(parts);
}
