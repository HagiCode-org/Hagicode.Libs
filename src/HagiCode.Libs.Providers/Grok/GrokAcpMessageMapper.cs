using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Grok;

/// <summary>
/// Maps Grok ACP frames to the normalized <see cref="CliMessage"/> stream.
/// </summary>
internal static class GrokAcpMessageMapper
{
    /// <summary>The reason of a <c>terminal.cancelled</c> message that a user cancel produced.</summary>
    public const string UserCancelledReason = "user_cancelled";

    /// <summary>The reason of a <c>terminal.cancelled</c> message whose permission request was rejected.</summary>
    public const string PermissionRejectedReason = "permission_rejected";

    /// <summary>The reason of a <c>terminal.cancelled</c> message the agent ended without a user or permission cause.</summary>
    public const string AgentCancelledReason = "agent_cancelled";

    /// <summary>
    /// Builds the <c>session.started</c> or <c>session.resumed</c> message. The model catalog that Grok returns in
    /// <c>session/new</c> or <c>session/load</c> is carried as <c>current_model_id</c> and <c>available_models</c>,
    /// each model as <c>model_id</c> and <c>name</c>. The catalog is omitted when the response has none.
    /// </summary>
    public static CliMessage CreateSessionLifecycleMessage(AcpSessionHandle sessionHandle)
    {
        var messageType = sessionHandle.IsResumed ? "session.resumed" : "session.started";
        var content = new Dictionary<string, object?>
        {
            ["type"] = messageType,
            ["session_id"] = sessionHandle.SessionId
        };

        if (TryReadModelCatalog(sessionHandle.RawResponse, out var currentModelId, out var availableModels))
        {
            content["current_model_id"] = currentModelId;
            content["available_models"] = availableModels;
        }

        return new CliMessage(messageType, JsonSerializer.SerializeToElement(content));
    }

