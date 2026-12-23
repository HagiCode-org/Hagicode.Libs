using System.Text;
using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Tools;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Telemetry;

/// <summary>
/// Shared extraction for providers whose <see cref="CliMessage" /> stream uses the common mapped shapes:
/// <c>assistant</c>, <c>assistant.thought</c> or <c>reasoning</c> text, <c>tool.call</c>, <c>tool.update</c>,
/// <c>tool.completed</c> and <c>tool.failed</c>, and <c>terminal.completed</c> or <c>terminal.failed</c>
/// (Kiro, OpenCode, QoderCli over ACP, and Pi and Omp over their JSON event mappers).
/// <para>
/// Privacy: tool names come from a name field or the classified tool kind and are accepted only as short names;
/// tool titles, inputs, outputs, message text and paths are measured by length or classified, never stored.
/// Timing is never estimated: no extractor of this family reports tool timing.
/// </para>
/// </summary>
internal abstract class BatchCTelemetryExtractorBase : SessionTelemetryExtractorBase
{
    private const string UnknownModel = "unknown";
    private const int MaxNameLength = 64;

    private readonly string _providerName;
    private readonly Dictionary<string, ToolState> _tools = new(StringComparer.Ordinal);
    private bool _agentCliEmitted;
    private string? _emittedModel;
    private long _incrementsSinceTerminal;
    private bool _completeMessageSinceTerminal;

    protected BatchCTelemetryExtractorBase(string providerName, TelemetryCompleteness capabilities)
    {
        _providerName = providerName;
        Capabilities = capabilities;
    }

    public override string ProviderName => _providerName;

    public override TelemetryCompleteness Capabilities { get; }

    /// <summary>Whether an assistant or thought message is a streaming fragment (true) or a complete message (false).</summary>
    protected abstract bool IsStreamingIncrement(JsonElement content);

    /// <summary>Resolves a bounded tool name for a tool message, or null to use the classified kind.</summary>
    protected abstract string? ResolveRawToolName(JsonElement content, JsonElement update);

    /// <summary>Reads the usage carried by an assistant or terminal message. Returns an empty delta when none.</summary>
    protected virtual SessionTelemetryDelta ReadUsage(string type, JsonElement content) => SessionTelemetryDelta.Empty;

    /// <summary>Reads the model carried by a message, or null.</summary>
    protected virtual string? ReadModel(JsonElement content) => null;

    /// <summary>Whether a tool name denotes the CLI's skill tool (its input names the skill).</summary>
    protected virtual bool IsSkillTool(string tool) => false;

    protected override TelemetryExtraction ExtractCore(CliMessage message)
    {
        var type = message.Type ?? string.Empty;
        var content = message.Content;
        var startup = BuildStartup(content);

        TelemetryExtraction result;
        if (type is "assistant" or "assistant.thought" or "reasoning")
        {
            result = ExtractText(type, content);
        }
        else if (type.StartsWith("tool.", StringComparison.Ordinal))
        {
            result = ExtractTool(type, content);
        }
        else if (type is "terminal.completed" or "terminal.failed")
        {
            result = ExtractTerminal(type, content);
        }
        else
        {
            result = TelemetryExtraction.None;
        }

        return startup is null
            ? result
            : result with { Delta = startup.Merge(result.Delta) };
    }

    private SessionTelemetryDelta? BuildStartup(JsonElement content)
    {
        string? agentCli = null;
        string? model = null;
        if (!_agentCliEmitted)
        {
            _agentCliEmitted = true;
            agentCli = _providerName;
        }

        if (_emittedModel is null && content.ValueKind == JsonValueKind.Object && ReadModel(content) is { } candidate && IsSafeName(candidate))
        {
            _emittedModel = candidate;
            model = candidate;
        }

        return agentCli is null && model is null
            ? null
            : new SessionTelemetryDelta { Startup = new TelemetryStartupFacts(AgentCli: agentCli, Model: model) };
    }

    private TelemetryExtraction ExtractText(string type, JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object)
        {
            return RejectedGroup(TelemetryMetricGroup.InformationVolume);
        }

        var bytes = GetString(content, "text") is { } text ? Encoding.UTF8.GetByteCount(text) : 0;
        var increments = 0L;
        var messages = 0L;
        if (IsStreamingIncrement(content))
        {
            increments = 1;
            _incrementsSinceTerminal++;
        }
        else if (type == "assistant")
        {
            messages = 1;
            _completeMessageSinceTerminal = true;
        }

