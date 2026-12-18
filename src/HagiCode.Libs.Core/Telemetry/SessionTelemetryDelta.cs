namespace HagiCode.Libs.Core.Telemetry;

/// <summary>
/// An incremental, mergeable change to a session telemetry record. A delta also is the shape of the accumulated metrics.
/// <para>
/// Merge rules are fixed per field and make the merge commutative and associative, so the order of batches does not matter:
/// counters, byte, token and elapsed totals add; maxima take the maximum; set-like facts (loaded skills) are insert-or-ignore;
/// first and last timestamps take min and max; the end status only moves forward by rank (running, interrupted, failed, completed);
/// token fields that are <see langword="null" /> on both sides stay <see langword="null" /> (empty is not zero);
/// extension counters add and extension labels keep the ordinal maximum; startup facts keep the ordinal minimum of the non-empty values.
/// </para>
/// </summary>
public sealed class SessionTelemetryDelta
{
    /// <summary>Gets an empty delta.</summary>
    public static SessionTelemetryDelta Empty { get; } = new();

    /// <summary>Startup facts.</summary>
    public TelemetryStartupFacts? Startup { get; init; }

    /// <summary>Skills loaded at startup.</summary>
    public IReadOnlyList<TelemetryLoadedSkill> LoadedSkills { get; init; } = [];

    /// <summary>Skill invocations.</summary>
    public IReadOnlyList<TelemetrySkillInvocation> SkillInvocations { get; init; } = [];

    /// <summary>Tool and toolkit aggregates.</summary>
    public IReadOnlyList<TelemetryToolStat> Tools { get; init; } = [];

    /// <summary>Edited-file buckets.</summary>
    public IReadOnlyList<TelemetryEditedFileStat> EditedFiles { get; init; } = [];

    /// <summary>Tokens and cost per model.</summary>
    public IReadOnlyList<TelemetryModelUsage> Models { get; init; } = [];

    /// <summary>Information volume, or <see langword="null" /> when the delta says nothing about it.</summary>
    public TelemetryInformationVolume? Volume { get; init; }

    /// <summary>Process metrics, or <see langword="null" /> when the delta says nothing about them.</summary>
    public TelemetryProcessMetrics? Process { get; init; }

    /// <summary>End status, or <see langword="null" /> when the delta carries none.</summary>
    public SessionTelemetryEndStatus? EndStatus { get; init; }

    /// <summary>Earliest observed event time.</summary>
    public DateTimeOffset? StartedAtUtc { get; init; }

    /// <summary>Latest observed event time.</summary>
    public DateTimeOffset? LastEventAtUtc { get; init; }

    /// <summary>Namespaced extension entries.</summary>
    public IReadOnlyList<TelemetryExtension> Extensions { get; init; } = [];

    /// <summary>Completeness statements.</summary>
    public TelemetryCompleteness Completeness { get; init; } = TelemetryCompleteness.Empty;

    /// <summary>Gets a value indicating whether the delta carries no data and no statement.</summary>
    public bool IsEmpty =>
        Startup is null && LoadedSkills.Count == 0 && SkillInvocations.Count == 0 && Tools.Count == 0 && EditedFiles.Count == 0
        && Models.Count == 0 && Volume is null && Process is null && EndStatus is null && StartedAtUtc is null
        && LastEventAtUtc is null && Extensions.Count == 0 && Completeness.States.Count == 0;

