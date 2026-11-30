using System.Text.Json;
using HagiCode.Libs.Core.AgentWork;

namespace HagiCode.Libs.Providers.OpenCode;

/// <summary>
/// The agent work settings of one turn: where snapshots are delivered and how long the turn may be held open for running children.
/// </summary>
/// <param name="Emit">Receives each changed snapshot, in stream order, on the turn's reading thread. It must not block.</param>
/// <param name="WaitTimeout">How long a held turn waits for its children after the prompt completed. Positive, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
/// <param name="SettleInterval">How long a turn with subagents waits, once none is active, for more updates. Zero or positive.</param>
public sealed record OpenCodeAgentWorkTurn(Action<AgentWorkSnapshot> Emit, TimeSpan WaitTimeout, TimeSpan SettleInterval)
{
    /// <summary>
    /// Rejects timeouts the hold-open loop cannot use. The provider calls it before any request is sent.
    /// </summary>
    public void Validate()
    {
        ValidateTimeouts(WaitTimeout, SettleInterval);
    }

    internal static void ValidateTimeouts(TimeSpan waitTimeout, TimeSpan settleInterval)
    {
        if (waitTimeout != Timeout.InfiniteTimeSpan && waitTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                "AgentWorkWaitTimeout",
                waitTimeout,
                "AgentWorkWaitTimeout must be positive or Timeout.InfiniteTimeSpan.");
        }

        if (settleInterval == Timeout.InfiniteTimeSpan || settleInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                "AgentWorkSettleInterval",
                settleInterval,
                "AgentWorkSettleInterval must be zero or positive and finite.");
        }
    }
}

/// <summary>
/// Tracks the subagents of one prompted OpenCode session from ACP updates. A subagent is announced by a <c>subagent</c> tool call
/// whose raw output names the child session. Later updates tagged with <c>opencode/child-session</c> metadata refresh the item.
/// The child's result arrives as an untagged message on the prompted session after the prompt completed, and completes the item.
/// Child updates never enter the prompted session's transcript; the tracker only observes.
/// </summary>
internal sealed class OpenCodeAgentWorkTracker
{
    /// <summary>The provider key that prefixes every item id of an OpenCode run.</summary>
    internal const string ProviderKey = "opencode";

    /// <summary>The longest title kept, in characters, including the ellipsis.</summary>
    internal const int MaxTitleLength = 200;

    /// <summary>The longest summary kept, in characters, including the ellipsis.</summary>
    internal const int MaxSummaryLength = 4000;

    private const string SubagentToolName = "subagent";

    private readonly object _gate = new();
    private readonly string _promptedSessionId;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, ChildRecord> _children = new(StringComparer.Ordinal);
    private readonly List<ChildRecord> _order = [];
    private string? _lastSignature;
    private long _sequence;
    private bool _holding;
    private bool _promptCompleted;