        var delta = new SessionTelemetryDelta
        {
            Volume = new TelemetryInformationVolume(messages, increments, bytes),
        };
        var usage = type == "assistant" || type == "assistant.thought" ? ReadUsage(type, content) : SessionTelemetryDelta.Empty;
        var responseId = GetString(content, "response_id");
        var key = responseId is not null && increments == 0 ? $"{type}:{responseId}" : null;
        return new TelemetryExtraction(delta.Merge(usage), key);
    }

    private TelemetryExtraction ExtractTerminal(string type, JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object)
        {
            return RejectedGroup(TelemetryMetricGroup.Turns);
        }

        var stopReason = GetString(content, "stop_reason");
        var interrupted = stopReason is not null
                          && (stopReason.Equals("cancelled", StringComparison.OrdinalIgnoreCase)
                              || stopReason.Equals("canceled", StringComparison.OrdinalIgnoreCase)
                              || stopReason.Equals("aborted", StringComparison.OrdinalIgnoreCase)
                              || stopReason.Equals("interrupted", StringComparison.OrdinalIgnoreCase));
        var status = interrupted
            ? SessionTelemetryEndStatus.Interrupted
            : type == "terminal.failed" ? SessionTelemetryEndStatus.Failed : SessionTelemetryEndStatus.Completed;

        // A reply that arrived only as streaming fragments is one message; a reply sent as complete messages was counted already.
        var assembledMessages = !_completeMessageSinceTerminal && _incrementsSinceTerminal > 0 ? 1 : 0;
        _incrementsSinceTerminal = 0;
        _completeMessageSinceTerminal = false;

        var delta = new SessionTelemetryDelta
        {
            Volume = assembledMessages > 0 ? new TelemetryInformationVolume(assembledMessages) : null,
            Process = new TelemetryProcessMetrics(TurnCount: 1),
            EndStatus = status,
        };
        return new TelemetryExtraction(delta.Merge(ReadUsage(type, content)));
    }

    private TelemetryExtraction ExtractTool(string type, JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object)
        {
            return RejectedGroup(TelemetryMetricGroup.ToolCalls);
        }

        var update = content.TryGetProperty("update", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : content;
        var id = GetString(update, "toolCallId") ?? GetString(content, "tool_call_id");
        ToolState? state = null;
        var firstSight = true;
        if (id is not null)
        {
            if (_tools.TryGetValue(id, out state))
            {
                firstSight = false;
            }
            else
            {
                state = ResolveState(content, update);
                _tools[id] = state;
            }
        }
        else
        {
            state = ResolveState(content, update);
            firstSight = type == "tool.call";
        }

        var status = GetString(update, "status") ?? GetString(content, "status");
        var outcome = ResolveOutcome(type, status);

        var calls = firstSight ? 1L : 0L;
        var success = 0L;
        var failure = 0L;
        var inputBytes = 0L;
        var outputBytes = 0L;
        string? key = firstSight && id is not null ? $"tool.call:{id}" : null;

        if (update.TryGetProperty("rawInput", out var rawInput) && rawInput.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            var length = ByteLength(rawInput);
            if (length > state.InputBytes)
            {
                inputBytes = length - state.InputBytes;
                state.InputBytes = length;
            }

            state.Edit ??= TryClassifyEdit(state, update, rawInput);
            if (state.Skill is null && IsSkillTool(state.Tool) && TryReadSkillName(rawInput) is { } skill)
            {
                state.Skill = skill;
            }
        }
        else if (state.Edit is null && state.IsEditKind)
        {
            state.Edit = TryClassifyEdit(state, update, default);
        }

        var extra = SessionTelemetryDelta.Empty;
        if (state.Skill is not null && !state.SkillCounted)
        {
            state.SkillCounted = true;
            extra = extra.Merge(new SessionTelemetryDelta { SkillInvocations = [new TelemetrySkillInvocation(state.Skill, string.Empty, 1)] });
        }

        if (outcome != ToolOutcome.None && !state.OutcomeCounted)
        {
            state.OutcomeCounted = true;
            key = id is not null ? $"tool.done:{id}" : null;
            if (outcome == ToolOutcome.Success)
            {
                success = 1;
            }
            else
            {
                failure = 1;
            }

            outputBytes = MeasureOutput(content, update);
            if (outcome == ToolOutcome.Success && state.IsEditKind && !state.EditCounted)
            {
                state.EditCounted = true;
                var edit = state.Edit ?? new EditedFileClassification(string.Empty, EditedFileDomains.Other);
                extra = extra.Merge(new SessionTelemetryDelta { EditedFiles = [new TelemetryEditedFileStat(edit.Extension, edit.Domain, 1)] });
            }
        }

        var hasStats = calls + success + failure + inputBytes + outputBytes > 0;
        var delta = hasStats
            ? new SessionTelemetryDelta { Tools = [new TelemetryToolStat(state.Tool, state.Toolkit, calls, success, failure, null, null, inputBytes, outputBytes)] }
            : SessionTelemetryDelta.Empty;
        return new TelemetryExtraction(delta.Merge(extra), key);
    }

    private ToolState ResolveState(JsonElement content, JsonElement update)
    {
        var rawName = ResolveRawToolName(content, update);
        var toolKind = GetString(update, "toolKind");
        var providerKind = GetString(update, "kind");
        var server = GetString(update, "toolServer");
        string tool;
        var toolkit = string.Empty;

        if (rawName is not null && IsSafeName(rawName))
        {
            tool = rawName;
            if (TryParseMcp(rawName, out var mcpServer, out var mcpTool))
            {
                toolkit = mcpServer;
                tool = mcpTool;
            }
        }
        else
        {
            tool = IsSafeName(toolKind) ? toolKind! : IsSafeName(providerKind) ? providerKind! : "tool_call";
        }

        if (toolkit.Length == 0 && IsSafeName(server))
        {
            toolkit = server!;
        }

        var kind = toolKind ?? providerKind;
        var isEdit = string.Equals(kind, ToolKinds.Edit, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(kind, ToolKinds.Write, StringComparison.OrdinalIgnoreCase)
                     || (kind is null && tool is "edit" or "write");
        return new ToolState(tool, toolkit, isEdit);
    }

    private static EditedFileClassification? TryClassifyEdit(ToolState state, JsonElement update, JsonElement rawInput)
    {
        if (!state.IsEditKind)
        {
            return null;
        }

        string? path = null;
        if (update.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array)
        {
            foreach (var location in locations.EnumerateArray())
            {
                path = GetString(location, "path");
                if (path is not null)
                {
                    break;
                }
            }
        }

        if (path is null && rawInput.ValueKind == JsonValueKind.Object)
        {
            path = GetString(rawInput, "path") ?? GetString(rawInput, "file_path") ?? GetString(rawInput, "filePath") ?? GetString(rawInput, "file");
        }

        // The path is classified here and dropped; only the extension and domain label stay.
        return path is null ? null : EditedFileClassifier.Classify(path);
    }

    private static string? TryReadSkillName(JsonElement rawInput)
    {
        if (rawInput.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // OpenCode 2.x names the skill in `id`; earlier releases used `name`.
        var name = GetString(rawInput, "name") ?? GetString(rawInput, "id");
        return IsSafeName(name) ? name : null;
    }

    private static long MeasureOutput(JsonElement content, JsonElement update)
    {
        if (update.TryGetProperty("rawOutput", out var rawOutput) && rawOutput.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            return ByteLength(rawOutput);
        }

        if (update.TryGetProperty("content", out var blocks) && blocks.ValueKind is JsonValueKind.Array or JsonValueKind.Object)
        {
            return ByteLength(blocks);
        }

        return GetString(content, "text") is { } text ? Encoding.UTF8.GetByteCount(text) : 0;
    }

    private static ToolOutcome ResolveOutcome(string type, string? status)
    {
        switch (status?.ToLowerInvariant())
        {
            case "completed" or "complete" or "done" or "success" or "succeeded":
                return ToolOutcome.Success;
            case "failed" or "failure" or "error":
                return ToolOutcome.Failure;
        }

        return type switch
        {
            "tool.completed" => ToolOutcome.Success,
            "tool.failed" => ToolOutcome.Failure,
            _ => ToolOutcome.None,
        };
    }

    private static bool TryParseMcp(string name, out string server, out string tool)
    {
        server = string.Empty;
        tool = name;
        if (!name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = name[5..];
        var split = rest.IndexOf("__", StringComparison.Ordinal);
        if (split <= 0 || split + 2 >= rest.Length)
        {
            return false;
        }

        server = rest[..split];
        tool = rest[(split + 2)..];
        return true;
    }

    /// <summary>Accepts only short names made of letters, digits and <c>. _ - : /</c>.</summary>
    internal static bool IsSafeName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxNameLength)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-' or ':' or '/'))
            {
                return false;
            }
        }

        return true;
    }

    protected static TelemetryModelUsage CreateUsage(string? model, long? input, long? output, long? cacheRead, long? cacheWrite, decimal? cost) =>
        new(IsSafeName(model) ? model! : UnknownModel, input, output, cacheRead, cacheWrite, cost);

    private static TelemetryExtraction RejectedGroup(TelemetryMetricGroup group) =>
        new(new SessionTelemetryDelta { Completeness = TelemetryCompleteness.For(group, TelemetryCollectionState.Partial) }, null, 1);

    private enum ToolOutcome
    {
        None,
        Success,
        Failure,
    }

    private sealed class ToolState(string tool, string toolkit, bool isEditKind)
    {
        public string Tool { get; } = tool;

        public string Toolkit { get; } = toolkit;

        public bool IsEditKind { get; } = isEditKind;

        public long InputBytes { get; set; }

        public bool OutcomeCounted { get; set; }

        public EditedFileClassification? Edit { get; set; }

        public bool EditCounted { get; set; }

        public string? Skill { get; set; }

        public bool SkillCounted { get; set; }
    }
}

/// <summary>Reads a <c>usage</c> object with ACP-style or Pi-style numeric fields.</summary>
internal static class BatchCUsageReader
{
    public static long? Long(JsonElement usage, params string[] names)
    {
        foreach (var name in names)
        {
            if (usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0)
            {
                return number;
            }
        }

        return null;
    }

    public static decimal? Decimal(JsonElement usage, string objectName, string name)
    {
        if (usage.ValueKind == JsonValueKind.Object
            && usage.TryGetProperty(objectName, out var inner)
            && inner.ValueKind == JsonValueKind.Object
            && inner.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetDecimal(out var number) && number >= 0)
            {
                return number;
            }

            if (value.TryGetDouble(out var d) && d >= 0 && d < 1e15)
            {
                return (decimal)d;
            }
        }

        return null;
    }
}