    private static bool TryReadModelCatalog(
        JsonElement response,
        out string? currentModelId,
        out List<Dictionary<string, object?>> availableModels)
    {
        currentModelId = null;
        availableModels = [];
        if (response.ValueKind != JsonValueKind.Object ||
            !response.TryGetProperty("models", out var models) ||
            models.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        currentModelId = TryGetString(models, "currentModelId");
        if (!models.TryGetProperty("availableModels", out var listed) || listed.ValueKind != JsonValueKind.Array)
        {
            return currentModelId is not null;
        }

        foreach (var model in listed.EnumerateArray())
        {
            var modelId = TryGetString(model, "modelId");
            if (string.IsNullOrWhiteSpace(modelId))
            {
                continue;
            }

            availableModels.Add(new Dictionary<string, object?>
            {
                ["model_id"] = modelId,
                ["name"] = TryGetString(model, "name") ?? modelId
            });
        }

        return currentModelId is not null || availableModels.Count > 0;
    }

    /// <summary>
    /// Maps one ACP notification. <c>session/update</c> kinds become normalized messages. Any other notification, including
    /// the <c>_x.ai/*</c> extensions, is passed through as <c>session.notification</c> and never fails the stream.
    /// </summary>
    public static IReadOnlyList<CliMessage> NormalizeNotification(AcpNotification notification)
    {
        if (!string.Equals(notification.Method, "session/update", StringComparison.OrdinalIgnoreCase) ||
            notification.Parameters.ValueKind != JsonValueKind.Object)
        {
            return [CreatePassThroughMessage(notification)];
        }

        var parameters = notification.Parameters;
        var sessionId = TryGetString(parameters, "sessionId") ?? string.Empty;
        if (!parameters.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object)
        {
            return [CreateUpdateMessage("session.update", sessionId, parameters)];
        }

        var updateKind = TryGetString(update, "sessionUpdate") ?? string.Empty;
        return updateKind switch
        {
            "agent_message_chunk" => [CreateTextUpdateMessage(sessionId, update, "assistant")],
            "agent_thought_chunk" => [CreateTextUpdateMessage(sessionId, update, "assistant.thought")],
            "tool_call" => [CreateUpdateMessage("tool.call", sessionId, AcpToolKindAnnotator.Annotate(update))],
            "tool_call_update" => [CreateUpdateMessage("tool.update", sessionId, AcpToolKindAnnotator.Annotate(update))],
            _ => [CreateUpdateMessage("session.update", sessionId, update)]
        };
    }

    /// <summary>
    /// Builds the terminal message for a finished <c>session/prompt</c>. A <c>cancelled</c> stop reason becomes
    /// <c>terminal.cancelled</c>; the reason tells a rejected permission apart from the other causes.
    /// </summary>
    public static CliMessage CreateTerminalMessage(string sessionId, JsonElement promptResult, bool permissionRejected)
    {
        var stopReason = TryGetString(promptResult, "stopReason");
        if (string.Equals(stopReason, "cancelled", StringComparison.OrdinalIgnoreCase))
        {
            return CreateCancelledMessage(
                sessionId,
                permissionRejected ? PermissionRejectedReason : AgentCancelledReason,
                promptResult);
        }

        return new CliMessage(
            "terminal.completed",
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "terminal.completed",
                ["session_id"] = sessionId,
                ["stop_reason"] = stopReason,
                ["text"] = TryGetPromptOutputText(promptResult),
                ["usage"] = TryGetUsage(promptResult),
                ["result"] = promptResult
            }));
    }

    /// <summary>Builds an <c>assistant</c> message from the prompt result when no text chunk was streamed.</summary>
    public static CliMessage CreateFallbackAssistantMessage(string sessionId, string text)
    {
        return new CliMessage(
            "assistant",
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "assistant",
                ["session_id"] = sessionId,
                ["text"] = text
            }));
    }

    /// <summary>Reads the final text from a prompt result, if the agent returned one.</summary>
    public static string? TryGetPromptOutputText(JsonElement promptResult)
    {
        return TryGetString(promptResult, "outputText") ?? TryGetString(promptResult, "text");
    }

    /// <summary>Builds a <c>terminal.cancelled</c> message for a user cancel.</summary>
    public static CliMessage CreateCancelledMessage(string sessionId, string reason, JsonElement? promptResult = null)
    {
        return new CliMessage(
            "terminal.cancelled",
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "terminal.cancelled",
                ["session_id"] = sessionId,
                ["stop_reason"] = "cancelled",
                ["reason"] = reason,
                ["usage"] = promptResult is { } result ? TryGetUsage(result) : null
            }));
    }

    /// <summary>
    /// Builds <c>terminal.failed</c> for a JSON-RPC error on <c>session/prompt</c>. The message is <c>error.data.message</c>
    /// when present, and <c>http_status</c> is copied from <c>error.data</c>, so a 403 is not mistaken for a stream end.
    /// </summary>
    public static CliMessage CreateRpcFailureMessage(string sessionId, AcpRpcException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var data = exception.Data;
        return new CliMessage(
            "terminal.failed",
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "terminal.failed",
                ["session_id"] = sessionId,
                ["message"] = TryGetString(data, "message") ?? exception.Message,
                ["code"] = exception.Code,
                ["http_status"] = TryGetInt(data, "http_status"),
                ["error_type"] = TryGetString(data, "error_type")
            }));
    }

    /// <summary>Builds <c>terminal.failed</c> for a failure that is not a JSON-RPC answer.</summary>
    public static CliMessage CreateTerminalFailureMessage(string sessionId, Exception exception)
    {
        return new CliMessage(
            "terminal.failed",
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "terminal.failed",
                ["session_id"] = sessionId,
                ["message"] = exception.Message
            }));
    }

    private static CliMessage CreatePassThroughMessage(AcpNotification notification)
    {
        return new CliMessage(
            "session.notification",
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = "session.notification",
                ["method"] = notification.Method,
                ["params"] = notification.Parameters
            }));
    }

    private static CliMessage CreateTextUpdateMessage(string sessionId, JsonElement update, string messageType)
    {
        return new CliMessage(
            messageType,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = messageType,
                ["session_id"] = sessionId,
                ["text"] = TryGetContentText(update),
                ["update"] = update
            }));
    }

    private static CliMessage CreateUpdateMessage(string messageType, string sessionId, JsonElement update)
    {
        return new CliMessage(
            messageType,
            JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["type"] = messageType,
                ["session_id"] = sessionId,
                ["update"] = update
            }));
    }

    private static string? TryGetContentText(JsonElement update)
    {
        if (!update.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return TryGetString(content, "text");
    }

    private static JsonElement? TryGetUsage(JsonElement promptResult)
    {
        if (promptResult.ValueKind != JsonValueKind.Object ||
            !promptResult.TryGetProperty("_meta", out var meta) ||
            meta.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return meta.Clone();
    }

    private static string? TryGetString(JsonElement? element, string propertyName)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return property.GetString();
    }

    private static int? TryGetInt(JsonElement? element, string propertyName)
    {
        if (element is not { ValueKind: JsonValueKind.Object } value ||
            !value.TryGetProperty(propertyName, out var property) ||
            property.ValueKind != JsonValueKind.Number ||
            !property.TryGetInt32(out var number))
        {
            return null;
        }

        return number;
    }
}
