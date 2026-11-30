using System.Text.Json;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.OpenCode;

/// <summary>
/// Maps OpenCode ACP updates and prompt results to the shared <see cref="CliMessage"/> contract. Message text keeps its structure;
/// nothing is trimmed here.
/// </summary>
internal static class OpenCodeAcpMessageMapper
{
    /// <summary>The <c>_meta</c> key under which OpenCode tags updates of a child session.</summary>
    internal const string ChildSessionMetaKey = "opencode/child-session";

    /// <summary>The stop reason of a prompt the user or the caller cancelled.</summary>
    internal const string CancelledStopReason = "cancelled";

    /// <summary>
    /// Creates the lifecycle message of a turn: <c>session.resumed</c> for a resumed session, <c>session.started</c> otherwise.
    /// </summary>
    /// <param name="sessionId">The session the turn runs on.</param>
    /// <param name="resumeMode">One of <c>started</c>, <c>resumed</c> or <c>restarted</c>.</param>
    /// <param name="requestedSessionId">The session identifier the caller asked to resume, or null.</param>
    /// <param name="imagesSupported">Whether the agent reported image prompt support in its handshake.</param>
    public static CliMessage CreateSessionLifecycleMessage(
        string sessionId,
        string resumeMode,
        string? requestedSessionId,
        bool imagesSupported)
    {
        var type = string.Equals(resumeMode, "resumed", StringComparison.Ordinal) ? "session.resumed" : "session.started";
        var payload = new Dictionary<string, object?>
        {
            ["type"] = type,
            ["session_id"] = sessionId,
            ["sessionId"] = sessionId,
            ["resumeMode"] = resumeMode,
            ["resumed"] = string.Equals(resumeMode, "resumed", StringComparison.Ordinal),
            ["restarted"] = string.Equals(resumeMode, "restarted", StringComparison.Ordinal),
            ["imagesSupported"] = imagesSupported,
        };
        AddIfNotEmpty(payload, "requested_session_id", requestedSessionId);
        AddIfNotEmpty(payload, "requestedSessionId", requestedSessionId);
        return new CliMessage(type, JsonSerializer.SerializeToElement(payload));
    }