    /// <summary>
    /// Creates a tracker for one turn of <paramref name="promptedSessionId"/>.
    /// </summary>
    /// <param name="promptedSessionId">The session the turn prompts. Its subagents are the items.</param>
    /// <param name="timeProvider">The clock for start and end times, or <see langword="null"/> for the system clock.</param>
    public OpenCodeAgentWorkTracker(string promptedSessionId, TimeProvider? timeProvider = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(promptedSessionId);
        _promptedSessionId = promptedSessionId;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Whether a tracked subagent is still starting or running.
    /// </summary>
    public bool HasActiveWork
    {
        get
        {
            lock (_gate)
            {
                return _order.Exists(static record => AgentWorkStatuses.IsActive(record.Status));
            }
        }
    }

    /// <summary>
    /// Whether the turn has announced at least one subagent.
    /// </summary>
    public bool HasChildren
    {
        get
        {
            lock (_gate)
            {
                return _order.Count > 0;
            }
        }
    }

    /// <summary>
    /// Records that the prompt of the turn completed. From then on, an untagged agent message is the late result of a subagent.
    /// </summary>
    public void MarkPromptCompleted()
    {
        lock (_gate)
        {
            _promptCompleted = true;
        }
    }

    /// <summary>
    /// Observes one <c>session/update</c> of the prompted session. Updates that change no subagent change nothing.
    /// </summary>
    /// <param name="parameters">The <c>params</c> of the notification.</param>
    /// <param name="update">The <c>update</c> object of the notification.</param>
    public void ObserveUpdate(JsonElement parameters, JsonElement update)
    {
        if (update.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        lock (_gate)
        {
            if (OpenCodeAcpMessageMapper.TryGetChildSessionMeta(parameters, update, out var meta))
            {
                ObserveChildMetadata(meta);
                return;
            }

            var kind = OpenCodeAcpMessageMapper.ReadString(update, "sessionUpdate");
            if (kind is "tool_call" or "tool_call_update" && IsSubagentToolCall(update))
            {
                ObserveSubagentToolCall(update);
                return;
            }

            if (kind == "agent_message_chunk" && _promptCompleted)
            {
                CompleteActiveWithResult(OpenCodeAcpMessageMapper.ReadContentText(update));
            }
        }
    }

    /// <summary>
    /// Returns the complete list of agent work when it differs from the list last returned, or <see langword="null"/> when nothing
    /// changed. A turn that has observed no subagent returns <see langword="null"/>, so an empty list is never the first snapshot.
    /// </summary>
    public AgentWorkSnapshot? TakeSnapshot()
    {
        lock (_gate)
        {
            var items = BuildItems();
            if (items.Count == 0 && _lastSignature is null)
            {
                return null;
            }

            var signature = JsonSerializer.Serialize(items, AgentWorkSnapshot.JsonOptions);
            if (string.Equals(signature, _lastSignature, StringComparison.Ordinal))
            {
                return null;
            }

            _lastSignature = signature;
            _sequence++;
            return new AgentWorkSnapshot(_sequence, items);
        }
    }

    /// <summary>
    /// Marks the active subagents as blocking completion while the turn is held open for them.
    /// </summary>
    public void HoldActive()
    {
        lock (_gate)
        {
            _holding = true;
        }
    }

    /// <summary>
    /// Ends the hold once no subagent is active. The items no longer block completion.
    /// </summary>
    public void ReleaseHold()
    {
        lock (_gate)
        {
            _holding = false;
        }
    }

    /// <summary>
    /// Stops every active subagent, because the turn ends before it finished. The hold ends with them.
    /// </summary>
    public void StopActive()
    {
        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            foreach (var record in _order.Where(static record => AgentWorkStatuses.IsActive(record.Status)))
            {
                record.Status = AgentWorkStatuses.Stopped;
                record.EndedAt = now;
            }

            _holding = false;
        }
    }

    private static bool IsSubagentToolCall(JsonElement update)
    {
        if (string.Equals(OpenCodeAcpMessageMapper.ReadString(update, "name"), SubagentToolName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(OpenCodeAcpMessageMapper.ReadString(update, "title"), SubagentToolName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return update.TryGetProperty("rawInput", out var rawInput) &&
               rawInput.ValueKind == JsonValueKind.Object &&
               rawInput.TryGetProperty("subagent_type", out _);
    }

    private void ObserveSubagentToolCall(JsonElement update)
    {
        var childSessionId = ReadChildSessionIdFromToolOutput(update);
        if (childSessionId is null)
        {
            return;
        }

        if (!_children.TryGetValue(childSessionId, out var record))
        {
            record = new ChildRecord(childSessionId, _timeProvider.GetUtcNow())
            {
                Title = Truncate(ReadToolTitle(update), MaxTitleLength) ?? string.Empty,
            };
            _children[childSessionId] = record;
            _order.Add(record);
        }

        switch (OpenCodeAcpMessageMapper.ReadString(update, "status"))
        {
            case "failed":
                ApplyStatus(record, AgentWorkStatuses.Failed, ReadToolFailure(update));
                break;
            case "in_progress":
            case "running":
                ApplyStatus(record, AgentWorkStatuses.Running, null);
                break;
            default:
                // The subagent tool returns at once. Its result reaches the prompted session later, so it does not complete the item.
                ApplyStatus(record, AgentWorkStatuses.Running, null);
                break;
        }
    }

    private void ObserveChildMetadata(JsonElement meta)
    {
        var childSessionId = OpenCodeAcpMessageMapper.ReadString(meta, "id");
        if (childSessionId is null)
        {
            return;
        }

        if (!_children.TryGetValue(childSessionId, out var record))
        {
            // A child the subagent tool call did not announce is created from its metadata, and the run does not fail.
            record = new ChildRecord(childSessionId, _timeProvider.GetUtcNow())
            {
                Title = Truncate(OpenCodeAcpMessageMapper.ReadString(meta, "title"), MaxTitleLength) ?? string.Empty,
                ParentSessionId = ResolveParentChild(OpenCodeAcpMessageMapper.ReadString(meta, "parentID")),
            };
            _children[childSessionId] = record;
            _order.Add(record);
        }
        else
        {
            var title = Truncate(OpenCodeAcpMessageMapper.ReadString(meta, "title"), MaxTitleLength);
            if (!string.IsNullOrEmpty(title))
            {
                record.Title = title;
            }
        }

        ApplyStatus(record, AgentWorkStatuses.Running, null);
    }

    /// <summary>
    /// Completes every active subagent with the late result of the prompted session. A terminal status is not changed.
    /// </summary>
    private void CompleteActiveWithResult(string? resultText)
    {
        var active = _order.Where(static record => AgentWorkStatuses.IsActive(record.Status)).ToArray();
        foreach (var record in active)
        {
            ApplyStatus(record, AgentWorkStatuses.Completed, resultText);
        }
    }

    private string? ResolveParentChild(string? parentSessionId)
    {
        if (parentSessionId is null || string.Equals(parentSessionId, _promptedSessionId, StringComparison.Ordinal))
        {
            return null;
        }

        // A deeper child is listed under the top-level child, because the display shows one level below the main agent.
        return _children.TryGetValue(parentSessionId, out var parent)
            ? parent.ParentSessionId ?? parent.SessionId
            : null;
    }

    private void ApplyStatus(ChildRecord record, string status, string? summary)
    {
        if (record.Status == status)
        {
            if (IsFinished(status) && record.Summary is null && summary is not null)
            {
                record.Summary = Truncate(summary, MaxSummaryLength);
            }

            return;
        }

        if (AgentWorkStatuses.IsActive(status))
        {
            // A finished child that starts again reopens its own item.
            if (IsFinished(record.Status))
            {
                record.EndedAt = null;
                record.Summary = null;
            }

            record.Status = status;
            return;
        }

        // A finished result is kept: a later stop does not downgrade a completed or failed child.
        if (IsFinished(record.Status))
        {
            return;
        }

        record.Status = status;
        record.EndedAt = _timeProvider.GetUtcNow();
        record.Summary = Truncate(summary, MaxSummaryLength);
    }

    private List<AgentWorkItem> BuildItems()
    {
        var items = new List<AgentWorkItem>(_order.Count);
        foreach (var record in _order)
        {
            items.Add(new AgentWorkItem(
                Id: PrefixId(record.SessionId),
                Kind: AgentWorkKinds.Subagent,
                ParentId: record.ParentSessionId is null ? null : PrefixId(record.ParentSessionId),
                Status: record.Status,
                Title: record.Title,
                Detail: null,
                StartedAt: record.StartedAt,
                EndedAt: record.EndedAt,
                DeadlineAt: null,
                Summary: record.Summary,
                Usage: BuildUsage(record),
                ToolUseId: null,
                BlocksCompletion: _holding && AgentWorkStatuses.IsActive(record.Status)));
        }

        return items;
    }

    private static AgentWorkUsage? BuildUsage(ChildRecord record)
    {
        // Only the duration is known for a child: OpenCode reports no per-child usage or tool count.
        long? durationMs = record.EndedAt is { } endedAt
            ? (long)(endedAt - record.StartedAt).TotalMilliseconds
            : null;
        return durationMs is null
            ? null
            : new AgentWorkUsage(TotalTokens: null, ToolUses: null, DurationMs: durationMs);
    }

    private static string? ReadChildSessionIdFromToolOutput(JsonElement update)
    {
        if (update.TryGetProperty("rawOutput", out var rawOutput) &&
            rawOutput.ValueKind == JsonValueKind.Object &&
            rawOutput.TryGetProperty("metadata", out var metadata) &&
            metadata.ValueKind == JsonValueKind.Object)
        {
            return OpenCodeAcpMessageMapper.ReadString(metadata, "sessionID");
        }

        return null;
    }

    private static string? ReadToolTitle(JsonElement update)
    {
        if (update.TryGetProperty("rawInput", out var rawInput) &&
            rawInput.ValueKind == JsonValueKind.Object &&
            OpenCodeAcpMessageMapper.ReadString(rawInput, "description") is { Length: > 0 } description)
        {
            return description;
        }

        return OpenCodeAcpMessageMapper.ReadString(update, "title") ?? SubagentToolName;
    }

    private static string? ReadToolFailure(JsonElement update)
    {
        return update.TryGetProperty("rawOutput", out var rawOutput) && rawOutput.ValueKind == JsonValueKind.String
            ? rawOutput.GetString()
            : null;
    }

    private static bool IsFinished(string status)
    {
        return status is AgentWorkStatuses.Completed or AgentWorkStatuses.Failed or AgentWorkStatuses.Stopped;
    }

    private static string PrefixId(string sessionId) => $"{ProviderKey}:{sessionId}";

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";
    }

    private sealed class ChildRecord(string sessionId, DateTimeOffset startedAt)
    {
        public string SessionId { get; } = sessionId;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public string? ParentSessionId { get; init; }

        public string Status { get; set; } = AgentWorkStatuses.Starting;

        public string Title { get; set; } = string.Empty;

        public DateTimeOffset? EndedAt { get; set; }

        public string? Summary { get; set; }
    }
}
