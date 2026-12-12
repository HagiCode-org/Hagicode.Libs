using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

namespace HagiCode.Libs.Core.Acp;

/// <summary>
/// Provides minimal JSON-RPC request/response handling for ACP transports.
/// </summary>
public sealed class AcpJsonRpcClient : IAsyncDisposable
{
    private readonly IAcpTransport _transport;
    private readonly Channel<AcpNotification> _notifications = Channel.CreateUnbounded<AcpNotification>();
    private readonly ConcurrentDictionary<string, PendingRequest> _pendingRequests = new(StringComparer.Ordinal);
    private readonly JsonSerializerOptions _serializerOptions = new(JsonSerializerDefaults.Web);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly AcpPermissionRequestHandler? _permissionRequestHandler;
    private readonly bool _preferOneTimePermission;
    private readonly AcpElicitationRequestHandler? _elicitationRequestHandler;
    private readonly AcpExtensionRequestHandler? _extensionRequestHandler;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<Task, byte> _inboundRequests = new();

    private Task? _listenTask;
    private long _nextRequestId;
    private bool _connected;
    private bool _disposed;

    /// <summary>
    /// The longest time <see cref="DisposeAsync" /> waits for inbound requests that are still being answered.
    /// </summary>
    private static readonly TimeSpan InboundRequestDrainTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Initializes a new instance of the <see cref="AcpJsonRpcClient" /> class.
    /// </summary>
    /// <param name="transport">The transport used for raw message exchange.</param>
    /// <param name="permissionRequestHandler">
    /// Optional handler that sees every <c>session/request_permission</c> request after it is published as a notification and
    /// before the default answer applies. It runs on a thread-pool thread, so the receive loop keeps reading while it waits,
    /// and its token is cancelled when the client is disposed. A <see langword="null" /> decision, or no handler, keeps the
    /// default answer.
    /// </param>
    /// <param name="preferOneTimePermission">
    /// When <see langword="true" />, the default answer picks a one-time allowance (<c>allow_once</c>) before a permanent one.
    /// It only applies to this client; <see langword="false" /> keeps the default order of <c>allow_always</c> first.
    /// </param>
    /// <param name="elicitationRequestHandler">
    /// Optional handler for <c>elicitation/create</c> server requests. Without a handler, or when it returns <see langword="null" />
    /// or throws, the request is declined at once, so the agent never waits on it.
    /// </param>
    /// <param name="extensionRequestHandler">
    /// Optional handler for agent requests whose method this client does not handle itself, such as vendor <c>_x.ai/*</c>
    /// requests. A <see langword="null" /> result, or no handler, keeps the default <c>-32601</c> answer.
    /// </param>
    public AcpJsonRpcClient(
        IAcpTransport transport,
        AcpPermissionRequestHandler? permissionRequestHandler = null,
        bool preferOneTimePermission = false,
        AcpElicitationRequestHandler? elicitationRequestHandler = null,
        AcpExtensionRequestHandler? extensionRequestHandler = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _permissionRequestHandler = permissionRequestHandler;
        _preferOneTimePermission = preferOneTimePermission;
        _elicitationRequestHandler = elicitationRequestHandler;
        _extensionRequestHandler = extensionRequestHandler;
    }

    /// <summary>
    /// Sends one JSON-RPC notification (a request without an id). The receiver does not answer it.
    /// </summary>
    /// <param name="method">The notification method name.</param>
    /// <param name="parameters">The notification parameters.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public async Task NotifyAsync(string method, object? parameters = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        EnsureConnected();
        ArgumentException.ThrowIfNullOrWhiteSpace(method);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", method);
            if (parameters is not null)
            {
                writer.WritePropertyName("params");
                JsonSerializer.Serialize(writer, parameters, _serializerOptions);
            }

