using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Qwen;

/// <summary>Maps the updates of one Qwen Code turn to <see cref="CliMessage"/> and keeps the turn's text and token usage.</summary>
internal sealed class QwenAcpMessageMapper(string sessionId)
{
    private static readonly (string Source, string Target)[] UsageFields =
    [
        ("inputTokens", "input_tokens"),
        ("outputTokens", "output_tokens"),
        ("totalTokens", "total_tokens"),
        ("thoughtTokens", "reasoning_tokens"),
        ("cachedReadTokens", "cached_read_tokens"),
    ];

    private readonly System.Text.StringBuilder _text = new();
    private readonly Dictionary<string, string> _toolNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _usage = new(StringComparer.Ordinal);

    public string AssistantText => _text.ToString();

    public static CliMessage CreateSessionLifecycleMessage(string sessionId, string resumeMode, string? requestedSessionId)
    {
        var type = resumeMode == "resumed" ? "session.resumed" : "session.started";
        return Create(type, sessionId, new()
        {
            ["resumeMode"] = resumeMode,
            ["resumed"] = resumeMode == "resumed",
            ["restarted"] = resumeMode == "restarted",
            ["requestedSessionId"] = requestedSessionId,
            ["requested_session_id"] = requestedSessionId,
        });
    }

    public CliMessage CreateTerminalMessage(string stopReason)
    {
        var payload = new Dictionary<string, object?> { ["stop_reason"] = stopReason, ["text"] = AssistantText };
        if (_usage.Count > 0)
        {
            payload["usage"] = _usage;
        }

        return Create("terminal.completed", sessionId, payload);
    }

    public CliMessage? Map(JsonElement update)
    {
        var kind = ReadString(update, "sessionUpdate");
        var meta = update.TryGetProperty("_meta", out var metaElement) && metaElement.ValueKind == JsonValueKind.Object
            ? metaElement
            : default;

        switch (kind)
        {
            case "agent_message_chunk":
            case "agent_thought_chunk":
                // Subagent output never enters the transcript.
                if (ReadString(meta, "parentToolCallId") is not null || ReadString(meta, "subagentId") is not null)
                {
                    return null;
                }

                AddUsage(meta);
                if (!update.TryGetProperty("content", out var content) || ReadString(content, "text") is not { Length: > 0 } text)
                {
                    return null;
                }

                if (kind == "agent_thought_chunk")
                {
                    return Create("reasoning", sessionId, new() { ["text"] = text });
                }

                _text.Append(text);
                return Create("assistant", sessionId, new() { ["text"] = text });

            case "tool_call":
                return CreateTool("tool.call", update, meta);

            case "tool_call_update":
                return ReadString(update, "status") switch
                {
                    "completed" => CreateTool("tool.completed", update, meta),
                    "failed" => CreateTool("tool.failed", update, meta),
                    // Updates without a status only report the tool lifecycle.
                    null => null,
                    _ => CreateTool("tool.update", update, meta),
                };

            default:
                return null;
        }
    }

    internal static string? ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private void AddUsage(JsonElement meta)
    {
        if (meta.ValueKind != JsonValueKind.Object || !meta.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var (source, target) in UsageFields)
        {
            if (usage.TryGetProperty(source, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            {
                _usage[target] = _usage.GetValueOrDefault(target) + number;
            }
        }
    }

    private CliMessage CreateTool(string type, JsonElement update, JsonElement meta)
    {
        var toolCallId = ReadString(update, "toolCallId");
        var toolName = ReadString(meta, "toolName");
        if (toolCallId is not null)
        {
            if (toolName is not null)
            {
                _toolNames[toolCallId] = toolName;
            }
            else
            {
                toolName = _toolNames.GetValueOrDefault(toolCallId);
            }
        }

        var texts = new List<string>();
        if (update.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.TryGetProperty("content", out var inner) && ReadString(inner, "text") is { Length: > 0 } innerText)
                {
                    texts.Add(innerText);
                }
            }
        }

        return Create(type, sessionId, new()
        {
            ["tool_name"] = toolName ?? ReadString(update, "title") ?? ReadString(update, "kind"),
            ["tool_call_id"] = toolCallId,
            ["status"] = ReadString(update, "status"),
            ["text"] = texts.Count > 0 ? string.Concat(texts) : null,
            ["update"] = AcpToolKindAnnotator.Annotate(update),
        });
    }

    private static CliMessage Create(string type, string sessionId, Dictionary<string, object?> payload)
    {
        payload["type"] = type;
        payload["session_id"] = sessionId;
        payload["sessionId"] = sessionId;
        return new CliMessage(type, JsonSerializer.SerializeToElement(payload));
    }
}