    /// <summary>
    /// Merges this delta with another one. The result lists are sorted by key, so equal inputs give equal output in any order.
    /// </summary>
    /// <param name="other">The other delta.</param>
    /// <returns>A new merged delta.</returns>
    public SessionTelemetryDelta Merge(SessionTelemetryDelta other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new SessionTelemetryDelta
        {
            Startup = MergeStartup(Startup, other.Startup),
            LoadedSkills = LoadedSkills.Concat(other.LoadedSkills)
                .Distinct()
                .OrderBy(static x => x.Name, StringComparer.Ordinal).ThenBy(static x => x.Source, StringComparer.Ordinal).ThenBy(static x => x.Kit, StringComparer.Ordinal)
                .ToArray(),
            SkillInvocations = SkillInvocations.Concat(other.SkillInvocations)
                .GroupBy(static x => (x.Name, x.Phase))
                .Select(static g => new TelemetrySkillInvocation(
                    g.Key.Name,
                    g.Key.Phase,
                    g.Sum(static x => x.Count),
                    Min(g.Select(static x => x.FirstAtUtc)),
                    Max(g.Select(static x => x.LastAtUtc))))
                .OrderBy(static x => x.Name, StringComparer.Ordinal).ThenBy(static x => x.Phase, StringComparer.Ordinal)
                .ToArray(),
            Tools = Tools.Concat(other.Tools)
                .GroupBy(static x => (x.Tool, x.Toolkit))
                .Select(static g => new TelemetryToolStat(
                    g.Key.Tool,
                    g.Key.Toolkit,
                    g.Sum(static x => x.CallCount),
                    g.Sum(static x => x.SuccessCount),
                    g.Sum(static x => x.FailureCount),
                    SumNullable(g.Select(static x => x.TotalElapsedMs)),
                    MaxNullable(g.Select(static x => x.MaxElapsedMs)),
                    g.Sum(static x => x.InputBytes),
                    g.Sum(static x => x.OutputBytes)))
                .OrderBy(static x => x.Tool, StringComparer.Ordinal).ThenBy(static x => x.Toolkit, StringComparer.Ordinal)
                .ToArray(),
            EditedFiles = EditedFiles.Concat(other.EditedFiles)
                .GroupBy(static x => (x.Extension, x.Domain))
                .Select(static g => new TelemetryEditedFileStat(g.Key.Extension, g.Key.Domain, g.Sum(static x => x.Count)))
                .OrderBy(static x => x.Extension, StringComparer.Ordinal).ThenBy(static x => x.Domain, StringComparer.Ordinal)
                .ToArray(),
            Models = Models.Concat(other.Models)
                .GroupBy(static x => x.Model)
                .Select(static g => new TelemetryModelUsage(
                    g.Key,
                    SumNullable(g.Select(static x => x.InputTokens)),
                    SumNullable(g.Select(static x => x.OutputTokens)),
                    SumNullable(g.Select(static x => x.CacheReadTokens)),
                    SumNullable(g.Select(static x => x.CacheWriteTokens)),
                    SumNullable(g.Select(static x => x.EstimatedCostUsd))))
                .OrderBy(static x => x.Model, StringComparer.Ordinal)
                .ToArray(),
            Volume = MergeVolume(Volume, other.Volume),
            Process = MergeProcess(Process, other.Process),
            EndStatus = MergeEndStatus(EndStatus, other.EndStatus),
            StartedAtUtc = Min([StartedAtUtc, other.StartedAtUtc]),
            LastEventAtUtc = Max([LastEventAtUtc, other.LastEventAtUtc]),
            Extensions = MergeExtensions(Extensions, other.Extensions),
            Completeness = Completeness.Merge(other.Completeness),
        };
    }

    private static TelemetryStartupFacts? MergeStartup(TelemetryStartupFacts? a, TelemetryStartupFacts? b)
    {
        if (a is null)
        {
            return b;
        }

        if (b is null)
        {
            return a;
        }

        return new TelemetryStartupFacts(
            MinNonEmpty(a.Hero, b.Hero),
            MinNonEmpty(a.AgentCli, b.AgentCli),
            MinNonEmpty(a.Model, b.Model),
            MinNonEmpty(a.ScenarioKey, b.ScenarioKey),
            MinNonEmpty(a.Phase, b.Phase));
    }