            writer.WriteEndObject();
        }

        await SendAsync(System.Text.Encoding.UTF8.GetString(stream.ToArray()), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens the underlying transport and starts the receive loop.
    /// </summary>
    /// <param name="cancellationToken">Cancels the connection attempt.</param>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_connected)
        {
            throw new InvalidOperationException("The ACP JSON-RPC client is already connected.");
        }

        await _transport.ConnectAsync(cancellationToken);
        _connected = true;
        _listenTask = Task.Run(() => ListenAsync(_disposeCts.Token), CancellationToken.None);
    }

    /// <summary>
    /// Invokes one JSON-RPC method and deserializes the result.
    /// </summary>
    /// <typeparam name="T">The expected result type.</typeparam>
    /// <param name="method">The method name.</param>
    /// <param name="parameters">The request parameters.</param>
    /// <param name="cancellationToken">Cancels the invocation.</param>
    /// <returns>The deserialized result.</returns>
    public async Task<T?> InvokeAsync<T>(
        string method,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        EnsureConnected();
        ArgumentException.ThrowIfNullOrWhiteSpace(method);

        var requestId = Interlocked.Increment(ref _nextRequestId).ToString(CultureInfo.InvariantCulture);
        var pendingRequest = new PendingRequest(method);
        if (!_pendingRequests.TryAdd(requestId, pendingRequest))
        {
            throw new InvalidOperationException($"Failed to register pending ACP request '{requestId}'.");
        }

        try
        {
            await SendAsync(CreateRequestPayload(requestId, method, parameters), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _pendingRequests.TryRemove(requestId, out _);
            throw;
        }

        using var cancellationRegistration = cancellationToken.Register(
            static state => ((PendingRequest)state!).TrySetCanceled(),
            pendingRequest);

        JsonElement result;
        try
        {
            result = await pendingRequest.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
        }

        return DeserializeResult<T>(result);
    }

    /// <summary>
    /// Streams inbound JSON-RPC notifications.
    /// </summary>
    /// <param name="cancellationToken">Cancels notification enumeration.</param>
    /// <returns>The inbound notifications.</returns>
    public IAsyncEnumerable<AcpNotification> ReceiveNotificationsAsync(CancellationToken cancellationToken = default)
    {
        return _notifications.Reader.ReadAllAsync(cancellationToken);
    }

    /// <summary>
    /// Appends a synthetic notification behind everything already received, so consumers see it in wire order.
    /// </summary>
    /// <param name="notification">The notification to publish.</param>
    internal void EnqueueNotification(AcpNotification notification)
    {
        _notifications.Writer.TryWrite(notification);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _disposeCts.Cancel();

        Exception? listenException = null;
        if (_listenTask is not null)
        {
            try
            {
                await _listenTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                listenException = ex;
            }
        }

        await WaitForInboundRequestsAsync().ConfigureAwait(false);
        _disposeCts.Dispose();
        await _transport.DisposeAsync().ConfigureAwait(false);

        if (listenException is not null)
        {
            throw listenException;
        }
    }

    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        Exception? terminalException = null;
        var parsedMessageCount = 0;
        var ignoredCommentCount = 0;
        var sawNonCommentPayload = false;
        string? lastIgnoredComment = null;
        string? lastMalformedPayload = null;

        try
        {
            await foreach (var frame in _transport.ReceiveMessagesAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(frame))
                {
                    continue;
                }

                foreach (var payload in AcpTransportMessageParser.SplitIncomingPayloads(frame))
                {
                    if (string.IsNullOrWhiteSpace(payload))
                    {
                        continue;
                    }

                    var sanitized = AcpTransportMessageParser.SanitizeIncomingMessage(payload, out var ignoredComment);
                    if (!string.IsNullOrWhiteSpace(ignoredComment))
                    {
                        ignoredCommentCount++;
                        lastIgnoredComment = ignoredComment;
                    }

                    if (string.IsNullOrWhiteSpace(sanitized))
                    {
                        continue;
                    }

                    sawNonCommentPayload = true;

                    try
                    {
                        using var document = JsonDocument.Parse(sanitized);
                        DispatchMessage(document.RootElement.Clone());
                        parsedMessageCount++;
                    }
                    catch (JsonException)
                    {
                        lastMalformedPayload = payload.Length > 200 ? payload[..200] + "..." : payload;
                    }
                }
            }

            if (parsedMessageCount == 0 && sawNonCommentPayload && lastMalformedPayload is not null)
            {
                terminalException = new InvalidOperationException(
                    $"ACP transport ended after malformed payloads before a valid JSON-RPC message was received. Last malformed payload: {lastMalformedPayload}");
            }
            else if (parsedMessageCount == 0 && !sawNonCommentPayload && ignoredCommentCount > 0)
            {
                terminalException = new InvalidOperationException(
                    $"ACP transport ended after only ignorable comment payloads; no valid JSON-RPC message was received. Last ignored comment: {lastIgnoredComment}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            terminalException = ex;
        }
        finally
        {
            if (terminalException is not null)
            {
                foreach (var pendingRequest in _pendingRequests.Values)
                {
                    pendingRequest.TrySetException(terminalException);
                }
            }

            _notifications.Writer.TryComplete(terminalException);
        }
    }

    private void DispatchMessage(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (message.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String)
        {
            if (message.TryGetProperty("id", out var requestIdElement))
            {
                TrackInboundRequest(HandleInboundRequestAsync(
                    requestIdElement.Clone(),
                    methodElement.GetString()!,
                    message.TryGetProperty("params", out var requestParamsElement) ? requestParamsElement.Clone() : default,
                    _disposeCts.Token));
                return;
            }

            var parameters = message.TryGetProperty("params", out var paramsElement)
                ? paramsElement.Clone()
                : default;
            _notifications.Writer.TryWrite(new AcpNotification(methodElement.GetString()!, parameters));
            return;
        }

        if (!message.TryGetProperty("id", out var idElement))
        {
            return;
        }

        var requestId = GetRequestId(idElement);
        if (!_pendingRequests.TryGetValue(requestId, out var pendingRequest))
        {
            return;
        }

        if (message.TryGetProperty("error", out var errorElement))
        {
            pendingRequest.TrySetException(CreateRpcException(pendingRequest.Method, errorElement));
            return;
        }

        if (message.TryGetProperty("result", out var resultElement))
        {
            pendingRequest.TrySetResult(resultElement.Clone());
            return;
        }

        pendingRequest.TrySetException(new InvalidOperationException(
            $"ACP response for method '{pendingRequest.Method}' did not contain a result or error payload."));
    }

    private Exception CreateRpcException(string method, JsonElement errorElement)
    {
        var message = errorElement.TryGetProperty("message", out var messageElement) &&
                      messageElement.ValueKind == JsonValueKind.String
            ? messageElement.GetString()
            : null;
        var code = errorElement.TryGetProperty("code", out var codeElement) &&
                   codeElement.ValueKind is JsonValueKind.Number or JsonValueKind.String
            ? codeElement.ToString()
            : null;

        var errorMessage =
            $"ACP method '{method}' failed{(string.IsNullOrWhiteSpace(code) ? string.Empty : $" with code {code}")}: {message ?? "Unknown error."}";
        var diagnostics = (_transport as IAcpTransportDiagnosticsSource)?.GetDiagnosticSummary();
        if (!string.IsNullOrWhiteSpace(diagnostics))
        {
            errorMessage = $"{errorMessage}{System.Environment.NewLine}ACP transport diagnostics: {diagnostics}";
        }

        var data = errorElement.TryGetProperty("data", out var dataElement) ? dataElement.Clone() : (JsonElement?)null;
        return new AcpRpcException(method, code, data, errorMessage);
    }

    private async Task HandleInboundRequestAsync(
        JsonElement requestIdElement,
        string method,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.Equals(method, "session/request_permission", StringComparison.OrdinalIgnoreCase))
            {
                _notifications.Writer.TryWrite(new AcpNotification(method, parameters.Clone()));
            }

            if (string.Equals(method, "elicitation/create", StringComparison.OrdinalIgnoreCase) && _elicitationRequestHandler is not null)
            {
                // The form request is also published in stream order, wrapped with its JSON-RPC id, so a reader sees the question at
                // its place among the session updates. The answer still goes back through the handler.
                _notifications.Writer.TryWrite(new AcpNotification(
                    method,
                    JsonSerializer.SerializeToElement(new
                    {
                        requestId = GetRequestId(requestIdElement),
                        parameters,
                    })));
            }

            var result = method switch
            {
                "fs/read_text_file" => CreateReadTextFileResponse(parameters),
                "fs/write_text_file" => await CreateWriteTextFileResponseAsync(parameters, cancellationToken).ConfigureAwait(false),
                "session/request_permission" when _permissionRequestHandler is null => CreateRequestPermissionResponse(parameters, _preferOneTimePermission),
                "session/request_permission" => await DecideRequestPermissionAsync(_permissionRequestHandler!, parameters, _preferOneTimePermission, cancellationToken).ConfigureAwait(false),
                "elicitation/create" => await DecideElicitationAsync(_elicitationRequestHandler, parameters, GetRequestId(requestIdElement), cancellationToken).ConfigureAwait(false),
                _ => await DecideExtensionRequestAsync(method, parameters, cancellationToken).ConfigureAwait(false)
            };

            await SendAsync(
                CreateResponsePayload(requestIdElement, result),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client is closing: nobody is left to answer, and a reply with a cancelled token cannot be written.
        }
        catch (Exception ex)
        {
            try
            {
                await SendAsync(
                    CreateErrorPayload(requestIdElement, -32601, ex.Message),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The transport is gone; this fire-and-forget task must not fault unobserved.
            }
        }
    }

    private async Task<JsonElement> DecideExtensionRequestAsync(
        string method,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        var answer = _extensionRequestHandler is null
            ? null
            : await _extensionRequestHandler(method, parameters, cancellationToken).ConfigureAwait(false);
        return answer ?? throw new InvalidOperationException($"ACP inbound method '{method}' is not supported.");
    }

    private static async Task<JsonElement> DecideRequestPermissionAsync(
        AcpPermissionRequestHandler handler,
        JsonElement parameters,
        bool preferOneTimePermission,
        CancellationToken cancellationToken)
    {
        var request = AcpPermissionRequest.FromParameters(parameters);

        // Run the handler off the receive loop, and stop waiting when the client closes even if the handler ignores its token.
        var handlerTask = Task.Run(() => handler(request, cancellationToken), cancellationToken);
        _ = handlerTask.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        var decision = await handlerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (decision is null)
        {
            return CreateRequestPermissionResponse(parameters, preferOneTimePermission);
        }

        return decision.SelectedOptionId is { } optionId
            ? JsonSerializer.SerializeToElement(new
            {
                outcome = new
                {
                    outcome = "selected",
                    optionId
                }
            })
            : JsonSerializer.SerializeToElement(new
            {
                outcome = new
                {
                    outcome = "cancelled"
                }
            });
    }

    /// <summary>
    /// Answers an <c>elicitation/create</c> request. Accepted answers carry the content; every other outcome is a decline, so the
    /// agent is never left waiting for an answer that will not come.
    /// </summary>
    private static async Task<JsonElement> DecideElicitationAsync(
        AcpElicitationRequestHandler? handler,
        JsonElement parameters,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (handler is null)
        {
            return JsonSerializer.SerializeToElement(new { action = "decline" });
        }

        var request = AcpElicitationRequest.FromParameters(parameters, requestId);
        AcpElicitationDecision? decision;
        try
        {
            var handlerTask = Task.Run(() => handler(request, cancellationToken), cancellationToken);
            _ = handlerTask.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            decision = await handlerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            decision = null;
        }

        if (decision is not { Accepted: true, Content: { } content })
        {
            return JsonSerializer.SerializeToElement(new { action = "decline" });
        }

        return JsonSerializer.SerializeToElement(new
        {
            action = "accept",
            content
        });
    }

    private async Task SendAsync(string payload, CancellationToken cancellationToken)
    {
        // One write at a time: a delayed permission answer must not interleave with another request on the transport.
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _transport.SendMessageAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void TrackInboundRequest(Task inboundRequest)
    {
        if (inboundRequest.IsCompleted)
        {
            return;
        }

        _inboundRequests.TryAdd(inboundRequest, 0);
        _ = inboundRequest.ContinueWith(
            static (completed, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(completed, out _),
            _inboundRequests,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task WaitForInboundRequestsAsync()
    {
        var pending = _inboundRequests.Keys.Where(static task => !task.IsCompleted).ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        try
        {
            // Every inbound task handles its own failures; the timeout only bounds a transport write that ignores cancellation.
            await Task.WhenAll(pending).WaitAsync(InboundRequestDrainTimeout).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static JsonElement CreateReadTextFileResponse(JsonElement parameters)
    {
        var path = GetRequiredString(parameters, "path");
        var startLine = GetOptionalInt(parameters, "line") ?? 1;
        var limit = GetOptionalInt(parameters, "limit");

        var allLines = File.ReadAllLines(path);
        var startIndex = Math.Max(startLine - 1, 0);
        var selectedLines = limit is > 0
            ? allLines.Skip(startIndex).Take(limit.Value)
            : allLines.Skip(startIndex);

        return JsonSerializer.SerializeToElement(new
        {
            content = string.Join(global::System.Environment.NewLine, selectedLines)
        });
    }

    private static async Task<JsonElement> CreateWriteTextFileResponseAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var path = GetRequiredString(parameters, "path");
        var content = GetRequiredString(parameters, "content");
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await File.WriteAllTextAsync(path, content, cancellationToken).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(new { });
    }

    private static JsonElement CreateRequestPermissionResponse(JsonElement parameters, bool preferOneTimePermission)
    {
        var selectedOptionId = ResolvePermissionOptionId(parameters, preferOneTimePermission);
        return JsonSerializer.SerializeToElement(new
        {
            outcome = new
            {
                outcome = "selected",
                optionId = selectedOptionId
            }
        });
    }

    /// <summary>
    /// Picks the option id for the default permission answer. Matching is by <c>kind</c>, never by <c>optionId</c>, because
    /// CodeBuddy names its one-time allowance <c>allow</c>. Default order: <c>allow_always</c>, <c>allow_once</c>, first option.
    /// With <paramref name="preferOneTimePermission" />: <c>allow_once</c>, <c>allow_always</c>, first option.
    /// </summary>
    private static string ResolvePermissionOptionId(JsonElement parameters, bool preferOneTimePermission)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("options", out var optionsElement) ||
            optionsElement.ValueKind != JsonValueKind.Array)
        {
            return "allow";
        }

        string? allowOnceOptionId = null;
        string? allowAlwaysOptionId = null;
        string? firstOptionId = null;
        foreach (var option in optionsElement.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var optionId = TryGetOptionalString(option, "optionId");
            if (string.IsNullOrWhiteSpace(optionId))
            {
                continue;
            }

            firstOptionId ??= optionId;
            var kind = TryGetOptionalString(option, "kind");
            if (string.Equals(kind, "allow_always", StringComparison.OrdinalIgnoreCase))
            {
                if (!preferOneTimePermission)
                {
                    return optionId;
                }

                allowAlwaysOptionId ??= optionId;
            }

            if (allowOnceOptionId is null &&
                string.Equals(kind, "allow_once", StringComparison.OrdinalIgnoreCase))
            {
                allowOnceOptionId = optionId;
            }
        }

        return preferOneTimePermission
            ? allowOnceOptionId ?? allowAlwaysOptionId ?? firstOptionId ?? "allow"
            : allowOnceOptionId ?? firstOptionId ?? "allow";
    }

    private static string? TryGetOptionalString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var propertyElement) &&
               propertyElement.ValueKind == JsonValueKind.String
            ? propertyElement.GetString()
            : null;
    }

    private static string GetRequiredString(JsonElement parameters, string propertyName)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty(propertyName, out var propertyElement) ||
            propertyElement.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"ACP inbound request is missing required string parameter '{propertyName}'.");
        }

        return propertyElement.GetString() ?? string.Empty;
    }

    private static int? GetOptionalInt(JsonElement parameters, string propertyName)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty(propertyName, out var propertyElement) ||
            propertyElement.ValueKind != JsonValueKind.Number ||
            !propertyElement.TryGetInt32(out var value))
        {
            return null;
        }

        return value;
    }

    private string CreateRequestPayload(string requestId, string method, object? parameters)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", requestId);
            writer.WriteString("method", method);
            if (parameters is not null)
            {
                writer.WritePropertyName("params");
                JsonSerializer.Serialize(writer, parameters, _serializerOptions);
            }

            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string CreateResponsePayload(JsonElement requestIdElement, JsonElement result)
    {
        return "{\"jsonrpc\":\"2.0\",\"id\":" + requestIdElement.GetRawText() + ",\"result\":" + result.GetRawText() + "}";
    }

    private static string CreateErrorPayload(JsonElement requestIdElement, int code, string message)
    {
        var error = JsonSerializer.SerializeToElement(new
        {
            code,
            message
        });

        return "{\"jsonrpc\":\"2.0\",\"id\":" + requestIdElement.GetRawText() + ",\"error\":" + error.GetRawText() + "}";
    }

    private static string GetRequestId(JsonElement idElement)
    {
        return idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString() ?? string.Empty
            : idElement.GetRawText();
    }

    private T? DeserializeResult<T>(JsonElement result)
    {
        if (typeof(T) == typeof(JsonElement))
        {
            return (T)(object)result;
        }

        if (result.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return default;
        }

        return JsonSerializer.Deserialize<T>(result.GetRawText(), _serializerOptions);
    }

    private void EnsureConnected()
    {
        if (!_connected)
        {
            throw new InvalidOperationException("The ACP JSON-RPC client is not connected.");
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private sealed class PendingRequest
    {
        private readonly TaskCompletionSource<JsonElement> _completionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public PendingRequest(string method)
        {
            Method = method;
        }

        public string Method { get; }

        public Task<JsonElement> Task => _completionSource.Task;

        public void TrySetResult(JsonElement result) => _completionSource.TrySetResult(result);

        public void TrySetCanceled() => _completionSource.TrySetCanceled();

        public void TrySetException(Exception exception) => _completionSource.TrySetException(exception);
    }
}
