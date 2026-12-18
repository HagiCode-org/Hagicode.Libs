using System.Text;
using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Telemetry;

/// <summary>
/// Shared extraction for providers whose <see cref="CliMessage" /> stream comes from the ACP message mappers
/// (<c>assistant</c>, <c>assistant.thought</c>, <c>tool.call</c>, <c>tool.update</c>, <c>tool.completed</c>, <c>tool.failed</c>,
/// <c>terminal.completed</c>, <c>terminal.failed</c>): Codebuddy, DeepAgents and Dsh.
/// <para>
/// Collected: tool calls (count, outcome, input and output byte lengths, MCP service), edited files (extension and domain of the
/// tool's locations), message and streaming-increment counts with byte lengths, and turns (one per terminal message).
/// Not provided by these streams: startup load, skill invocations, tokens, tool timing, end status of the whole session.
/// </para>
/// </summary>
public abstract class AcpToolStreamTelemetryExtractorBase : SessionTelemetryExtractorBase
{
    private static readonly string[] EditKinds = ["edit", "write", "create", "delete", "move"];
    private static readonly string[] PathProperties = ["path", "file_path", "filePath", "file", "target_file"];

    private readonly Dictionary<string, ToolState> _tools = new(StringComparer.Ordinal);
    private string? _openMessageType;

    /// <summary>Gets the capabilities shared by the ACP tool-stream providers.</summary>
    protected static TelemetryCompleteness AcpCapabilities { get; } = new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
    {
        [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.ToolCalls] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EditedFiles] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.InformationVolume] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.Tokens] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.Turns] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EndStatus] = TelemetryCollectionState.NotCollected,
    });

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => AcpCapabilities;

    /// <inheritdoc />
    protected override TelemetryExtraction ExtractCore(CliMessage message)
    {
        var content = message.Content;
        if (content.ValueKind != JsonValueKind.Object)
        {
            return Rejected();
        }

        var type = message.Type ?? string.Empty;
        var closesRun = true;
        TelemetryExtraction result;
        switch (type)
        {
            case "assistant":
            case "assistant.thought":
                closesRun = false;
                result = ExtractChunk(type, content);
                break;
            case "tool.call":
            case "tool.update":
            case "tool.completed":
            case "tool.failed":
                result = ExtractTool(type, content);
                break;
            case "terminal.completed":
            case "terminal.failed":
                result = new TelemetryExtraction(new SessionTelemetryDelta
                {
                    Process = new TelemetryProcessMetrics(TurnCount: 1),
                    Volume = new TelemetryInformationVolume(1, 0, ByteLength(content)),
                });
                break;
            default:
                result = TelemetryExtraction.None;
                break;
        }

        if (closesRun)
        {
            _openMessageType = null;
        }

        return result;
    }

    private TelemetryExtraction ExtractChunk(string type, JsonElement content)
    {
        var opensMessage = !string.Equals(_openMessageType, type, StringComparison.Ordinal);
        _openMessageType = type;
        var text = GetString(content, "text");
        var bytes = text is null ? 0 : Encoding.UTF8.GetByteCount(text);
        return new TelemetryExtraction(new SessionTelemetryDelta
        {
            Volume = new TelemetryInformationVolume(opensMessage ? 1 : 0, 1, bytes),
        });
    }

    private TelemetryExtraction ExtractTool(string type, JsonElement content)
    {
        var update = content.TryGetProperty("update", out var u) && u.ValueKind == JsonValueKind.Object ? u : default;
        var id = FirstString(content, "tool_call_id") ?? FirstString(update, "toolCallId", "tool_call_id", "callId", "id");
        var status = ResolveStatus(type, FirstString(content, "status") ?? FirstString(update, "status", "state", "phase"));
        var volume = new TelemetryInformationVolume(1, 0, ByteLength(content));

        ToolState? state = null;
        var newlySeen = false;
        if (id is not null && !_tools.TryGetValue(id, out state))
        {
            state = null;
        }

        if (state is null)
        {
            var kind = FirstString(update, "toolKind", "kind");
            var name = ToolNameSanitizer.Safe(
                FirstString(content, "tool_name") ?? FirstString(update, "toolName", "tool_name", "name"),
                ToolNameSanitizer.Safe(kind, "unknown"));
            var toolkit = ToolNameSanitizer.Safe(FirstString(update, "toolServer"), string.Empty);
            state = new ToolState(name, toolkit, kind ?? string.Empty);
            if (id is not null)
            {
                _tools[id] = state;
            }

            newlySeen = true;
        }

        foreach (var path in ReadPaths(update))
        {
            state.Paths.Add(path);
        }

        var tools = new List<TelemetryToolStat>();
        var edited = new List<TelemetryEditedFileStat>();
        if (newlySeen)
        {
            var inputBytes = update.ValueKind == JsonValueKind.Object && update.TryGetProperty("rawInput", out var rawInput) ? ByteLength(rawInput) : 0;
            tools.Add(new TelemetryToolStat(state.Name, state.Toolkit, 1, 0, 0, InputBytes: inputBytes));
        }

        if (status is not null && !state.Finished)
        {
            state.Finished = true;
            var outputBytes = update.ValueKind == JsonValueKind.Object && update.TryGetProperty("content", out var output) ? ByteLength(output) : 0;
            var success = status == ToolOutcome.Succeeded;
            tools.Add(new TelemetryToolStat(state.Name, state.Toolkit, 0, success ? 1 : 0, success ? 0 : 1, OutputBytes: outputBytes));
            if (success && EditKinds.Contains(state.Kind, StringComparer.OrdinalIgnoreCase))
            {
                if (state.Paths.Count == 0)
                {
                    edited.AddRange(EditedFileClassifier.ToDelta(null).EditedFiles);
                }

                foreach (var path in state.Paths)
                {
                    edited.AddRange(EditedFileClassifier.ToDelta(path).EditedFiles);
                }
            }
        }

        var key = id is null ? null : $"tool:{id}:{type}:{status?.ToString() ?? "open"}";
        return new TelemetryExtraction(new SessionTelemetryDelta { Tools = tools, EditedFiles = edited, Volume = volume }, key);
    }

    private static ToolOutcome? ResolveStatus(string type, string? status)
    {
        if (type == "tool.completed")
        {
            return ToolOutcome.Succeeded;
        }

        if (type == "tool.failed")
        {
            return ToolOutcome.Failed;
        }

        return status?.Trim().ToLowerInvariant() switch
        {
            "completed" or "complete" or "done" or "success" or "succeeded" => ToolOutcome.Succeeded,
            "failed" or "failure" or "error" or "cancelled" => ToolOutcome.Failed,
            _ => null,
        };
    }

    private static IEnumerable<string> ReadPaths(JsonElement update)
    {
        if (update.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        if (update.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array)
        {
            foreach (var location in locations.EnumerateArray())
            {
                if (FirstString(location, "path") is { } path)
                {
                    yield return path;
                }
            }
        }

        if (update.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in PathProperties)
            {
                if (GetString(raw, property) is { } path)
                {
                    yield return path;
                }
            }
        }
    }

    private static string? FirstString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (GetString(element, name) is { Length: > 0 } value)
            {
                return value;
            }
        }

        return null;
    }

    private enum ToolOutcome
    {
        Succeeded,
        Failed,
    }

    private sealed class ToolState(string name, string toolkit, string kind)
    {
        public string Name { get; } = name;

        public string Toolkit { get; } = toolkit;

        public string Kind { get; } = kind;

        public bool Finished { get; set; }

        public HashSet<string> Paths { get; } = new(StringComparer.Ordinal);
    }
}
