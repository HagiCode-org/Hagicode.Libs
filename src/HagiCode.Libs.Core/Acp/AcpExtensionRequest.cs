using System.Text.Json;

namespace HagiCode.Libs.Core.Acp;

/// <summary>
/// Answers an agent request whose method the ACP client does not handle itself, such as a vendor extension request.
/// </summary>
/// <remarks>
/// Returning <see langword="null" />, or throwing, keeps the default answer: a JSON-RPC <c>-32601</c> error. The handler is opt-in,
/// so providers that do not pass one keep their current behaviour.
/// </remarks>
/// <param name="method">The request method, for example <c>_x.ai/ask_user_question</c>.</param>
/// <param name="parameters">The request <c>params</c>.</param>
/// <param name="cancellationToken">Cancelled when the client closes.</param>
/// <returns>The JSON-RPC <c>result</c> to send back, or <see langword="null" /> when the method is not handled.</returns>
public delegate Task<JsonElement?> AcpExtensionRequestHandler(
    string method,
    JsonElement parameters,
    CancellationToken cancellationToken);

/// <summary>
/// A JSON-RPC error answer to an ACP request. It keeps the error <c>code</c> and <c>data</c> that a plain
/// <see cref="InvalidOperationException" /> loses, so a caller can read fields such as <c>data.http_status</c>.
/// </summary>
public sealed class AcpRpcException(string method, string? code, JsonElement? data, string message)
    : InvalidOperationException(message)
{
    /// <summary>Gets the ACP method whose request failed.</summary>
    public string Method { get; } = method;

    /// <summary>Gets the JSON-RPC error code as text, or <see langword="null" /> when the error had none.</summary>
    public string? Code { get; } = code;

    /// <summary>Gets a copy of the JSON-RPC error <c>data</c> payload, or <see langword="null" /> when there was none.</summary>
    public JsonElement? Data { get; } = data;
}
