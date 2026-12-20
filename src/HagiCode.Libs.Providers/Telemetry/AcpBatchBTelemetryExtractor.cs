using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Tools;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Telemetry;

/// <summary>
/// Shared extraction for the ACP-based providers whose mappers produce the normalized message types
/// <c>assistant</c>, <c>assistant.thought</c>, <c>tool.call</c>, <c>tool.update</c> and <c>terminal.*</c>
/// (Antigravity, Grok, Hermes, Junie, Kimi). Only structure is read: names from a bounded identifier alphabet, counts, byte lengths,
/// token counts and statuses. Message text, command text, tool arguments and paths are measured or classified and then dropped.
/// </summary>
public abstract class AcpBatchBTelemetryExtractor : SessionTelemetryExtractorBase
{
    private const int MaxIdentifierLength = 64;
    private const int MaxModelLength = 96;
    private const decimal XaiUsdTicksPerDollar = 10_000_000_000m;

    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, ToolState> _tools = new(StringComparer.Ordinal);
    private bool _lastWasAssistantText;

    /// <summary>Creates the extractor.</summary>
    /// <param name="providerName">The provider name.</param>
    /// <param name="capabilities">The declared capabilities of this provider.</param>
    /// <param name="timeProvider">The clock used to time tool calls.</param>
    protected AcpBatchBTelemetryExtractor(string providerName, TelemetryCompleteness capabilities, TimeProvider? timeProvider)
    {
        ProviderName = providerName;
        Capabilities = capabilities;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public sealed override string ProviderName { get; }

    /// <inheritdoc />
    public sealed override TelemetryCompleteness Capabilities { get; }

    /// <inheritdoc />
    protected override TelemetryExtraction ExtractCore(CliMessage message)
    {
        var content = message.Content;
        if (message.Type is "assistant" or "assistant.thought" or "tool.call" or "tool.update" or "terminal.completed" or "terminal.failed" or "terminal.cancelled"
            && content.ValueKind != JsonValueKind.Object)
        {
            // A known event whose payload is not an object cannot be read: count it as rejected.
            return Rejected();
        }

        switch (message.Type)
        {
            case "assistant":
            {
                var bytes = TextBytes(content);
                var startsMessage = !_lastWasAssistantText;
                _lastWasAssistantText = true;
                return Of(new SessionTelemetryDelta
                {
                    Volume = new TelemetryInformationVolume(startsMessage ? 1 : 0, 1, bytes),
                });
            }

            case "assistant.thought":
                return Of(new SessionTelemetryDelta { Volume = new TelemetryInformationVolume(0, 1, TextBytes(content)) });

            case "tool.call":
            case "tool.update":
                _lastWasAssistantText = false;
                return ExtractTool(message.Type == "tool.call", content);

            case "terminal.completed":
            case "terminal.failed":
            case "terminal.cancelled":
                _lastWasAssistantText = false;
                return ExtractTerminal(message.Type, content);

            default:
                return TelemetryExtraction.None;
        }
    }

    private TelemetryExtraction ExtractTool(bool isCall, JsonElement content)
    {
        if (!content.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object)
        {
            return Rejected();
        }

        var id = GetString(update, "toolCallId");
        var now = _timeProvider.GetUtcNow();
        var tools = new List<TelemetryToolStat>();
        var edits = new List<TelemetryEditedFileStat>();
        string? eventKey = null;

        if (string.IsNullOrEmpty(id))
        {
            // No identity to correlate updates with: only an explicit tool.call counts as one call.
            if (!isCall)
            {
                return TelemetryExtraction.None;
            }

            var anonymous = Resolve(update);
            tools.Add(new TelemetryToolStat(anonymous.Key, anonymous.Toolkit, 1, 0, 0, InputBytes: Raw(update, "rawInput")));
            return Of(new SessionTelemetryDelta { Tools = tools });
        }

        var isNew = !_tools.TryGetValue(id, out var state);
        if (isNew)
        {
            var identity = Resolve(update);
            state = new ToolState(identity.Key, identity.Toolkit, now);
            _tools[id] = state;
            eventKey = $"tool:{id}:start";
        }

        state = state!;
        var inputBytes = Raw(update, "rawInput");
        if (inputBytes == 0)
        {
            inputBytes = Raw(update, "args");
        }

        var inputDelta = Math.Max(0, inputBytes - state.InputBytes);
        state.InputBytes = Math.Max(state.InputBytes, inputBytes);
        var outputBytes = Raw(update, "rawOutput");
        if (outputBytes == 0)
        {
            outputBytes = Raw(update, "content");
        }

        state.OutputBytes = Math.Max(state.OutputBytes, outputBytes);
        state.IsEdit |= IsEditKind(update);
        CollectPaths(update, state);

        var finished = false;
        var success = false;
        var status = GetString(update, "status");
        if (!state.Finished && status is "completed" or "failed" or "error")
        {
            finished = true;
            success = status == "completed";
            state.Finished = true;
            eventKey = $"tool:{id}:end";
        }

        if (isNew || inputDelta > 0 || finished)
        {
            var elapsed = finished ? (long?)Math.Max(0, (long)(now - state.StartedAt).TotalMilliseconds) : null;
            tools.Add(new TelemetryToolStat(
                state.Key,
                state.Toolkit,
                isNew ? 1 : 0,
                finished && success ? 1 : 0,
                finished && !success ? 1 : 0,
                elapsed,
                elapsed,
                inputDelta,
                finished ? state.OutputBytes : 0));
        }

        if (finished && success && state.IsEdit)
        {
            foreach (var path in state.Paths)
            {
                var classification = EditedFileClassifier.Classify(path);
                edits.Add(new TelemetryEditedFileStat(classification.Extension, classification.Domain, 1));
            }

            state.Paths.Clear();
        }

        if (tools.Count == 0 && edits.Count == 0)
        {
            return TelemetryExtraction.None;
        }

        return new TelemetryExtraction(new SessionTelemetryDelta { Tools = tools, EditedFiles = edits }, eventKey);
    }

    private TelemetryExtraction ExtractTerminal(string type, JsonElement content)
    {
        var models = new List<TelemetryModelUsage>();
        var usage = ReadUsage(content);
        if (usage is not null)
        {
            models.Add(usage);
        }

        var endStatus = type switch
        {
            "terminal.failed" => SessionTelemetryEndStatus.Failed,
            "terminal.cancelled" => SessionTelemetryEndStatus.Interrupted,
            _ => (SessionTelemetryEndStatus?)null,
        };

        return Of(new SessionTelemetryDelta
        {
            Process = new TelemetryProcessMetrics(TurnCount: 1),
            Models = models,
            EndStatus = endStatus,
        });
    }

    private static TelemetryModelUsage? ReadUsage(JsonElement content)
    {
        foreach (var candidate in UsageCandidates(content))
        {
            var input = GetLong(candidate, "inputTokens") ?? GetLong(candidate, "input_tokens");
            var output = GetLong(candidate, "outputTokens") ?? GetLong(candidate, "output_tokens");
            var cacheRead = GetLong(candidate, "cachedReadTokens") ?? GetLong(candidate, "cacheReadTokens") ?? GetLong(candidate, "cached_read_tokens");
            var cacheWrite = GetLong(candidate, "cachedWriteTokens") ?? GetLong(candidate, "cacheWriteTokens") ?? GetLong(candidate, "cached_write_tokens");
            if (input is null && output is null && cacheRead is null && cacheWrite is null)
            {
                continue;
            }

            decimal? cost = null;
            if (candidate.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object && GetDecimal(nested, "costUsdTicks") is { } ticks)
            {
                cost = ticks / XaiUsdTicksPerDollar;
            }

            // The model may sit beside the token fields or elsewhere on the message (for example in result._meta while the
            // tokens are in result.usage), so look through every candidate before giving up.
            var model = ReadModel(candidate) ?? ReadModel(content) ?? UsageCandidates(content).Select(ReadModel).FirstOrDefault(static x => x is not null) ?? "unknown";
            return new TelemetryModelUsage(model, input, output, cacheRead, cacheWrite, cost);
        }

        return null;
    }

    private static string? ReadModel(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
            ? Identifier(GetString(element, "modelId") ?? GetString(element, "model"), MaxModelLength, allowModelChars: true)
            : null;

    private static IEnumerable<JsonElement> UsageCandidates(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }

        if (Child(content, "usage") is { } usage)
        {
            yield return usage;
        }

        if (Child(content, "result") is { } result)
        {
            if (Child(result, "usage") is { } resultUsage)
            {
                yield return resultUsage;
            }

            if (Child(result, "_meta") is { } meta)
            {
                yield return meta;
            }
        }

        if (Child(content, "update") is { } update && Child(update, "usage") is { } updateUsage)
        {
            yield return updateUsage;
        }
    }

    private static JsonElement? Child(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static long TextBytes(JsonElement content)
    {
        var text = GetString(content, "text");
        if (text is null && Child(content, "update") is { } update)
        {
            if (Child(update, "content") is { } inner)
            {
                text = GetString(inner, "text");
            }
        }

        return text is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(text);
    }

    private static long Raw(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? ByteLength(value)
            : 0;

    private static (string Key, string Toolkit) Resolve(JsonElement update)
    {
        var kind = GetString(update, "toolKind");
        var server = GetString(update, "toolServer");
        if (kind is null || string.Equals(kind, ToolKinds.Other, StringComparison.Ordinal))
        {
            // The title is human text and is only used to classify, never stored. The tool name is preferred.
            var rawInput = update.TryGetProperty("rawInput", out var input) && input.ValueKind == JsonValueKind.Object ? input.GetRawText() : null;
            var resolution = ToolKindClassifier.Resolve(GetString(update, "kind"), GetString(update, "name") ?? GetString(update, "title"), rawInput);
            kind = resolution.Kind;
            server ??= resolution.Server;
        }

        var key = Identifier(GetString(update, "name"), MaxIdentifierLength, allowModelChars: false) ?? Identifier(kind, MaxIdentifierLength, allowModelChars: false) ?? ToolKinds.Other;
        return (key, Identifier(server, MaxIdentifierLength, allowModelChars: false) ?? string.Empty);
    }

    private static bool IsEditKind(JsonElement update)
    {
        var kind = GetString(update, "toolKind") ?? GetString(update, "kind");
        return string.Equals(kind, ToolKinds.Edit, StringComparison.OrdinalIgnoreCase) || string.Equals(kind, ToolKinds.Write, StringComparison.OrdinalIgnoreCase);
    }

    private static void CollectPaths(JsonElement update, ToolState state)
    {
        if (update.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array)
        {
            foreach (var location in locations.EnumerateArray())
            {
                if (GetString(location, "path") is { Length: > 0 } path)
                {
                    state.Paths.Add(path);
                }
            }
        }

        if (update.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (GetString(item, "type") == "diff" && GetString(item, "path") is { Length: > 0 } path)
                {
                    state.Paths.Add(path);
                }
            }
        }
    }

    /// <summary>Keeps a value only when it is an identifier-shaped label (no spaces, no free text).</summary>
    private static string? Identifier(string? value, int maxLength, bool allowModelChars)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maxLength)
        {
            return null;
        }

        foreach (var ch in value)
        {
            var ok = char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or ':' || (allowModelChars && ch is '/' or '@' or '+');
            if (!ok)
            {
                return null;
            }
        }

        return value;
    }

    private static TelemetryExtraction Of(SessionTelemetryDelta delta) => new(delta);

    private sealed class ToolState(string key, string toolkit, DateTimeOffset startedAt)
    {
        public string Key { get; } = key;

        public string Toolkit { get; } = toolkit;

        public DateTimeOffset StartedAt { get; } = startedAt;

        public long InputBytes { get; set; }

        public long OutputBytes { get; set; }

        public bool IsEdit { get; set; }

        public bool Finished { get; set; }

        public HashSet<string> Paths { get; } = new(StringComparer.Ordinal);
    }
}
