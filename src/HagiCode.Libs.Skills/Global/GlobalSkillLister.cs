using HagiCode.Libs.Skills.Discovery;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HagiCode.Libs.Skills.Global;

/// <summary>
/// Lists installed global skills from the folders in <see cref="GlobalSkillAgentDirectories" />. Each folder is scanned one level deep
/// with a private <see cref="SkillFolderScanner" />, so a host that replaces <see cref="ISkillFolderScanner" /> does not change the
/// listing. Lock files of the skills CLI are never read.
/// </summary>
public sealed class GlobalSkillLister : IGlobalSkillLister
{
    private readonly SkillFolderScanner _scanner = new();
    private readonly SkillDocumentParser _parser = new();
    private readonly ILogger<GlobalSkillLister> _logger;

    /// <summary>Creates a lister. A null logger discards diagnostics.</summary>
    public GlobalSkillLister(ILogger<GlobalSkillLister>? logger = null)
    {
        _logger = logger ?? NullLogger<GlobalSkillLister>.Instance;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<GlobalSkillEntry>> ListAsync(
        IReadOnlyDictionary<string, string?>? environment,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => List(GlobalSkillAgentDirectories.ResolveRoots(environment), cancellationToken), cancellationToken);

    /// <summary>Lists the skills in the given roots. The roots come from <see cref="GlobalSkillAgentDirectories.ResolveRoots(IReadOnlyDictionary{string, string?}?, bool, Func{string, string?})" />.</summary>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public IReadOnlyList<GlobalSkillEntry> List(IReadOnlyList<GlobalSkillRoot> roots, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(roots);

        var byName = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        var byRealPath = new List<(string RealPath, Accumulator Entry)>();
        var internalLinks = new List<(GlobalSkillRoot Root, string RealPath, string Slug)>();

        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Path.IsPathFullyQualified(root.Path))
            {
                _logger.LogDebug("Skipping global skill folder {Path}: it is not an absolute path", root.Path);
                continue;
            }

            var result = _scanner.Scan(root.Path, cancellationToken);
            if (!result.Succeeded)
            {
                _logger.LogDebug("Skipping global skill folder {Path}: {Failure}", root.Path, result.Failure);
                continue;
            }

            if (result.Truncated)
            {
                _logger.LogDebug(
                    "Global skill folder {Path} holds more than {Limit} skills; only the first are listed",
                    root.Path,
                    SkillFolderLimits.MaxSkillsPerFolder);
            }

            foreach (var skill in result.Skills)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsEscapingLink(skill))
                {
                    if (!SkillPathResolver.TryResolveRealPath(skill.Path, out var real) || !Directory.Exists(real))
                    {
                        _logger.LogDebug("Skipping skill link {Path}: its target cannot be resolved", skill.Path);
                        continue;
                    }

                    if (roots.Any(covered => SkillPathResolver.IsWithin(real, covered.RealPath)))
                    {
                        // Attributed once every covered folder has been scanned and the target's entry is known.
                        internalLinks.Add((root, real, skill.Slug));
                        continue;
                    }

                    // A link to a folder outside every covered root: only its SKILL.md front matter is read.
                    AddExternal(byName, root, skill.Slug, linkPath: skill.Path, realPath: real);
                    continue;
                }

                var name = skill.Name ?? skill.Slug;
                var entry = Add(byName, name, skill.Path, root);
                if (SkillPathResolver.TryResolveRealPath(skill.Path, out var skillReal))
                {
                    byRealPath.Add((skillReal, entry));
                }
            }
        }

        foreach (var link in internalLinks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = byRealPath.FirstOrDefault(candidate => SkillPathResolver.PathsEqual(candidate.RealPath, link.RealPath)).Entry;
            if (target is not null)
            {
                target.AddAgents(link.Root);
                continue;
            }

            // The target lies in a covered folder but is not one of its listed skills (hidden or nested), so it is read like an
            // external skill, under its real path.
            AddExternal(byName, link.Root, link.Slug, linkPath: link.RealPath, realPath: link.RealPath);
        }

        return byName.Values
            .Select(static entry => entry.ToEntry())
            .OrderBy(static entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static entry => entry.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsEscapingLink(DiscoveredSkill skill) =>
        skill.Problems.Any(static problem => problem.Code == SkillProblemCodes.UnsafeLink) && SkillPathResolver.IsLink(skill.Path);

    private void AddExternal(Dictionary<string, Accumulator> byName, GlobalSkillRoot root, string slug, string linkPath, string realPath)
    {
        var skillFile = Path.Combine(realPath, SkillDocumentParser.SkillFileName);
        if (!File.Exists(skillFile))
        {
            _logger.LogDebug("Skipping skill link {Path}: its target holds no {File}", linkPath, SkillDocumentParser.SkillFileName);
            return;
        }

        var metadata = _parser.ParseFile(skillFile);
        Add(byName, metadata.Name ?? slug, linkPath, root);
    }

    private static Accumulator Add(Dictionary<string, Accumulator> byName, string name, string path, GlobalSkillRoot root)
    {
        if (!byName.TryGetValue(name, out var entry))
        {
            entry = new Accumulator(name, path, root.IsShared);
            byName.Add(name, entry);
        }
        else if (root.IsShared && !entry.PathIsShared)
        {
            entry.UseSharedPath(path);
        }

        entry.AddAgents(root);
        return entry;
    }

    private sealed class Accumulator(string name, string path, bool pathIsShared)
    {
        private readonly SortedSet<string> _agents = new(StringComparer.Ordinal);

        public string Name { get; } = name;

        public string Path { get; private set; } = path;

        public bool PathIsShared { get; private set; } = pathIsShared;

        public void UseSharedPath(string path)
        {
            Path = path;
            PathIsShared = true;
        }

        public void AddAgents(GlobalSkillRoot root) => _agents.UnionWith(root.Agents);

        public GlobalSkillEntry ToEntry() => new(Name, Path, GlobalSkillEntry.GlobalScope, _agents.ToList());
    }
}
