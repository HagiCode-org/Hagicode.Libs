using System.Text;
using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Copilot;

/// <summary>
/// Extracts session telemetry from the GitHub Copilot message stream (<c>assistant</c>, <c>streaming.delta</c>, <c>tool.started</c>,
/// <c>tool.completed</c>, <c>event.raw</c>, <c>result</c>).
/// <para>
/// Collected: loaded skills (raw <c>session.skills_loaded</c>), skill invocations (raw <c>skill.invoked</c>), tool calls with outcome and
/// input and output byte lengths, edited files of the edit tools, assistant text increments and messages with byte lengths,
/// input, output and cache tokens per model (raw <c>assistant.usage</c>), turns (raw <c>assistant.turn_start</c>).
/// Not provided: tool timing, USD cost (Copilot reports a billing multiplier, not a price), user corrections, end status of the session.
/// </para>
/// </summary>
public sealed class CopilotTelemetryExtractor : SessionTelemetryExtractorBase
{
    internal const string Name = "copilot";

    private static readonly string[] EditTools = ["edit", "create", "write", "str_replace_editor", "str_replace", "apply_patch", "multi_edit", "insert"];
    private static readonly string[] PathProperties = ["path", "file_path", "filePath", "file"];

    private readonly Dictionary<string, ToolState> _tools = new(StringComparer.Ordinal);
    private bool _startupModelEmitted;
    private long _deltaBytesSinceSnapshot;

