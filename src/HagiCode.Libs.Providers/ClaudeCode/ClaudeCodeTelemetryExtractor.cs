using System.Text;
using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.ClaudeCode;

/// <summary>
/// Creates Claude Code telemetry extractors. Discovered by <c>AddHagiCodeLibs</c>.
/// </summary>
public sealed class ClaudeCodeTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    /// <inheritdoc />
    public override string ProviderName => ClaudeCodeTelemetryExtractor.Provider;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => ClaudeCodeTelemetryExtractor.DeclaredCapabilities;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new ClaudeCodeTelemetryExtractor();
}

/// <summary>
/// The reference telemetry extractor: reads the Claude Code stream-json messages (<c>system</c> init, <c>assistant</c>,
/// <c>user</c> tool results, <c>stream_event</c> and <c>result</c>) and reduces them to names, counts, byte lengths, tokens and durations.
/// Message text, command text, tool input and output text and paths are measured or classified and never copied.
/// The host supplies Hero, scenario key, phase, skill sources and user corrections.
/// </summary>
public sealed class ClaudeCodeTelemetryExtractor : SessionTelemetryExtractorBase
{
    internal const string Provider = "claude-code";
    internal const string InitSource = "cli-init";
    private const int MaxNameLength = 128;

    internal static readonly TelemetryCompleteness DeclaredCapabilities = TelemetryCompleteness.ForAll(TelemetryCollectionState.Collected);

    private static readonly HashSet<string> EditTools = new(StringComparer.Ordinal) { "Edit", "Write", "MultiEdit", "NotebookEdit" };

    private readonly Dictionary<string, PendingTool> _pendingTools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UsageSeen> _usageByMessageId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _countedMessageIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _modelsWithMessageUsage = new(StringComparer.Ordinal);
    private string? _lastModel;

    /// <inheritdoc />
    public override string ProviderName => Provider;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => DeclaredCapabilities;

    /// <inheritdoc />
    protected override TelemetryExtraction ExtractCore(CliMessage message)
    {
        var content = message.Content;
        if (content.ValueKind != JsonValueKind.Object)
        {
            return RejectedFor(TelemetryMetricGroup.InformationVolume);
        }

        var at = message.EventTimestamp;
        var result = message.Type switch
        {
            "system" => ExtractSystem(content),
            "assistant" => ExtractAssistant(content, at),
            "user" => ExtractUser(content, at),
            "stream_event" => new TelemetryExtraction(new SessionTelemetryDelta { Volume = new TelemetryInformationVolume(StreamingIncrementCount: 1) }),
            "result" => ExtractResult(content),
            _ => TelemetryExtraction.None,
        };

        if (result.Delta.IsEmpty && result.RejectedCount == 0)
        {
            return result;
        }

        var stamped = new SessionTelemetryDelta
        {
            Startup = result.Delta.Startup,
            LoadedSkills = result.Delta.LoadedSkills,
            SkillInvocations = result.Delta.SkillInvocations,
            Tools = result.Delta.Tools,
            EditedFiles = result.Delta.EditedFiles,
            Models = result.Delta.Models,
            Volume = result.Delta.Volume,
            Process = result.Delta.Process,
            EndStatus = result.Delta.EndStatus,
            Extensions = result.Delta.Extensions,
            Completeness = result.Delta.Completeness,
            StartedAtUtc = at,
            LastEventAtUtc = at,
        };
        return result with { Delta = stamped };
    }

    private TelemetryExtraction ExtractSystem(JsonElement content)
    {
        if (!string.Equals(GetString(content, "subtype"), "init", StringComparison.Ordinal))
        {
            return TelemetryExtraction.None;
        }

        var skills = new List<TelemetryLoadedSkill>();
        if (content.TryGetProperty("skills", out var skillArray) && skillArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var skill in skillArray.EnumerateArray())
            {
                if (skill.ValueKind == JsonValueKind.String && IsLabel(skill.GetString()))
                {
                    skills.Add(new TelemetryLoadedSkill(skill.GetString()!, InitSource));
                }
            }
        }

        var model = GetString(content, "model");
        model = IsLabel(model) ? model : null;
        if (model is not null)
        {
            _lastModel = model;
        }

