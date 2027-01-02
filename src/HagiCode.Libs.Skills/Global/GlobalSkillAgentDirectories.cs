using HagiCode.Libs.Skills.Discovery;

namespace HagiCode.Libs.Skills.Global;

/// <summary>
/// One covered agent: where its global skills folder is and whether it also reads the shared <c>~/.agents/skills</c> folder.
/// </summary>
/// <param name="DisplayName">The name shown in the <c>agents</c> list of an entry. Matches the upstream skills CLI's display name.</param>
/// <param name="HomeVariable">
/// The environment variable that holds an absolute path replacing the default home, or null when the agent has none.
/// </param>
/// <param name="HomeVariableSuffix">
/// A folder appended to the value of <paramref name="HomeVariable" />, for a variable that names a base folder such as
/// <c>XDG_CONFIG_HOME</c>. Null when the variable names the agent home itself.
/// </param>
/// <param name="DefaultHome">The agent home relative to the user home, or null when the agent has no global folder of its own.</param>
/// <param name="SkillsSubPath">The skills folder relative to the agent home.</param>
/// <param name="ReadsSharedDirectory">True when the agent also loads global skills from <c>~/.agents/skills</c>.</param>
public sealed record GlobalSkillAgentDirectory(
    string DisplayName,
    string? HomeVariable,
    string? HomeVariableSuffix,
    string? DefaultHome,
    string SkillsSubPath,
    bool ReadsSharedDirectory);

/// <summary>A folder the lister scans, after real-path sharing.</summary>
/// <param name="Path">The folder that is scanned. For a shared root this is <c>~/.agents/skills</c>.</param>
/// <param name="RealPath">The folder's real path, with every link resolved. Folders with the same real path are one root.</param>
/// <param name="Agents">The display names of the agents that read this folder, in table order.</param>
/// <param name="IsShared">True when this root is the shared <c>~/.agents/skills</c> folder.</param>
public sealed record GlobalSkillRoot(string Path, string RealPath, IReadOnlyList<string> Agents, bool IsShared);

/// <summary>
/// The global skill folders of the agents HagiCode supports, and how they are found from the environment.
/// </summary>
/// <remarks>
/// <para>
/// The covered agents are the union of <c>HagiCode.Libs.Providers</c> and hagicode-core's <c>agent-cli-metadata.json</c>. Each row was
/// checked against the upstream skills CLI's agent table (<c>src/agents/definitions.ts</c> of the <c>skills</c> fork at commit
/// <c>c732acb</c>), the provider code, or the agent's own documentation:
/// </para>
/// <list type="table">
/// <listheader><term>Agent</term><description>Home variable, default home, skills folder, reads <c>~/.agents/skills</c>; source</description></listheader>
/// <item><term>Claude Code</term><description><c>CLAUDE_CONFIG_DIR</c>, <c>~/.claude</c>, <c>&lt;home&gt;/skills</c>, no; skills CLI.</description></item>
/// <item><term>Codex</term><description><c>CODEX_HOME</c>, <c>~/.codex</c>, <c>&lt;home&gt;/skills</c>, yes; skills CLI (Codex reads <c>~/.agents/skills</c>) and the previous hagicode-core fallback.</description></item>
/// <item><term>GitHub Copilot</term><description>none, <c>~/.copilot</c>, <c>&lt;home&gt;/skills</c>, yes; skills CLI.</description></item>
/// <item><term>CodeBuddy</term><description>none, <c>~/.codebuddy</c>, <c>&lt;home&gt;/skills</c>, no; skills CLI.</description></item>
/// <item><term>OpenCode</term><description><c>XDG_CONFIG_HOME</c> + <c>opencode</c>, <c>~/.config/opencode</c>, <c>&lt;home&gt;/skills</c>, yes; skills CLI.</description></item>
/// <item><term>Qoder</term><description>none, <c>~/.qoder</c>, <c>&lt;home&gt;/skills</c>, no; skills CLI.</description></item>
/// <item><term>Pi</term><description><c>PI_CODING_AGENT_DIR</c>, <c>~/.pi/agent</c>, <c>&lt;home&gt;/skills</c>, yes; Pi's <c>docs/configuration.md</c> and <c>docs/skills.md</c>, skills CLI.</description></item>
/// <item><term>Hermes Agent</term><description><c>HERMES_HOME</c>, <c>~/.hermes</c>, <c>&lt;home&gt;/skills</c>, no; skills CLI.</description></item>
/// <item><term>Kiro CLI</term><description>none, <c>~/.kiro</c>, <c>&lt;home&gt;/skills</c>, no; skills CLI.</description></item>
/// <item><term>Junie</term><description><c>JUNIE_HOME</c>, <c>~/.junie</c>, <c>&lt;home&gt;/skills</c>, no; skills CLI and <c>JunieProvider</c>.</description></item>
/// <item><term>Grok Build</term><description><c>GROK_HOME</c>, <c>~/.grok</c>, <c>&lt;home&gt;/skills</c>, no; skills CLI and <c>GrokPluginPathRegistry</c>.</description></item>
/// <item><term>Antigravity</term><description>none, <c>~/.gemini/config</c>, <c>&lt;home&gt;/skills</c>, no; skills CLI.</description></item>
/// <item><term>Deep Agents</term><description>none, <c>~/.deepagents/agent</c>, <c>&lt;home&gt;/skills</c>, yes; skills CLI.</description></item>
/// <item><term>Qwen Code</term><description><c>QWEN_HOME</c>, <c>~/.qwen</c>, <c>&lt;home&gt;/skills</c>, yes; verified against <c>qwen</c> 0.36.1.</description></item>
/// <item><term>Kimi Code CLI</term><description>no folder of its own, reads <c>~/.agents/skills</c>; skills CLI.</description></item>
/// </list>
/// <para>
/// Dsh and Omp are left out: neither the skills CLI nor their providers document a user-level skills folder for them.
/// </para>
/// <para>
/// The user home is <c>USERPROFILE</c>, then <c>HOME</c>, then <c>HOMEDRIVE</c>+<c>HOMEPATH</c> on Windows, and <c>HOME</c>, then
/// <c>USERPROFILE</c> elsewhere. A home variable is used only when it holds a non-empty, fully qualified path.
/// </para>
/// </remarks>
public static class GlobalSkillAgentDirectories
{
    /// <summary>The shared folder, relative to the user home, that the skills CLI installs into and several agents read.</summary>
    public const string SharedSkillsSubPath = ".agents/skills";