    /// <summary>
    /// Creates an assistant text message for one chunk of the agent's answer.
    /// </summary>
    public static CliMessage CreateAssistantMessage(string sessionId, string text, string? messageId = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "assistant",
            ["session_id"] = sessionId,
            ["sessionId"] = sessionId,
            ["text"] = text,
        };
        AddIfNotEmpty(payload, "message_id", messageId);
        AddIfNotEmpty(payload, "messageId", messageId);
        return new CliMessage("assistant", JsonSerializer.SerializeToElement(payload));
    }

    /// <summary>
    /// Creates a reasoning message for one chunk of the agent's thinking.
    /// </summary>
    public static CliMessage CreateReasoningMessage(string sessionId, string text)
    {
        return new CliMessage(
            "reasoning",
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "reasoning",
                ["session_id"] = sessionId,
                ["sessionId"] = sessionId,
                ["text"] = text,
            }));
    }

    /// <summary>
    /// Creates the <see cref="OpenCodeUserInputRequest.MessageType"/> message that carries one question to the caller.
    /// </summary>
    public static CliMessage CreateQuestionMessage(OpenCodeUserInputRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new CliMessage(
            OpenCodeUserInputRequest.MessageType,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = OpenCodeUserInputRequest.MessageType,
                ["requestId"] = request.RequestId,
                ["sessionId"] = request.SessionId,
                ["toolCallId"] = request.ToolCallId,
                ["questions"] = request.Questions.Select(static question => new Dictionary<string, object>
                {
                    ["question"] = question.Question,
                    ["header"] = question.Header,
                    ["multiSelect"] = question.MultiSelect,
                    ["options"] = question.Options.Select(static option => new Dictionary<string, string>
                    {
                        ["label"] = option.Label,
                        ["description"] = option.Description,
                    }).ToArray(),
                }).ToArray(),
            }));
    }

    /// <summary>
    /// Creates the terminal message of a turn. A cancelled turn keeps the <c>cancelled</c> stop reason. Usage is included when the
    /// prompt result reported it.
    /// </summary>
    public static CliMessage CreateTerminalMessage(string sessionId, string stopReason, string text, JsonElement? usage)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "terminal.completed",
            ["session_id"] = sessionId,
            ["sessionId"] = sessionId,
            ["stop_reason"] = stopReason,
            ["text"] = text,
        };
        if (usage is { ValueKind: JsonValueKind.Object } usageElement)
        {
            payload["usage"] = BuildUsage(usageElement);
        }

        return new CliMessage("terminal.completed", JsonSerializer.SerializeToElement(payload));
    }

    /// <summary>
    /// Maps one <c>session/update</c> update to zero or more messages. Child-session updates are not mapped here: the tracker
    /// observes them and they never enter the transcript.
    /// </summary>
    /// <param name="sessionId">The prompted session.</param>
    /// <param name="update">The <c>update</c> object of the notification.</param>
    /// <returns>The messages in stream order, or an empty list for updates the transcript does not show.</returns>
    public static IReadOnlyList<CliMessage> MapUpdate(string sessionId, JsonElement update)
    {
        if (update.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var kind = ReadString(update, "sessionUpdate");
        switch (kind)
        {
            case "agent_message_chunk":
                return ReadContentText(update) is { Length: > 0 } text
                    ? [CreateAssistantMessage(sessionId, text)]
                    : [];
            case "agent_thought_chunk":
                return ReadContentText(update) is { Length: > 0 } thought
                    ? [CreateReasoningMessage(sessionId, thought)]
                    : [];
            case "tool_call":
                return [CreateToolMessage("tool.call", sessionId, AcpToolKindAnnotator.Annotate(update))];
            case "tool_call_update":
                return [CreateToolMessage(ResolveToolUpdateType(update), sessionId, AcpToolKindAnnotator.Annotate(update))];
            default:
                return [];
        }
    }

    /// <summary>
    /// Returns whether an update belongs to a child session, by the <c>opencode/child-session</c> metadata on the update or its
    /// notification parameters.
    /// </summary>
    internal static bool IsChildSessionUpdate(JsonElement parameters, JsonElement update)
    {
        return TryGetChildSessionMeta(parameters, update, out _);
    }

    /// <summary>
    /// Reads the child-session metadata of an update, from <c>update._meta</c> or <c>params._meta</c>.
    /// </summary>
    internal static bool TryGetChildSessionMeta(JsonElement parameters, JsonElement update, out JsonElement meta)
    {
        meta = default;
        foreach (var holder in new[] { update, parameters })
        {
            if (holder.ValueKind == JsonValueKind.Object &&
                holder.TryGetProperty("_meta", out var metaHolder) &&
                metaHolder.ValueKind == JsonValueKind.Object &&
                metaHolder.TryGetProperty(ChildSessionMetaKey, out var childMeta) &&
                childMeta.ValueKind == JsonValueKind.Object)
            {
                meta = childMeta;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads the text of an update's <c>content</c> block (<c>content.text</c>), keeping every character.
    /// </summary>
    internal static string? ReadContentText(JsonElement update)
    {
        if (!update.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return ReadString(content, "text");
    }

    private static string ResolveToolUpdateType(JsonElement update)
    {
        return ReadString(update, "status") switch
        {
            "completed" or "complete" or "done" or "success" or "succeeded" => "tool.completed",
            "failed" or "failure" or "error" => "tool.failed",
            _ => "tool.update",
        };
    }

    private static CliMessage CreateToolMessage(string messageType, string sessionId, JsonElement update)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = messageType,
            ["session_id"] = sessionId,
            ["sessionId"] = sessionId,
            ["tool_name"] = ReadString(update, "name") ?? ReadString(update, "title") ?? ReadString(update, "kind"),
            ["tool_call_id"] = ReadString(update, "toolCallId"),
            ["status"] = ReadString(update, "status"),
            ["text"] = ReadToolText(update),
            ["update"] = update,
        };
        return new CliMessage(messageType, JsonSerializer.SerializeToElement(payload));
    }

    /// <summary>
    /// Reads the text a tool reported: the text of its content blocks, or else a string raw output. Errors use the same field.
    /// </summary>
    private static string? ReadToolText(JsonElement update)
    {
        if (update.TryGetProperty("content", out var contentBlocks) && contentBlocks.ValueKind == JsonValueKind.Array)
        {
            var texts = new List<string>();
            foreach (var block in contentBlocks.EnumerateArray())
            {
                if (block.TryGetProperty("content", out var inner) && ReadString(inner, "text") is { Length: > 0 } innerText)
                {
                    texts.Add(innerText);
                }
            }

            if (texts.Count > 0)
            {
                return string.Concat(texts);
            }
        }

        if (update.TryGetProperty("rawOutput", out var rawOutput) && rawOutput.ValueKind == JsonValueKind.String)
        {
            return rawOutput.GetString();
        }

        return null;
    }

    private static Dictionary<string, object?> BuildUsage(JsonElement usage)
    {
        var result = new Dictionary<string, object?>();
        CopyNumber(usage, result, "inputTokens", "input_tokens");
        CopyNumber(usage, result, "outputTokens", "output_tokens");
        CopyNumber(usage, result, "totalTokens", "total_tokens");
        CopyNumber(usage, result, "thoughtTokens", "reasoning_tokens");
        CopyNumber(usage, result, "cachedReadTokens", "cached_read_tokens");
        return result;
    }

    private static void CopyNumber(JsonElement source, Dictionary<string, object?> target, string sourceName, string targetName)
    {
        if (source.TryGetProperty(sourceName, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
        {
            target[targetName] = number;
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

    private static void AddIfNotEmpty(Dictionary<string, object?> payload, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            payload[key] = value;
        }
    }
}
