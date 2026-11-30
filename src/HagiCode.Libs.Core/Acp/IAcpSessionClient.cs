using System.Text.Json;

namespace HagiCode.Libs.Core.Acp;

/// <summary>
/// Defines the minimal ACP session bootstrap contract used by CLI providers.
/// </summary>
public interface IAcpSessionClient : IAsyncDisposable
{
    /// <summary>
    /// Opens the underlying transport.
    /// </summary>
    /// <param name="cancellationToken">Cancels the connection attempt.</param>
    Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Initializes the ACP protocol.
    /// </summary>
    /// <param name="cancellationToken">Cancels the initialize request.</param>
    /// <returns>The raw initialize result.</returns>
    Task<JsonElement> InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Invokes an initialize-time bootstrap RPC such as provider authentication.
    /// </summary>
    /// <param name="method">The bootstrap method name.</param>
    /// <param name="parameters">The request parameters.</param>
    /// <param name="cancellationToken">Cancels the bootstrap request.</param>
    /// <returns>The raw bootstrap result.</returns>
    Task<JsonElement> InvokeBootstrapMethodAsync(
        string method,
        object? parameters = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or resumes an ACP session.
    /// </summary>
    /// <param name="workingDirectory">The working directory bound to the session.</param>
    /// <param name="sessionId">An optional session identifier to resume. Boundary whitespace is trimmed before reuse is decided.</param>
    /// <param name="model">An optional model applied after the session is ready. Boundary whitespace is trimmed and empty-after-trim values are ignored.</param>
    /// <param name="cancellationToken">Cancels the bootstrap operation.</param>
    /// <returns>The resulting session handle.</returns>
    Task<AcpSessionHandle> StartSessionAsync(
        string workingDirectory,
        string? sessionId,
        string? model,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates the execution mode for an existing ACP session.
    /// </summary>
    /// <param name="sessionId">The target session identifier.</param>
    /// <param name="modeId">The mode identifier to activate.</param>
    /// <param name="cancellationToken">Cancels the mode update request.</param>
    /// <returns>The raw mode update result.</returns>
    Task<JsonElement> SetModeAsync(string sessionId, string modeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends one prompt through ACP.
    /// </summary>
    /// <param name="sessionId">The target session identifier.</param>
    /// <param name="prompt">The prompt text.</param>
    /// <param name="cancellationToken">Cancels the prompt request.</param>
    /// <returns>The raw prompt result.</returns>
    Task<JsonElement> SendPromptAsync(string sessionId, string prompt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends one prompt through ACP with inline image blocks after the text block.
    /// </summary>
    /// <param name="sessionId">The target session identifier.</param>
    /// <param name="prompt">The prompt text.</param>
    /// <param name="images">The inline images, sent in order. An empty list sends the same frame as the text-only overload.</param>
    /// <param name="cancellationToken">Cancels the prompt request.</param>
    /// <returns>The raw prompt result.</returns>
    /// <exception cref="NotSupportedException">Thrown by implementations without inline image support when <paramref name="images"/> is not empty.</exception>
    Task<JsonElement> SendPromptAsync(
        string sessionId,
        string prompt,
        IReadOnlyList<AcpImageBlock> images,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count == 0)
        {
            return SendPromptAsync(sessionId, prompt, cancellationToken);
        }

        throw new NotSupportedException($"{GetType().Name} does not support inline image prompts.");
    }

    /// <summary>
    /// Sends one prompt with inline image blocks and always enqueues an end-of-prompt marker, whatever the stop reason.
    /// The marker is a <c>session/update</c> notification whose update kind is <c>prompt_completed</c>, queued after every update
    /// of the prompt. It is the only way for a caller to know, in wire order, that the prompt has finished.
    /// </summary>
    /// <param name="sessionId">The target session identifier.</param>
    /// <param name="prompt">The prompt text.</param>
    /// <param name="images">The inline images, sent in order after the text block.</param>
    /// <param name="cancellationToken">Cancels the prompt request.</param>
    /// <returns>The raw prompt result.</returns>
    /// <exception cref="NotSupportedException">Thrown by implementations that do not support the end-of-prompt marker.</exception>
    Task<JsonElement> SendPromptWithCompletionMarkerAsync(
        string sessionId,
        string prompt,
        IReadOnlyList<AcpImageBlock> images,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException($"{GetType().Name} does not support the end-of-prompt marker.");
    }

    /// <summary>
    /// Sets one session configuration option (<c>session/set_config_option</c>), such as the model, the effort or the mode.
    /// </summary>
    /// <param name="sessionId">The target session identifier.</param>
    /// <param name="configId">The option identifier as the agent reported it in its configuration options.</param>
    /// <param name="value">The value to select.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The raw result: the full option list after the change.</returns>
    /// <exception cref="NotSupportedException">Thrown by implementations that do not support configuration options.</exception>
    Task<JsonElement> SetConfigOptionAsync(
        string sessionId,
        string configId,
        string value,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException($"{GetType().Name} does not support session configuration options.");
    }

    /// <summary>
    /// Sends one request with the given method name and parameters and returns its raw result. The method name is sent unchanged,
    /// so a caller can use methods this library does not know by name. The initialize request must have completed first.
    /// </summary>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The request parameters.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The raw result.</returns>
    Task<JsonElement> SendRequestAsync(string method, object? parameters = null, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException($"{GetType().Name} does not support generic ACP requests.");
    }

    /// <summary>
    /// Sends a provider-specific extension request, such as <c>_session/steering</c>. The method must start with an underscore,
    /// which ACP reserves for extension methods; the name and the answer pass through unchanged.
    /// </summary>
    /// <param name="method">The extension method name, starting with an underscore.</param>
    /// <param name="parameters">The request parameters.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <returns>The raw answer.</returns>
    Task<JsonElement> InvokeExtensionRequestAsync(string method, object? parameters = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (!method.StartsWith('_'))
        {
            throw new ArgumentException($"Extension method '{method}' must start with an underscore.", nameof(method));
        }

        return SendRequestAsync(method, parameters, cancellationToken);
    }

    /// <summary>
    /// Sends the <c>session/cancel</c> notification, which interrupts the running prompt of the session. The agent answers the
    /// prompt with the cancelled stop reason.
    /// </summary>
    /// <param name="sessionId">The session whose prompt is cancelled.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    Task CancelSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException($"{GetType().Name} does not support session cancellation.");
    }

    /// <summary>
    /// Streams inbound ACP notifications.
    /// </summary>
    /// <param name="cancellationToken">Cancels notification enumeration.</param>
    /// <returns>The inbound notifications.</returns>
    IAsyncEnumerable<AcpNotification> ReceiveNotificationsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the latest transport diagnostics snapshot (e.g. subprocess stderr), or null when none is available.
    /// Providers use this to surface executor failures that are printed to stderr instead of being reported as
    /// structured ACP terminal events.
    /// </summary>
    string? GetDiagnosticSummary();
}