using System.Text;
using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Telemetry;
using ManagedCode.CodexSharpSDK.Models;

namespace HagiCode.Libs.Providers.Codex;

/// <summary>
/// Extracts session telemetry from Codex events. Accepts the typed <see cref="ThreadEvent" /> stream (<see cref="Extract(ThreadEvent)" />),
/// and <see cref="CliMessage" /> values whose content is the <c>codex exec --json</c> event shape
/// (<c>turn.started</c>, <c>turn.completed</c> with <c>usage</c>, <c>item.started</c>, <c>item.completed</c>).
/// <para>
/// Collected: tool calls (<c>command_execution</c>, <c>mcp_tool_call</c> with its server, <c>file_change</c>, <c>web_search</c>) with count, outcome and
/// input and output byte lengths; edited files from <c>file_change</c> items; completed agent messages and item updates as information volume;
/// input, output and cached-input tokens of each completed turn; turn count.
/// Not provided: startup load, skill invocations, tool timing, cache write tokens, cost, the model name (tokens are keyed <c>unknown</c>), end status of the session.
/// </para>
/// </summary>
public sealed class CodexTelemetryExtractor : SessionTelemetryExtractorBase
{
    internal const string Name = "codex";
    internal const string UnknownModel = "unknown";

    private readonly HashSet<string> _startedItems = new(StringComparer.Ordinal);