    private static string? MinNonEmpty(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a))
        {
            return string.IsNullOrEmpty(b) ? (a ?? b) : b;
        }

        if (string.IsNullOrEmpty(b))
        {
            return a;
        }

        return string.CompareOrdinal(a, b) <= 0 ? a : b;
    }

    private static TelemetryInformationVolume? MergeVolume(TelemetryInformationVolume? a, TelemetryInformationVolume? b)
    {
        if (a is null)
        {
            return b;
        }

        return b is null
            ? a
            : new TelemetryInformationVolume(a.MessageCount + b.MessageCount, a.StreamingIncrementCount + b.StreamingIncrementCount, a.TotalBytes + b.TotalBytes);
    }

    private static TelemetryProcessMetrics? MergeProcess(TelemetryProcessMetrics? a, TelemetryProcessMetrics? b)
    {
        if (a is null)
        {
            return b;
        }

        return b is null
            ? a
            : new TelemetryProcessMetrics(
                SumNullable([a.TurnCount, b.TurnCount]),
                SumNullable([a.ElapsedMs, b.ElapsedMs]),
                SumNullable([a.UserCorrections, b.UserCorrections]));
    }

    private static SessionTelemetryEndStatus? MergeEndStatus(SessionTelemetryEndStatus? a, SessionTelemetryEndStatus? b)
    {
        if (a is null)
        {
            return b;
        }

        return b is null ? a : (SessionTelemetryEndStatus)Math.Max((int)a.Value, (int)b.Value);
    }

    private static IReadOnlyList<TelemetryExtension> MergeExtensions(IReadOnlyList<TelemetryExtension> a, IReadOnlyList<TelemetryExtension> b)
    {
        var all = a.Concat(b).ToArray();
        var counters = all.Where(static x => x.Counter.HasValue)
            .GroupBy(static x => (x.Namespace, x.Key))
            .Select(static g => new TelemetryExtension(g.Key.Namespace, g.Key.Key, Counter: g.Sum(static x => x.Counter!.Value)));
        var labels = all.Where(static x => x.Label is not null)
            .GroupBy(static x => (x.Namespace, x.Key))
            .Select(static g => new TelemetryExtension(g.Key.Namespace, g.Key.Key, Label: g.Select(static x => x.Label!).Max(StringComparer.Ordinal)));
        return counters.Concat(labels)
            .OrderBy(static x => x.Namespace, StringComparer.Ordinal).ThenBy(static x => x.Key, StringComparer.Ordinal)
            .ThenBy(static x => x.Label is null ? 0 : 1)
            .ToArray();
    }

    private static long? SumNullable(IEnumerable<long?> values)
    {
        long? total = null;
        foreach (var value in values)
        {
            if (value.HasValue)
            {
                total = (total ?? 0) + value.Value;
            }
        }

        return total;
    }

    private static decimal? SumNullable(IEnumerable<decimal?> values)
    {
        decimal? total = null;
        foreach (var value in values)
        {
            if (value.HasValue)
            {
                total = (total ?? 0) + value.Value;
            }
        }

        return total;
    }

    private static long? MaxNullable(IEnumerable<long?> values)
    {
        long? max = null;
        foreach (var value in values)
        {
            if (value.HasValue && (!max.HasValue || value.Value > max.Value))
            {
                max = value;
            }
        }

        return max;
    }

    private static DateTimeOffset? Min(IEnumerable<DateTimeOffset?> values)
    {
        DateTimeOffset? min = null;
        foreach (var value in values)
        {
            if (value.HasValue && (!min.HasValue || value.Value < min.Value))
            {
                min = value;
            }
        }

        return min;
    }

    private static DateTimeOffset? Max(IEnumerable<DateTimeOffset?> values)
    {
        DateTimeOffset? max = null;
        foreach (var value in values)
        {
            if (value.HasValue && (!max.HasValue || value.Value > max.Value))
            {
                max = value;
            }
        }

        return max;
    }
}
