using System.Text.Json;

namespace HagiCode.Libs.Core.Acp;

/// <summary>
/// An ACP <c>elicitation/create</c> server request: the agent asks the client to collect input from the user, for example an
/// answer to a question. The client must answer it with <see cref="AcpElicitationDecision"/>.
/// </summary>
/// <param name="Parameters">The raw <c>params</c> of the request, unchanged.</param>
/// <param name="RequestId">The JSON-RPC id of the request as text. The answer is sent back under this id.</param>
/// <param name="SessionId">The <c>sessionId</c> the request belongs to, or <see langword="null" /> when it has none.</param>
/// <param name="ToolCallId">The <c>toolCallId</c> of the tool that asked, or <see langword="null" /> when it has none.</param>
/// <param name="Message">The human-readable text of the request, or <see langword="null" /> when it has none.</param>
/// <param name="RequestedSchema">The raw <c>requestedSchema</c> of a form request. Default when the request has none.</param>
public sealed record AcpElicitationRequest(
    JsonElement Parameters,
    string RequestId,
    string? SessionId,
    string? ToolCallId,
    string? Message,
    JsonElement RequestedSchema)
{
    /// <summary>
    /// Reads a request from the raw <c>params</c> of an <c>elicitation/create</c> request. A missing or malformed field yields an
    /// empty value rather than an error.
    /// </summary>
    /// <param name="parameters">The raw request parameters.</param>
    /// <param name="requestId">The JSON-RPC id of the request as text.</param>
    public static AcpElicitationRequest FromParameters(JsonElement parameters, string requestId)
    {
        ArgumentNullException.ThrowIfNull(requestId);
        var toolCallId = ReadString(parameters, "toolCallId");
        var sessionId = ReadString(parameters, "sessionId");
        var message = ReadString(parameters, "message");
        var schema = parameters.ValueKind == JsonValueKind.Object &&
                     parameters.TryGetProperty("requestedSchema", out var schemaElement)
            ? schemaElement.Clone()
            : default;
        return new AcpElicitationRequest(parameters.Clone(), requestId, sessionId, toolCallId, message, schema);
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }
}

/// <summary>
/// The answer to an <see cref="AcpElicitationRequest"/>: accept with the content the user gave, or decline.
/// </summary>
public sealed record AcpElicitationDecision
{
    private AcpElicitationDecision(bool accepted, IReadOnlyDictionary<string, object?>? content)
    {
        Accepted = accepted;
        Content = content;
    }

    /// <summary>
    /// Gets the decision that declines the request. The agent receives <c>{"action":"decline"}</c>.
    /// </summary>
    public static AcpElicitationDecision Declined { get; } = new(false, null);

    /// <summary>
    /// Creates the decision that accepts the request with <paramref name="content" />, keyed by the schema field names.
    /// </summary>
    /// <param name="content">The field values. Each value is serialized as JSON.</param>
    public static AcpElicitationDecision Accept(IReadOnlyDictionary<string, object?> content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return new AcpElicitationDecision(true, content);
    }

    /// <summary>
    /// Gets a value indicating whether the decision accepts the request.
    /// </summary>
    public bool Accepted { get; }

    /// <summary>
    /// Gets the accepted field values, or <see langword="null" /> for a declined request.
    /// </summary>
    public IReadOnlyDictionary<string, object?>? Content { get; }
}

/// <summary>
/// Answers an ACP <c>elicitation/create</c> request. It runs off the receive loop. Returning <see langword="null" />, or throwing,
/// declines the request.
/// </summary>
/// <param name="request">The request to answer.</param>
/// <param name="cancellationToken">Cancelled when the client is closing.</param>
public delegate Task<AcpElicitationDecision?> AcpElicitationRequestHandler(
    AcpElicitationRequest request,
    CancellationToken cancellationToken);
