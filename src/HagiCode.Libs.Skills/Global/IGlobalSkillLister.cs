namespace HagiCode.Libs.Skills.Global;

/// <summary>
/// Lists the skills installed globally for the agents HagiCode supports, by reading their global skill folders and the shared
/// <c>~/.agents/skills</c> folder in-process. Listing never starts a process and never creates, changes or deletes files.
/// </summary>
public interface IGlobalSkillLister
{
    /// <summary>Lists the installed global skills, one entry per scope and name, sorted by name.</summary>
    /// <param name="environment">
    /// The environment the agents run with. A key that is missing or blank falls back to the process environment. Null uses only the
    /// process environment.
    /// </param>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>The entries. Missing or unreadable folders are skipped, so the result is empty rather than an error when nothing is found.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    Task<IReadOnlyList<GlobalSkillEntry>> ListAsync(
        IReadOnlyDictionary<string, string?>? environment,
        CancellationToken cancellationToken = default);
}

/// <summary>One installed global skill.</summary>
/// <param name="Name">The front matter <c>name</c> of its <c>SKILL.md</c>, or the folder name when the front matter has none.</param>
/// <param name="Path">The absolute path of the skill folder. The shared <c>~/.agents/skills</c> copy is preferred when one exists.</param>
/// <param name="Scope">Always <see cref="GlobalScope" />.</param>
/// <param name="Agents">The display names of the agents whose folders hold the skill, without duplicates, sorted.</param>
public sealed record GlobalSkillEntry(string Name, string Path, string Scope, IReadOnlyList<string> Agents)
{
    /// <summary>The scope of every entry returned by <see cref="IGlobalSkillLister" />.</summary>
    public const string GlobalScope = "global";
}