    /// <summary>The covered agents, in the order used to pick an entry's path when the shared folder does not hold it.</summary>
    public static IReadOnlyList<GlobalSkillAgentDirectory> Agents { get; } =
    [
        new("Claude Code", "CLAUDE_CONFIG_DIR", null, ".claude", "skills", ReadsSharedDirectory: false),
        new("Codex", "CODEX_HOME", null, ".codex", "skills", ReadsSharedDirectory: true),
        new("GitHub Copilot", null, null, ".copilot", "skills", ReadsSharedDirectory: true),
        new("CodeBuddy", null, null, ".codebuddy", "skills", ReadsSharedDirectory: false),
        new("OpenCode", "XDG_CONFIG_HOME", "opencode", ".config/opencode", "skills", ReadsSharedDirectory: true),
        new("Qoder", null, null, ".qoder", "skills", ReadsSharedDirectory: false),
        new("Pi", "PI_CODING_AGENT_DIR", null, ".pi/agent", "skills", ReadsSharedDirectory: true),
        new("Hermes Agent", "HERMES_HOME", null, ".hermes", "skills", ReadsSharedDirectory: false),
        new("Kiro CLI", null, null, ".kiro", "skills", ReadsSharedDirectory: false),
        new("Junie", "JUNIE_HOME", null, ".junie", "skills", ReadsSharedDirectory: false),
        new("Grok Build", "GROK_HOME", null, ".grok", "skills", ReadsSharedDirectory: false),
        new("Antigravity", null, null, ".gemini/config", "skills", ReadsSharedDirectory: false),
        new("Deep Agents", null, null, ".deepagents/agent", "skills", ReadsSharedDirectory: true),
        new("Qwen Code", "QWEN_HOME", null, ".qwen", "skills", ReadsSharedDirectory: true),
        new("Kimi Code CLI", null, null, null, "skills", ReadsSharedDirectory: true),
    ];

    /// <summary>Every environment variable that moves a covered folder, including the user home variables.</summary>
    public static IReadOnlyList<string> EnvironmentVariables { get; } =
    [
        "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH",
        .. Agents.Where(static agent => agent.HomeVariable is not null).Select(static agent => agent.HomeVariable!).Distinct(),
    ];

    /// <summary>Resolves the folders to scan from the environment, falling back to the process environment for missing keys.</summary>
    public static IReadOnlyList<GlobalSkillRoot> ResolveRoots(IReadOnlyDictionary<string, string?>? environment) =>
        ResolveRoots(environment, OperatingSystem.IsWindows(), ReadProcessVariable);