    /// <summary>Gets the capabilities of the Codex extractor.</summary>
    public static TelemetryCompleteness CodexCapabilities { get; } = new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
    {
        [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.ToolCalls] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EditedFiles] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.InformationVolume] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.Tokens] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.Turns] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EndStatus] = TelemetryCollectionState.NotCollected,
    });

    /// <inheritdoc />
    public override string ProviderName => Name;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => CodexCapabilities;

    /// <summary>Extracts telemetry from a typed Codex event. Never throws.</summary>
    /// <param name="threadEvent">The event.</param>
    /// <returns>The extraction.</returns>
    public TelemetryExtraction Extract(ThreadEvent threadEvent)
    {
        try
        {
            return threadEvent switch
            {
                TurnStartedEvent => TurnStarted(),
                TurnCompletedEvent completed => TurnCompleted(completed.Usage.InputTokens, completed.Usage.CachedInputTokens, completed.Usage.OutputTokens),
                TurnFailedEvent => TelemetryExtraction.None,
                ItemStartedEvent started => FromTypedItem(started.Item, completed: false),
                ItemUpdatedEvent => ItemUpdated(),
                ItemCompletedEvent completed => FromTypedItem(completed.Item, completed: true),
                _ => TelemetryExtraction.None,
            };
        }
        catch (Exception)
        {
            return Rejected();
        }
    }

    /// <inheritdoc />
    protected override TelemetryExtraction ExtractCore(CliMessage message)
    {
        var content = message.Content;
        if (content.ValueKind != JsonValueKind.Object)
        {
            return Rejected();
        }

        var type = GetString(content, "type") ?? message.Type;
        switch (type)
        {
            case "turn.started":
                return TurnStarted();
            case "turn.completed":
                if (content.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    return TurnCompleted(GetLong(usage, "input_tokens"), GetLong(usage, "cached_input_tokens"), GetLong(usage, "output_tokens"));
                }

                return TurnCompleted(null, null, null);
            case "item.updated":
                return ItemUpdated();
            case "item.started":
            case "item.completed":
                if (!content.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
                {
                    return Rejected();
                }

                return FromJsonItem(item, type == "item.completed");
            default:
                return TelemetryExtraction.None;
        }
    }

    private static TelemetryExtraction TurnStarted() => new(new SessionTelemetryDelta { Process = new TelemetryProcessMetrics(TurnCount: 1) });

    private static TelemetryExtraction TurnCompleted(long? input, long? cached, long? output)
    {
        if (input is null && cached is null && output is null)
        {
            return TelemetryExtraction.None;
        }

        return new TelemetryExtraction(new SessionTelemetryDelta
        {
            Models = [new TelemetryModelUsage(UnknownModel, input, output, cached)],
        });
    }

    private static TelemetryExtraction ItemUpdated() =>
        new(new SessionTelemetryDelta { Volume = new TelemetryInformationVolume(0, 1, 0) });

    private TelemetryExtraction FromTypedItem(ThreadItem item, bool completed)
    {
        switch (item)
        {
            case AgentMessageItem agent when completed:
                return AgentMessage(item.Id, Encoding.UTF8.GetByteCount(agent.Text ?? string.Empty));
            case CommandExecutionItem command:
                return Tool(item.Id, "command_execution", string.Empty, completed,
                    InProgress(command.Status), command.Status == CommandExecutionStatus.Completed && (command.ExitCode ?? 0) == 0,
                    Encoding.UTF8.GetByteCount(command.Command ?? string.Empty), Encoding.UTF8.GetByteCount(command.AggregatedOutput ?? string.Empty), []);
            case FileChangeItem file:
                return Tool(item.Id, "file_change", string.Empty, completed, file.Status == PatchApplyStatus.InProgress,
                    file.Status == PatchApplyStatus.Completed, 0, 0, file.Changes.Select(static x => x.Path).ToArray());
            case McpToolCallItem mcp:
                return Tool(item.Id, ToolNameSanitizer.Safe(mcp.Tool, "mcp_tool_call"), ToolNameSanitizer.Safe(mcp.Server, string.Empty), completed,
                    mcp.Status == McpToolCallStatus.InProgress, mcp.Status == McpToolCallStatus.Completed,
                    mcp.Arguments is null ? 0 : Encoding.UTF8.GetByteCount(mcp.Arguments.ToJsonString()),
                    mcp.Result is null ? 0 : mcp.Result.Content.Sum(static x => Encoding.UTF8.GetByteCount(x.ToJsonString())), []);
            case WebSearchItem search:
                return Tool(item.Id, "web_search", string.Empty, completed, !completed, true, Encoding.UTF8.GetByteCount(search.Query ?? string.Empty), 0, []);
            default:
                return TelemetryExtraction.None;
        }
    }

    private static bool InProgress(CommandExecutionStatus status) => status == CommandExecutionStatus.InProgress;

    private TelemetryExtraction FromJsonItem(JsonElement item, bool completed)
    {
        var type = GetString(item, "type");
        var id = GetString(item, "id") ?? string.Empty;
        var status = GetString(item, "status");
        var inProgress = string.Equals(status, "in_progress", StringComparison.Ordinal);
        switch (type)
        {
            case "agent_message" when completed:
                return AgentMessage(id, Encoding.UTF8.GetByteCount(GetString(item, "text") ?? string.Empty));
            case "command_execution":
            {
                var exit = GetLong(item, "exit_code");
                var ok = string.Equals(status, "completed", StringComparison.Ordinal) && (exit ?? 0) == 0;
                return Tool(id, "command_execution", string.Empty, completed, inProgress, ok,
                    Encoding.UTF8.GetByteCount(GetString(item, "command") ?? string.Empty),
                    Encoding.UTF8.GetByteCount(GetString(item, "aggregated_output") ?? string.Empty), []);
            }

            case "file_change":
            {
                var paths = new List<string>();
                if (item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
                {
                    foreach (var change in changes.EnumerateArray())
                    {
                        paths.Add(GetString(change, "path") ?? string.Empty);
                    }
                }

                return Tool(id, "file_change", string.Empty, completed, inProgress, string.Equals(status, "completed", StringComparison.Ordinal), 0, 0, paths);
            }

            case "mcp_tool_call":
            {
                var input = item.TryGetProperty("arguments", out var args) ? ByteLength(args) : 0;
                var output = item.TryGetProperty("result", out var result) ? ByteLength(result) : 0;
                return Tool(id, ToolNameSanitizer.Safe(GetString(item, "tool"), "mcp_tool_call"), ToolNameSanitizer.Safe(GetString(item, "server"), string.Empty),
                    completed, inProgress, string.Equals(status, "completed", StringComparison.Ordinal), input, output, []);
            }

            case "web_search":
                return Tool(id, "web_search", string.Empty, completed, !completed, true, Encoding.UTF8.GetByteCount(GetString(item, "query") ?? string.Empty), 0, []);
            default:
                return TelemetryExtraction.None;
        }
    }

    private static TelemetryExtraction AgentMessage(string id, long bytes) =>
        new(new SessionTelemetryDelta { Volume = new TelemetryInformationVolume(1, 0, bytes) }, id.Length == 0 ? null : $"codex:{id}:message");

    private TelemetryExtraction Tool(
        string id, string tool, string toolkit, bool completed, bool inProgress, bool succeeded, long inputBytes, long outputBytes, IReadOnlyList<string> paths)
    {
        var tools = new List<TelemetryToolStat>();
        var key = id.Length == 0 ? null : $"codex:{id}:{(completed ? "completed" : "started")}";
        var firstSight = id.Length == 0 || _startedItems.Add(id);
        if (firstSight)
        {
            tools.Add(new TelemetryToolStat(tool, toolkit, 1, 0, 0, InputBytes: inputBytes));
        }

        var edited = new List<TelemetryEditedFileStat>();
        if (completed && !inProgress)
        {
            tools.Add(new TelemetryToolStat(tool, toolkit, 0, succeeded ? 1 : 0, succeeded ? 0 : 1, OutputBytes: outputBytes));
            if (succeeded && tool == "file_change")
            {
                foreach (var path in paths)
                {
                    edited.AddRange(EditedFileClassifier.ToDelta(path).EditedFiles);
                }
            }
        }

        return new TelemetryExtraction(new SessionTelemetryDelta { Tools = tools, EditedFiles = edited }, key);
    }
}

/// <summary>
/// Creates Codex telemetry extractors. Discovered by the provider assembly scan.
/// </summary>
public sealed class CodexTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    /// <inheritdoc />
    public override string ProviderName => CodexTelemetryExtractor.Name;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => CodexTelemetryExtractor.CodexCapabilities;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new CodexTelemetryExtractor();
}