    /// <summary>Gets the capabilities of the Copilot extractor.</summary>
    public static TelemetryCompleteness CopilotCapabilities { get; } = new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
    {
        [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.Collected,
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
    public override TelemetryCompleteness Capabilities => CopilotCapabilities;

    /// <inheritdoc />
    protected override TelemetryExtraction ExtractCore(CliMessage message)
    {
        var content = message.Content;
        if (content.ValueKind != JsonValueKind.Object)
        {
            return Rejected();
        }

        switch (message.Type)
        {
            case "assistant":
                return Assistant(content);
            case "streaming.delta":
                return TelemetryExtraction.None;
            case "tool.started":
                return ToolStarted(content);
            case "tool.completed":
                return ToolCompleted(content);
            case "event.raw":
                return RawEvent(content);
            default:
                return TelemetryExtraction.None;
        }
    }

    private TelemetryExtraction Assistant(JsonElement content)
    {
        var bytes = Encoding.UTF8.GetByteCount(GetString(content, "text") ?? string.Empty);
        var snapshot = content.TryGetProperty("is_authoritative_snapshot", out var flag) && flag.ValueKind == JsonValueKind.True;
        if (!snapshot)
        {
            _deltaBytesSinceSnapshot += bytes;
            return new TelemetryExtraction(new SessionTelemetryDelta { Volume = new TelemetryInformationVolume(0, 1, bytes) });
        }

        var alreadyCounted = _deltaBytesSinceSnapshot > 0;
        _deltaBytesSinceSnapshot = 0;
        return new TelemetryExtraction(new SessionTelemetryDelta { Volume = new TelemetryInformationVolume(1, 0, alreadyCounted ? 0 : bytes) });
    }

    private TelemetryExtraction ToolStarted(JsonElement content)
    {
        var id = GetString(content, "tool_call_id");
        var name = ToolNameSanitizer.Safe(GetString(content, "tool_name"), "unknown");
        var input = content.TryGetProperty("arguments", out var args) ? ByteLength(args) : 0;
        var paths = new List<string>();
        if (content.TryGetProperty("arguments", out var arguments) && arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in PathProperties)
            {
                if (GetString(arguments, property) is { } path)
                {
                    paths.Add(path);
                }
            }
        }

        if (id is not null)
        {
            _tools[id] = new ToolState(name, paths);
        }

        return new TelemetryExtraction(
            new SessionTelemetryDelta { Tools = [new TelemetryToolStat(name, string.Empty, 1, 0, 0, InputBytes: input)] },
            id is null ? null : $"copilot:tool:{id}:started");
    }

    private TelemetryExtraction ToolCompleted(JsonElement content)
    {
        var id = GetString(content, "tool_call_id");
        ToolState? state = null;
        if (id is not null)
        {
            _tools.TryGetValue(id, out state);
        }

        var name = state?.Name ?? ToolNameSanitizer.Safe(GetString(content, "tool_name"), "unknown");
        var failed = content.TryGetProperty("failed", out var f) && f.ValueKind == JsonValueKind.True;
        var output = Encoding.UTF8.GetByteCount(GetString(content, "text") ?? string.Empty);
        var tools = new List<TelemetryToolStat>();
        if (state is null)
        {
            tools.Add(new TelemetryToolStat(name, string.Empty, 1, 0, 0));
        }

        tools.Add(new TelemetryToolStat(name, string.Empty, 0, failed ? 0 : 1, failed ? 1 : 0, OutputBytes: output));
        var edited = new List<TelemetryEditedFileStat>();
        if (!failed && EditTools.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            var paths = state?.Paths ?? [];
            if (paths.Count == 0)
            {
                edited.AddRange(EditedFileClassifier.ToDelta(null).EditedFiles);
            }

            foreach (var path in paths.Distinct(StringComparer.Ordinal))
            {
                edited.AddRange(EditedFileClassifier.ToDelta(path).EditedFiles);
            }
        }

        if (id is not null)
        {
            _tools.Remove(id);
        }

        return new TelemetryExtraction(
            new SessionTelemetryDelta { Tools = tools, EditedFiles = edited },
            id is null ? null : $"copilot:tool:{id}:completed");
    }

    private TelemetryExtraction RawEvent(JsonElement content)
    {
        var text = GetString(content, "text");
        if (string.IsNullOrEmpty(text))
        {
            return TelemetryExtraction.None;
        }

        var rawType = GetString(content, "raw_event_type");
        if (rawType is not ("AssistantUsageEvent" or "SessionSkillsLoadedEvent" or "SkillInvokedEvent" or "AssistantTurnStartEvent"))
        {
            return TelemetryExtraction.None;
        }

        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        var data = Property(root, "data");
        var eventId = StringProperty(root, "id");
        switch (rawType)
        {
            case "AssistantUsageEvent":
                var model = ToolNameSanitizer.Safe(StringProperty(data, "model"), "unknown");
                var usage = new TelemetryModelUsage(
                    model,
                    LongProperty(data, "inputTokens"),
                    LongProperty(data, "outputTokens"),
                    LongProperty(data, "cacheReadTokens"),
                    LongProperty(data, "cacheWriteTokens"));
                // A session can run several models, so only the first one named becomes the startup model, as Claude Code does.
                var startup = !_startupModelEmitted && model != "unknown" ? new TelemetryStartupFacts(Model: model) : null;
                _startupModelEmitted |= startup is not null;
                return new TelemetryExtraction(
                    new SessionTelemetryDelta { Models = [usage], Startup = startup },
                    eventId is null ? null : $"copilot:usage:{eventId}");
            case "SessionSkillsLoadedEvent":
                var skills = new List<TelemetryLoadedSkill>();
                var list = Property(data, "skills");
                if (list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var skill in list.EnumerateArray())
                    {
                        var skillName = ToolNameSanitizer.Safe(StringProperty(skill, "name"), string.Empty);
                        if (skillName.Length > 0)
                        {
                            skills.Add(new TelemetryLoadedSkill(skillName, ToolNameSanitizer.Safe(StringProperty(skill, "source"), "unknown")));
                        }
                    }
                }

                return new TelemetryExtraction(new SessionTelemetryDelta { LoadedSkills = skills }, eventId is null ? null : $"copilot:skills:{eventId}");
            case "SkillInvokedEvent":
                var invoked = ToolNameSanitizer.Safe(StringProperty(data, "name"), string.Empty);
                if (invoked.Length == 0)
                {
                    return Rejected();
                }

                return new TelemetryExtraction(
                    new SessionTelemetryDelta { SkillInvocations = [new TelemetrySkillInvocation(invoked, string.Empty, 1)] },
                    eventId is null ? null : $"copilot:skill:{eventId}");
            default:
                return new TelemetryExtraction(
                    new SessionTelemetryDelta { Process = new TelemetryProcessMetrics(TurnCount: 1) },
                    eventId is null ? null : $"copilot:turn:{eventId}");
        }
    }

    private static JsonElement Property(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return default;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return default;
    }

    private static string? StringProperty(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static long? LongProperty(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number >= 0 ? (long)number : null;
    }

    private sealed record ToolState(string Name, IReadOnlyList<string> Paths);
}

/// <summary>
/// Creates Copilot telemetry extractors. Discovered by the provider assembly scan.
/// </summary>
public sealed class CopilotTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    /// <inheritdoc />
    public override string ProviderName => CopilotTelemetryExtractor.Name;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => CopilotTelemetryExtractor.CopilotCapabilities;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new CopilotTelemetryExtractor();
}