    /// <summary>Resolves the folders to scan. The shared root, when a user home is known, comes first.</summary>
    /// <param name="environment">The environment. A key that is missing or blank falls back to <paramref name="fallback" />.</param>
    /// <param name="isWindows">Selects the Windows user home order and case-insensitive variable names.</param>
    /// <param name="fallback">Reads a variable when <paramref name="environment" /> has no non-blank value for it.</param>
    public static IReadOnlyList<GlobalSkillRoot> ResolveRoots(
        IReadOnlyDictionary<string, string?>? environment,
        bool isWindows,
        Func<string, string?> fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);

        string? Read(string name) => ReadVariable(environment, name, isWindows, fallback);

        var userHome = ResolveUserHome(Read, isWindows);
        List<(string Path, string Agent, bool IsShared)> folders = [];
        if (userHome is not null)
        {
            var sharedReaders = Agents.Where(static agent => agent.ReadsSharedDirectory).ToList();
            var sharedPath = Combine(userHome, SharedSkillsSubPath);
            if (sharedReaders.Count == 0)
            {
                folders.Add((sharedPath, string.Empty, true));
            }

            foreach (var agent in sharedReaders)
            {
                folders.Add((sharedPath, agent.DisplayName, true));
            }
        }

        foreach (var agent in Agents)
        {
            var home = ResolveAgentHome(agent, userHome, Read);
            if (home is not null)
            {
                folders.Add((Combine(home, agent.SkillsSubPath), agent.DisplayName, false));
            }
        }

        // Folders whose real paths match are one root, read by every agent that names them.
        var roots = new List<(string Path, string RealPath, List<string> Agents, bool IsShared)>();
        foreach (var folder in folders)
        {
            // A path that is not fully qualified on this platform (a relative home) is kept as built and never scanned.
            var absolute = folder.Path;
            var real = Path.IsPathFullyQualified(absolute) && SkillPathResolver.TryResolveRealPath(absolute, out var resolved) ? resolved : absolute;
            var index = roots.FindIndex(root => SkillPathResolver.PathsEqual(root.RealPath, real));
            if (index < 0)
            {
                roots.Add((absolute, real, [], folder.IsShared));
                index = roots.Count - 1;
            }
            else if (folder.IsShared && !roots[index].IsShared)
            {
                roots[index] = (absolute, roots[index].RealPath, roots[index].Agents, true);
            }

            if (folder.Agent.Length > 0 && !roots[index].Agents.Contains(folder.Agent, StringComparer.Ordinal))
            {
                roots[index].Agents.Add(folder.Agent);
            }
        }

        return roots.Select(static root => new GlobalSkillRoot(root.Path, root.RealPath, root.Agents, root.IsShared)).ToList();
    }

    /// <summary>Resolves the user home, or null when no variable and no system profile folder names one.</summary>
    public static string? ResolveUserHome(IReadOnlyDictionary<string, string?>? environment, bool isWindows, Func<string, string?> fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        return ResolveUserHome(name => ReadVariable(environment, name, isWindows, fallback), isWindows);
    }

    private static string? ResolveUserHome(Func<string, string?> read, bool isWindows)
    {
        if (isWindows)
        {
            var drive = read("HOMEDRIVE");
            var path = read("HOMEPATH");
            return read("USERPROFILE")
                ?? read("HOME")
                ?? (drive is not null && path is not null ? drive + path : null);
        }

        return read("HOME") ?? read("USERPROFILE");
    }

    private static string? ResolveAgentHome(GlobalSkillAgentDirectory agent, string? userHome, Func<string, string?> read)
    {
        if (agent.HomeVariable is not null)
        {
            var configured = read(agent.HomeVariable);
            if (configured is not null && Path.IsPathFullyQualified(configured))
            {
                return agent.HomeVariableSuffix is null ? configured : Combine(configured, agent.HomeVariableSuffix);
            }
        }

        return agent.DefaultHome is null || userHome is null ? null : Combine(userHome, agent.DefaultHome);
    }

    private static string? ReadVariable(
        IReadOnlyDictionary<string, string?>? environment,
        string name,
        bool isWindows,
        Func<string, string?> fallback)
    {
        if (environment is not null)
        {
            if (environment.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }

            if (isWindows)
            {
                foreach (var pair in environment)
                {
                    if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value))
                    {
                        return pair.Value.Trim();
                    }
                }
            }
        }

        var fromFallback = fallback(name);
        return string.IsNullOrWhiteSpace(fromFallback) ? null : fromFallback.Trim();
    }

    private static string? ReadProcessVariable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        // A process without a home variable still has a profile folder.
        var homeVariable = OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME";
        return name == homeVariable ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : null;
    }

    private static string Combine(string basePath, string relative) =>
        Path.Combine([basePath, .. relative.Split('/')]);
}