        return new TelemetryExtraction(
            new SessionTelemetryDelta
            {
                Startup = new TelemetryStartupFacts(AgentCli: Provider, Model: model),
                LoadedSkills = skills,
                Volume = new TelemetryInformationVolume(TotalBytes: ByteLength(content)),
            },
            EventKey: KeyOf("init", GetString(content, "uuid") ?? GetString(content, "session_id")));
    }

    private TelemetryExtraction ExtractAssistant(JsonElement content, DateTimeOffset at)
    {
        if (!content.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
        {
            return RejectedFor(TelemetryMetricGroup.InformationVolume, TelemetryMetricGroup.ToolCalls, TelemetryMetricGroup.Tokens);
        }

        var messageId = GetString(message, "id");
        var isNewMessage = messageId is null || _countedMessageIds.Add(messageId);
        var model = GetString(message, "model");
        if (IsLabel(model) && !string.Equals(model, "<synthetic>", StringComparison.Ordinal))
        {
            _lastModel = model;
        }
        else
        {
            model = null;
        }

        var tools = new List<TelemetryToolStat>();
        var skillInvocations = new List<TelemetrySkillInvocation>();
        string? firstToolUseId = null;
        if (message.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object || !string.Equals(GetString(block, "type"), "tool_use", StringComparison.Ordinal))
                {
                    continue;
                }

                var id = GetString(block, "id");
                var name = GetString(block, "name");
                if (id is null || !IsLabel(name))
                {
                    return RejectedFor(TelemetryMetricGroup.ToolCalls);
                }

                firstToolUseId ??= id;
                var (tool, toolkit) = SplitToolName(name!);
                var inputBytes = block.TryGetProperty("input", out var input) ? ByteLength(input) : 0;
                tools.Add(new TelemetryToolStat(tool, toolkit, 1, 0, 0, InputBytes: inputBytes));

                EditedFileClassification? edit = null;
                if (EditTools.Contains(name!) && block.TryGetProperty("input", out var editInput))
                {
                    edit = EditedFileClassifier.Classify(GetString(editInput, "file_path") ?? GetString(editInput, "notebook_path"));
                }

                _pendingTools[id] = new PendingTool(tool, toolkit, at, edit);

                if (string.Equals(name, "Skill", StringComparison.Ordinal) && block.TryGetProperty("input", out var skillInput))
                {
                    var skillName = GetString(skillInput, "skill") ?? GetString(skillInput, "name");
                    if (IsLabel(skillName))
                    {
                        skillInvocations.Add(new TelemetrySkillInvocation(skillName!, string.Empty, 1, at, at));
                    }
                }
            }
        }

        var models = new List<TelemetryModelUsage>();
        if (messageId is not null && model is not null && message.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            var current = new UsageSeen(
                GetLong(usage, "input_tokens") ?? 0,
                GetLong(usage, "output_tokens") ?? 0,
                GetLong(usage, "cache_read_input_tokens") ?? 0,
                GetLong(usage, "cache_creation_input_tokens") ?? 0);
            var previous = _usageByMessageId.GetValueOrDefault(messageId);
            var diff = new UsageSeen(
                Math.Max(0, current.Input - previous.Input),
                Math.Max(0, current.Output - previous.Output),
                Math.Max(0, current.CacheRead - previous.CacheRead),
                Math.Max(0, current.CacheWrite - previous.CacheWrite));
            _usageByMessageId[messageId] = new UsageSeen(
                Math.Max(current.Input, previous.Input),
                Math.Max(current.Output, previous.Output),
                Math.Max(current.CacheRead, previous.CacheRead),
                Math.Max(current.CacheWrite, previous.CacheWrite));
            _modelsWithMessageUsage.Add(model);
            models.Add(new TelemetryModelUsage(model, diff.Input, diff.Output, diff.CacheRead, diff.CacheWrite));
        }

        var delta = new SessionTelemetryDelta
        {
            Tools = tools,
            SkillInvocations = skillInvocations,
            Models = models,
            Volume = new TelemetryInformationVolume(isNewMessage ? 1 : 0, 0, ByteLength(content)),
        };

        var key = GetString(content, "uuid");
        key ??= firstToolUseId is not null ? "tu:" + firstToolUseId : null;
        key ??= messageId is not null ? "msg:" + messageId + ":" + ByteLength(content) : null;
        return new TelemetryExtraction(delta, key);
    }

    private TelemetryExtraction ExtractUser(JsonElement content, DateTimeOffset at)
    {
        if (content.TryGetProperty("isReplay", out var replay) && replay.ValueKind == JsonValueKind.True)
        {
            return TelemetryExtraction.None;
        }

        if (!content.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
        {
            return RejectedFor(TelemetryMetricGroup.InformationVolume, TelemetryMetricGroup.ToolCalls);
        }

        var tools = new List<TelemetryToolStat>();
        var edits = new List<TelemetryEditedFileStat>();
        var rejected = 0;
        string? firstResultId = null;
        if (message.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object || !string.Equals(GetString(block, "type"), "tool_result", StringComparison.Ordinal))
                {
                    continue;
                }

                var id = GetString(block, "tool_use_id");
                if (id is null || !_pendingTools.Remove(id, out var pending))
                {
                    rejected++;
                    continue;
                }

                firstResultId ??= id;
                var failed = block.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True;
                var outputBytes = block.TryGetProperty("content", out var output) ? OutputLength(output) : 0;
                var elapsed = Math.Max(0, (long)(at - pending.StartedAt).TotalMilliseconds);
                tools.Add(new TelemetryToolStat(pending.Tool, pending.Toolkit, 0, failed ? 0 : 1, failed ? 1 : 0, elapsed, elapsed, 0, outputBytes));
                if (!failed && pending.Edit is { } edit)
                {
                    edits.Add(new TelemetryEditedFileStat(edit.Extension, edit.Domain, 1));
                }
            }
        }

        var delta = new SessionTelemetryDelta
        {
            Tools = tools,
            EditedFiles = edits,
            Volume = new TelemetryInformationVolume(1, 0, ByteLength(content)),
            Completeness = rejected > 0 ? TelemetryCompleteness.For(TelemetryMetricGroup.ToolCalls, TelemetryCollectionState.Partial) : TelemetryCompleteness.Empty,
        };
        var key = GetString(content, "uuid") ?? (firstResultId is not null ? "tr:" + firstResultId : null);
        return new TelemetryExtraction(delta, key, rejected);
    }

    private TelemetryExtraction ExtractResult(JsonElement content)
    {
        var isError = content.TryGetProperty("is_error", out var flag) && flag.ValueKind == JsonValueKind.True;
        var subtype = GetString(content, "subtype");
        var failed = isError || (subtype is not null && subtype.StartsWith("error", StringComparison.Ordinal));
        var models = new List<TelemetryModelUsage>();

        if (content.TryGetProperty("modelUsage", out var modelUsage) && modelUsage.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in modelUsage.EnumerateObject())
            {
                if (!IsLabel(entry.Name))
                {
                    continue;
                }

                var withTokens = !_modelsWithMessageUsage.Contains(entry.Name);
                models.Add(new TelemetryModelUsage(
                    entry.Name,
                    withTokens ? GetLong(entry.Value, "inputTokens") : null,
                    withTokens ? GetLong(entry.Value, "outputTokens") : null,
                    withTokens ? GetLong(entry.Value, "cacheReadInputTokens") : null,
                    withTokens ? GetLong(entry.Value, "cacheCreationInputTokens") : null,
                    GetDecimal(entry.Value, "costUSD")));
            }
        }
        else if (GetDecimal(content, "total_cost_usd") is { } totalCost)
        {
            models.Add(new TelemetryModelUsage(_lastModel ?? "unknown", EstimatedCostUsd: totalCost));
        }

        var delta = new SessionTelemetryDelta
        {
            Models = models,
            Process = new TelemetryProcessMetrics(GetLong(content, "num_turns"), GetLong(content, "duration_ms")),
            EndStatus = failed ? SessionTelemetryEndStatus.Failed : SessionTelemetryEndStatus.Completed,
            Volume = new TelemetryInformationVolume(1, 0, ByteLength(content)),
        };
        return new TelemetryExtraction(delta, KeyOf("result", GetString(content, "uuid") ?? GetString(content, "session_id") + ":" + GetLong(content, "duration_ms")));
    }

    private static TelemetryExtraction RejectedFor(params TelemetryMetricGroup[] groups)
    {
        var completeness = TelemetryCompleteness.Empty;
        foreach (var group in groups)
        {
            completeness = completeness.WithPartial(group);
        }

        return new TelemetryExtraction(new SessionTelemetryDelta { Completeness = completeness }, null, 1);
    }

    private static string? KeyOf(string kind, string? id) => string.IsNullOrEmpty(id) ? null : kind + ":" + id;

    private static bool IsLabel(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxNameLength && !value.Any(char.IsControl);

    private static (string Tool, string Toolkit) SplitToolName(string name)
    {
        // mcp__<service>__<tool>: attribute the call to the tool and to the MCP service.
        if (name.StartsWith("mcp__", StringComparison.Ordinal))
        {
            var rest = name["mcp__".Length..];
            var separator = rest.IndexOf("__", StringComparison.Ordinal);
            if (separator > 0)
            {
                return (name, rest[..separator]);
            }
        }

        return (name, string.Empty);
    }

    private static long OutputLength(JsonElement output) => output.ValueKind switch
    {
        JsonValueKind.String => Encoding.UTF8.GetByteCount(output.GetString() ?? string.Empty),
        JsonValueKind.Undefined or JsonValueKind.Null => 0,
        _ => ByteLength(output),
    };

    private sealed record PendingTool(string Tool, string Toolkit, DateTimeOffset StartedAt, EditedFileClassification? Edit);

    private readonly record struct UsageSeen(long Input, long Output, long CacheRead, long CacheWrite);
}
