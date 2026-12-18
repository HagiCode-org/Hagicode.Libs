using System.Collections.ObjectModel;

namespace HagiCode.Libs.Core.Telemetry;

/// <summary>
/// The metric groups a session telemetry record is made of. Completeness is tracked per group.
/// </summary>
public enum TelemetryMetricGroup
{
    /// <summary>Kits, skills, Hero, Agent CLI, model, scenario key and phase loaded at startup.</summary>
    StartupLoad = 0,

    /// <summary>Skill invocation counts and times.</summary>
    SkillInvocations = 1,

    /// <summary>Tool and toolkit call counts, outcomes, timing and information volume.</summary>
    ToolCalls = 2,

    /// <summary>Edited files bucketed by extension and domain.</summary>
    EditedFiles = 3,

    /// <summary>Message, streaming-increment and byte counts.</summary>
    InformationVolume = 4,

    /// <summary>Tokens and cost per model.</summary>
    Tokens = 5,

    /// <summary>Turn count, elapsed time and user corrections.</summary>
    Turns = 6,

    /// <summary>End status of the session.</summary>
    EndStatus = 7,
}

/// <summary>
/// How completely a metric group was collected.
/// </summary>
public enum TelemetryCollectionState
{
    /// <summary>Every field of the group is provided by the source.</summary>
    Collected = 0,

    /// <summary>Only some fields of the group are provided, or a gap was detected.</summary>
    Partial = 1,

    /// <summary>The source does not provide the group. Its fields stay empty and are not zero.</summary>
    NotCollected = 2,
}

/// <summary>
/// Per metric group collection state. A group without an entry means "no statement was made".
/// </summary>
public sealed class TelemetryCompleteness
{
    /// <summary>An empty marker that makes no statement about any group.</summary>
    public static TelemetryCompleteness Empty { get; } = new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>());

    private readonly Dictionary<TelemetryMetricGroup, TelemetryCollectionState> _states;

    /// <summary>
    /// Creates a marker from explicit group states.
    /// </summary>
    /// <param name="states">The states by group.</param>
    public TelemetryCompleteness(IReadOnlyDictionary<TelemetryMetricGroup, TelemetryCollectionState> states)
    {
        ArgumentNullException.ThrowIfNull(states);
        _states = new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>(states);
    }

    /// <summary>Creates a marker that states every metric group as the same state.</summary>
    public static TelemetryCompleteness ForAll(TelemetryCollectionState state)
    {
        var states = new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>();
        foreach (var group in Enum.GetValues<TelemetryMetricGroup>())
        {
            states[group] = state;
        }

        return new TelemetryCompleteness(states);
    }

    /// <summary>Creates a marker that states one group.</summary>
    public static TelemetryCompleteness For(TelemetryMetricGroup group, TelemetryCollectionState state) =>
        new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState> { [group] = state });

    /// <summary>Gets the stated groups.</summary>
    public IReadOnlyDictionary<TelemetryMetricGroup, TelemetryCollectionState> States => new ReadOnlyDictionary<TelemetryMetricGroup, TelemetryCollectionState>(_states);

    /// <summary>Gets the state of a group, or <see langword="null" /> when none was stated.</summary>
    public TelemetryCollectionState? Get(TelemetryMetricGroup group) => _states.TryGetValue(group, out var state) ? state : null;

    /// <summary>
    /// Merges two markers. Groups stated by only one side keep that state. Groups stated by both sides keep the state
    /// when equal and become <see cref="TelemetryCollectionState.Partial" /> otherwise. The merge is commutative and associative.
    /// </summary>
    public TelemetryCompleteness Merge(TelemetryCompleteness other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var merged = new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>(_states);
        foreach (var (group, state) in other._states)
        {
            merged[group] = merged.TryGetValue(group, out var existing) && existing != state
                ? TelemetryCollectionState.Partial
                : state;
        }

        return new TelemetryCompleteness(merged);
    }

    /// <summary>Returns a copy where the given group is marked partial.</summary>
    public TelemetryCompleteness WithPartial(TelemetryMetricGroup group) => WithState(group, TelemetryCollectionState.Partial);

    private TelemetryCompleteness WithState(TelemetryMetricGroup group, TelemetryCollectionState state)
    {
        var copy = new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>(_states) { [group] = state };
        return new TelemetryCompleteness(copy);
    }
}
