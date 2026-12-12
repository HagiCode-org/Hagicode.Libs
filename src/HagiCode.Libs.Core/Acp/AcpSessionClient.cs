using System.Text.Json;
using System.Threading.Channels;

namespace HagiCode.Libs.Core.Acp;

/// <summary>
/// Implements a minimal ACP bootstrap and prompt session flow.
/// </summary>
public sealed class AcpSessionClient : IAcpSessionClient
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private const string SessionLoadBoundaryMethod = "hagicode/session-load-boundary";

    // The update kinds an agent uses to replay a stored conversation while session/load runs.
    private static readonly HashSet<string> ReplayedHistoryUpdateKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "user_message_chunk",
        "agent_message_chunk",
        "agent_thought_chunk",
        "tool_call",
        "tool_call_update",
        "plan"
    };
    private readonly AcpJsonRpcClient _rpcClient;
    private readonly Channel<AcpNotification> _sessionNotifications = Channel.CreateUnbounded<AcpNotification>();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly string? _agentNameHint;
    private readonly IAcpTransportDiagnosticsSource? _diagnosticsSource;
    private readonly bool _suppressSessionLoadReplay;
    private readonly bool _advertiseFileSystem;
    private readonly bool _offerElicitationForm;
    private volatile bool _replaySuppressed;
    private JsonElement? _initializeResult;
    private Task? _notificationPumpTask;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AcpSessionClient" /> class.
    /// </summary>
    /// <param name="transport">The raw ACP transport.</param>
    /// <param name="agentNameHint">An optional provider hint used when the agent does not advertise capabilities during initialize.</param>
    /// <param name="permissionRequestHandler">
    /// Optional handler that may decide each <c>session/request_permission</c> request before the default answer applies. It is
    /// passed to the underlying <see cref="AcpJsonRpcClient" />; <see langword="null" /> keeps the default answer for every request.
    /// </param>
    /// <param name="preferOneTimePermission">
    /// When <see langword="true" />, the default permission answer prefers a one-time allowance over a permanent one. It applies
    /// only to this client, so other ACP providers keep their answers.
    /// </param>
    /// <param name="suppressSessionLoadReplay">
    /// When <see langword="true" />, the conversation history an agent replays while <c>session/load</c> runs (message, thought
    /// and tool-call updates) is dropped instead of being passed on as new output. The replay is cut off at the point where
    /// <c>session/load</c> returns, so every update after it reaches the caller. It applies only to this client, so other ACP
    /// providers keep their behaviour.
    /// </param>
    /// <param name="advertiseFileSystem">
    /// When <see langword="true" />, the initialize request advertises the <c>fs</c> capabilities. It is the default for every
    /// provider; a provider whose agent runs its own file tools passes <see langword="false" />.
    /// </param>
    /// <param name="offerElicitationForm">
    /// When <see langword="true" />, the initialize request advertises <c>clientCapabilities.elicitation.form</c>, which lets the
    /// agent ask the client questions through <c>elicitation/create</c>. It is opt-in, so other providers keep their handshake.
    /// </param>
    /// <param name="elicitationRequestHandler">
    /// Answers <c>elicitation/create</c> requests. Without it every such request is declined at once.
    /// </param>
    public AcpSessionClient(
        IAcpTransport transport,
        string? agentNameHint = null,
        AcpPermissionRequestHandler? permissionRequestHandler = null,
        bool preferOneTimePermission = false,
        bool suppressSessionLoadReplay = false,
        bool advertiseFileSystem = true,
        bool offerElicitationForm = false,
        AcpElicitationRequestHandler? elicitationRequestHandler = null,
        AcpExtensionRequestHandler? extensionRequestHandler = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _suppressSessionLoadReplay = suppressSessionLoadReplay;
        _advertiseFileSystem = advertiseFileSystem;
        _offerElicitationForm = offerElicitationForm;
        _rpcClient = new AcpJsonRpcClient(transport, permissionRequestHandler, preferOneTimePermission, elicitationRequestHandler, extensionRequestHandler);
        _agentNameHint = Process.ArgumentValueNormalizer.NormalizeOptionalValue(agentNameHint);
        _diagnosticsSource = transport as IAcpTransportDiagnosticsSource;
    }

    /// <inheritdoc />
    public string? GetDiagnosticSummary()
    {
        return _diagnosticsSource?.GetDiagnosticSummary();
    }

    /// <inheritdoc />
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await _rpcClient.ConnectAsync(cancellationToken).ConfigureAwait(false);
        EnsureNotificationPumpStarted();
    }

    /// <inheritdoc />
    public async Task<JsonElement> InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initializeResult is { } cachedInitializeResult)
        {
            return cachedInitializeResult;
        }

        var initializeResult = await _rpcClient.InvokeAsync<JsonElement>(
            "initialize",
            new
            {
                protocolVersion = 1,
                clientCapabilities = BuildClientCapabilities(),
                clientInfo = new
                {
                    name = "HagiCode.Libs",
                    title = "HagiCode Libs",
                    version = typeof(AcpSessionClient).Assembly.GetName().Version?.ToString() ?? "0.0.0"
                }
            },
            cancellationToken).ConfigureAwait(false);

        _initializeResult = initializeResult;
        return initializeResult;
    }

    /// <inheritdoc />
    public async Task<JsonElement> InvokeBootstrapMethodAsync(
        string method,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);

        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        return await _rpcClient.InvokeAsync<JsonElement>(
            method,
            parameters,
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<AcpSessionHandle> StartSessionAsync(
        string workingDirectory,
        string? sessionId,
        string? model,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var normalizedSessionId = Process.ArgumentValueNormalizer.NormalizeOptionalValue(sessionId);
        var normalizedModel = Process.ArgumentValueNormalizer.NormalizeOptionalValue(model);
        var usesHermesSessionSettings = UsesHermesSessionSettings(_initializeResult, _agentNameHint);
        JsonElement sessionResult;
        string resolvedSessionId;
        var isResumed = normalizedSessionId is not null;
        if (isResumed)
        {
            if (_suppressSessionLoadReplay)
            {
                _replaySuppressed = true;
            }

            try
            {
                sessionResult = await _rpcClient.InvokeAsync<JsonElement>(
                    "session/load",
                    new
                    {
                        sessionId = normalizedSessionId,
                        cwd = workingDirectory,
                        mcpServers = Array.Empty<object>()
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (_suppressSessionLoadReplay)
                {
                    // The agent writes the replay before it answers session/load, and the RPC client queues notifications in
                    // arrival order. A marker queued here therefore follows every replayed update; the pump lifts the
                    // suppression when it reaches it, so nothing sent after the load is dropped.
                    _rpcClient.EnqueueNotification(new AcpNotification(
                        SessionLoadBoundaryMethod,
                        JsonSerializer.SerializeToElement(new { })));
                }
            }

            resolvedSessionId = normalizedSessionId!;
        }
        else
        {
            sessionResult = await _rpcClient.InvokeAsync<JsonElement>(
                "session/new",
                new
                {
                    cwd = workingDirectory,
                    mcpServers = Array.Empty<object>(),
                    settings = usesHermesSessionSettings && normalizedModel is not null
                        ? new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["model"] = normalizedModel
                        }
                        : null
                },
                cancellationToken).ConfigureAwait(false);
            resolvedSessionId = ParseSessionId(sessionResult);
        }

        if (normalizedModel is not null && !usesHermesSessionSettings)
        {
            await _rpcClient.InvokeAsync<JsonElement>(
                "session/set_model",
                new
                {
                    sessionId = resolvedSessionId,
                    modelId = normalizedModel
                },
                cancellationToken).ConfigureAwait(false);
        }

        return new AcpSessionHandle(resolvedSessionId, isResumed, sessionResult.Clone());
    }

    private static bool UsesHermesSessionSettings(JsonElement? initializeResult, string? agentNameHint)
    {
        if (string.Equals(agentNameHint, "hermes", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (initializeResult is not { ValueKind: JsonValueKind.Object } element)
        {
            return false;
        }

        if (!element.TryGetProperty("agentInfo", out var agentInfo) || agentInfo.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return agentInfo.TryGetProperty("name", out var nameElement)
               && nameElement.ValueKind == JsonValueKind.String
               && string.Equals(nameElement.GetString(), "hermes", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    public async Task<JsonElement> SetModeAsync(string sessionId, string modeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modeId);

        await InitializeAsync(cancellationToken).ConfigureAwait(false);

        var result = await _rpcClient.InvokeAsync<JsonElement>(
            "session/set_mode",
            new
            {
                sessionId,
                modeId
            },
            cancellationToken).ConfigureAwait(false);

        return result;
    }

    /// <inheritdoc />
    public Task<JsonElement> SendPromptAsync(string sessionId, string prompt, CancellationToken cancellationToken = default)
    {
        return SendPromptAsync(sessionId, prompt, Array.Empty<AcpImageBlock>(), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<JsonElement> SendPromptAsync(
        string sessionId,
        string prompt,
        IReadOnlyList<AcpImageBlock> images,
        CancellationToken cancellationToken = default)
    {
        var promptResult = await SendPromptBlocksAsync(sessionId, prompt, images, cancellationToken).ConfigureAwait(false);
        TryEnqueuePromptCompletedNotification(sessionId, promptResult);
        return promptResult;
    }

    /// <inheritdoc />
    public async Task<JsonElement> SendPromptWithCompletionMarkerAsync(
        string sessionId,
        string prompt,
        IReadOnlyList<AcpImageBlock> images,
        CancellationToken cancellationToken = default)
    {
        var promptResult = await SendPromptBlocksAsync(sessionId, prompt, images, cancellationToken).ConfigureAwait(false);

        // Unlike SendPromptAsync, every answered prompt gets a marker, so a caller that reads the notifications in order sees the
        // end of this prompt after all of its updates, whatever the stop reason (end_turn, cancelled, refusal).
        if (promptResult.ValueKind == JsonValueKind.Object)
        {
            _rpcClient.EnqueueNotification(new AcpNotification(
                "session/update",
                JsonSerializer.SerializeToElement(new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "prompt_completed",
                        stopReason = TryGetString(promptResult, "stopReason") ?? TryGetString(promptResult, "status")
                    },
                    result = promptResult
                })));
        }

        return promptResult;
    }

    private async Task<JsonElement> SendPromptBlocksAsync(
        string sessionId,
        string prompt,
        IReadOnlyList<AcpImageBlock> images,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentNullException.ThrowIfNull(images);

        // The text block always comes first; image blocks follow in the order given.
        var promptBlocks = new List<object>(images.Count + 1)
        {
            new
            {
                type = "text",
                text = prompt
            }
        };
        foreach (var image in images)
        {
            promptBlocks.Add(new
            {
                type = "image",
                data = image.Base64Data,
                mimeType = image.MimeType
            });
        }

        return await _rpcClient.InvokeAsync<JsonElement>(
            "session/prompt",
            new
            {
                sessionId,
                prompt = promptBlocks
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<JsonElement> SetConfigOptionAsync(
        string sessionId,
        string configId,
        string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(configId);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);

        return await _rpcClient.InvokeAsync<JsonElement>(
            "session/set_config_option",
            new
            {
                sessionId,
                configId,
                value
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<JsonElement> SendRequestAsync(string method, object? parameters = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        return _rpcClient.InvokeAsync<JsonElement>(method, parameters, cancellationToken);
    }

    /// <inheritdoc />
    public Task<JsonElement> InvokeExtensionRequestAsync(string method, object? parameters = null, CancellationToken cancellationToken = default)
    {
        // ACP reserves the leading underscore for provider-specific methods; the name is sent exactly as given.
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        if (!method.StartsWith('_'))
        {
            throw new ArgumentException($"Extension method '{method}' must start with an underscore.", nameof(method));
        }

        return SendRequestAsync(method, parameters, cancellationToken);
    }

    /// <inheritdoc />
    public Task CancelSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _rpcClient.NotifyAsync("session/cancel", new { sessionId }, cancellationToken);
    }

    private JsonElement BuildClientCapabilities()
    {
        var capabilities = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (_advertiseFileSystem)
        {
            capabilities["fs"] = new
            {
                readTextFile = true,
                writeTextFile = true
            };
        }

        if (_offerElicitationForm)
        {
            capabilities["elicitation"] = new
            {
                form = new { }
            };
        }

        return JsonSerializer.SerializeToElement(capabilities, SerializerOptions);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<AcpNotification> ReceiveNotificationsAsync(CancellationToken cancellationToken = default)
    {
        return _sessionNotifications.Reader.ReadAllAsync(cancellationToken);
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

        Exception? notificationPumpException = null;
        if (_notificationPumpTask is not null)
        {
            try
            {
                await _notificationPumpTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                notificationPumpException = ex;
            }
        }

        _disposeCts.Dispose();
        await _rpcClient.DisposeAsync().ConfigureAwait(false);

        if (notificationPumpException is not null)
        {
            throw notificationPumpException;
        }
    }

    private void EnsureNotificationPumpStarted()
    {
        _notificationPumpTask ??= Task.Run(() => PumpNotificationsAsync(_disposeCts.Token), CancellationToken.None);
    }

    private async Task PumpNotificationsAsync(CancellationToken cancellationToken)
    {
        Exception? terminalException = null;
        try
        {
            await foreach (var notification in _rpcClient.ReceiveNotificationsAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(notification.Method, SessionLoadBoundaryMethod, StringComparison.Ordinal))
                {
                    _replaySuppressed = false;
                    continue;
                }

                if (_replaySuppressed && IsReplayedHistoryUpdate(notification))
                {
                    continue;
                }

                await _sessionNotifications.Writer.WriteAsync(notification, cancellationToken).ConfigureAwait(false);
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
            _sessionNotifications.Writer.TryComplete(terminalException);
        }
    }

    private static bool IsReplayedHistoryUpdate(AcpNotification notification)
    {
        if (!string.Equals(notification.Method, "session/update", StringComparison.OrdinalIgnoreCase) ||
            notification.Parameters.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var update = notification.Parameters.TryGetProperty("update", out var updateElement) &&
                     updateElement.ValueKind == JsonValueKind.Object
            ? updateElement
            : notification.Parameters;
        var kind = TryGetString(update, "sessionUpdate") ?? TryGetString(update, "kind") ?? TryGetString(update, "type");
        return kind is not null && ReplayedHistoryUpdateKinds.Contains(kind);
    }

    private void TryEnqueuePromptCompletedNotification(string sessionId, JsonElement promptResult)
    {
        if (!ShouldEnqueuePromptCompletedNotification(promptResult))
        {
            return;
        }

        var notification = new AcpNotification(
            "session/update",
            JsonSerializer.SerializeToElement(new
            {
                sessionId,
                update = new
                {
                    sessionUpdate = "prompt_completed",
                    stopReason = TryGetString(promptResult, "stopReason") ?? TryGetString(promptResult, "status")
                },
                result = promptResult
            }));

        // Go through the RPC client's queue rather than straight to the session queue: the pump
        // forwards notifications asynchronously, so a direct write could overtake ones already received.
        _rpcClient.EnqueueNotification(notification);
    }

    private static bool ShouldEnqueuePromptCompletedNotification(JsonElement promptResult)
    {
        if (promptResult.ValueKind == JsonValueKind.Object &&
            ((promptResult.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True) ||
             (promptResult.TryGetProperty("subtype", out var subtype) &&
              subtype.ValueKind == JsonValueKind.String &&
              subtype.GetString()?.Contains("error", StringComparison.OrdinalIgnoreCase) == true) ||
             (promptResult.TryGetProperty("errors", out var errors) &&
              errors.ValueKind == JsonValueKind.Array &&
              errors.GetArrayLength() > 0) ||
             (promptResult.TryGetProperty("errors_info", out var errorsInfo) &&
              errorsInfo.ValueKind == JsonValueKind.Array &&
              errorsInfo.GetArrayLength() > 0)))
        {
            return false;
        }

        var stopReason = TryGetString(promptResult, "stopReason") ?? TryGetString(promptResult, "status");
        return string.Equals(stopReason, "end_turn", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(stopReason, "completed", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(stopReason, "success", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var propertyElement) &&
               propertyElement.ValueKind == JsonValueKind.String
            ? propertyElement.GetString()
            : null;
    }

    private static string ParseSessionId(JsonElement sessionResult)
    {
        if (sessionResult.ValueKind == JsonValueKind.Object)
        {
            return ParseSessionIdFromObject(sessionResult);
        }

        if (sessionResult.ValueKind == JsonValueKind.String)
        {
            return ParseSessionIdFromString(sessionResult.GetString());
        }

        throw new JsonException($"session/new returned unsupported result kind: {sessionResult.ValueKind}.");
    }

    private static string ParseSessionIdFromObject(JsonElement sessionResult)
    {
        if (!sessionResult.TryGetProperty("sessionId", out var sessionIdElement) ||
            sessionIdElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(sessionIdElement.GetString()))
        {
            throw new JsonException("session/new result did not include a valid sessionId.");
        }

        return sessionIdElement.GetString()!;
    }

    private static string ParseSessionIdFromString(string? rawSessionResult)
    {
        if (string.IsNullOrWhiteSpace(rawSessionResult))
        {
            throw new JsonException("session/new returned an empty string result.");
        }

        foreach (var payload in AcpTransportMessageParser.SplitIncomingPayloads(rawSessionResult))
        {
            var sanitizedPayload = AcpTransportMessageParser.SanitizeIncomingMessage(payload, out _);
            if (string.IsNullOrWhiteSpace(sanitizedPayload))
            {
                continue;
            }

            try
            {
                var parsed = JsonSerializer.Deserialize<JsonElement>(sanitizedPayload, SerializerOptions);
                if (parsed.ValueKind == JsonValueKind.Object)
                {
                    return ParseSessionIdFromObject(parsed);
                }
            }
            catch (JsonException)
            {
            }
        }

        throw new JsonException("session/new returned a string result that did not contain a valid JSON object.");
    }
}