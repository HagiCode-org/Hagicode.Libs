using System.Runtime.CompilerServices;
using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers;

namespace HagiCode.Libs.Providers.Grok;

/// <summary>
/// Implements Grok Build integration over ACP (<c>grok agent stdio</c>).
/// </summary>
/// <remarks>
/// A permission request is answered only by the caller's decision channel, and rejected otherwise. The
/// <c>_x.ai/ask_user_question</c> request is always answered, never with <c>-32601</c>: by the caller's handler when there is one,
/// otherwise as cancelled. A failed model call arrives as a JSON-RPC error on <c>session/prompt</c>, which becomes
/// <c>terminal.failed</c>. A start-up ping does not prove that the account can run a turn.
/// </remarks>
public class GrokProvider : ICliProvider<GrokOptions>
{
    private static readonly string[] DefaultExecutableCandidates = ["grok"];
    private static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(15);

    private readonly CliExecutableResolver _executableResolver;
    private readonly CliProcessManager _processManager;
    private readonly IRuntimeEnvironmentResolver? _runtimeEnvironmentResolver;

    /// <summary>
    /// Initializes a new instance of the <see cref="GrokProvider" /> class.
    /// </summary>
    /// <param name="executableResolver">The executable resolver.</param>
    /// <param name="processManager">The process manager.</param>
    /// <param name="runtimeEnvironmentResolver">The optional runtime environment resolver.</param>
    public GrokProvider(
        CliExecutableResolver executableResolver,
        CliProcessManager processManager,
        IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null)
    {
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
        _processManager = processManager ?? throw new ArgumentNullException(nameof(processManager));
        _runtimeEnvironmentResolver = runtimeEnvironmentResolver;
    }

    /// <inheritdoc />
    public string Name => "grok";

    /// <inheritdoc />
    public bool IsAvailable => _executableResolver.ResolveProviderExecutable("Grok", DefaultExecutableCandidates).IsFound;

    /// <inheritdoc />
    public async IAsyncEnumerable<CliMessage> ExecuteAsync(
        GrokOptions options,
        string prompt,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        var runtimeEnvironment = await ResolveRuntimeEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        var executablePath = ResolveExecutablePath(options, runtimeEnvironment)
            ?? throw new FileNotFoundException(
                "Unable to locate the Grok executable. Set GrokOptions.ExecutablePath or ensure 'grok' is on PATH.");

        var workingDirectory = ResolveWorkingDirectory(options.WorkingDirectory);
        var environmentVariables = BuildEnvironmentVariables(options, runtimeEnvironment);
        RegisterManagedPlugins(options, environmentVariables);
        var startContext = new ProcessStartContext
        {
            ExecutablePath = executablePath,
            Arguments = BuildCommandArguments(options),
            WorkingDirectory = workingDirectory,
            EnvironmentVariables = environmentVariables,
            Ownership = new CliProcessOwnershipRegistration { ProviderName = Name, SessionId = options.SessionId }
        };

        var run = new GrokRunState();
        await foreach (var message in ExecuteOneShotAsync(options, prompt, workingDirectory, startContext, run, cancellationToken).ConfigureAwait(false))
        {
            yield return message;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The ping starts the CLI and runs <c>initialize</c> only. An account that cannot run a turn still passes it, so a
    /// successful ping means "started", not "usable".
    /// </remarks>
    public async Task<CliProviderTestResult> PingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var runtimeEnvironment = await ResolveRuntimeEnvironmentAsync(cancellationToken).ConfigureAwait(false);
            var executablePath = _executableResolver.ResolveProviderExecutable("Grok", DefaultExecutableCandidates, runtimeEnvironment).ResolvedPath;
            if (executablePath is null)
            {
                return new CliProviderTestResult
                {
                    ProviderName = Name,
                    Success = false,
                    ErrorMessage = "Grok executable was not found. Install Grok Build locally or set GrokOptions.ExecutablePath."
                };
            }

            var startContext = new ProcessStartContext
            {
                ExecutablePath = executablePath,
                Arguments = ["agent", "stdio"],
                WorkingDirectory = Directory.GetCurrentDirectory(),
                EnvironmentVariables = runtimeEnvironment,
                Ownership = new CliProcessOwnershipRegistration { ProviderName = Name }
            };

            await using var sessionClient = CreateSessionClient(startContext, new GrokOptions(), new GrokRunState());
            using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startupCts.CancelAfter(DefaultStartupTimeout);

            await sessionClient.ConnectAsync(startupCts.Token).ConfigureAwait(false);
            var initializeResult = await sessionClient.InitializeAsync(startupCts.Token).ConfigureAwait(false);

            return new CliProviderTestResult
            {
                ProviderName = Name,
                Success = true,
                Version = $"{DescribeInitializeResult(initializeResult)} (account access not checked)"
            };
        }
        catch (Exception ex)
        {
            return new CliProviderTestResult
            {
                ProviderName = Name,
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await ValueTask.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Registers the managed plugin directories in the Grok home the process will use. It runs before the CLI starts, because a
    /// session reads the plugin list when it begins.
    /// </summary>
    private static void RegisterManagedPlugins(GrokOptions options, IReadOnlyDictionary<string, string?> environment)
    {
        if (options.ManagedPlugins is null)
        {
            return;
        }

        var result = GrokPluginPathRegistry.Register(GrokPluginPathRegistry.ResolveConfigPath(environment), options.ManagedPlugins);
        options.ManagedPluginsReport?.Invoke(result);
    }

    internal virtual IReadOnlyList<string> BuildCommandArguments(GrokOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var arguments = new List<string> { "agent" };
        if (!string.IsNullOrWhiteSpace(options.PluginDirectory))
        {
            arguments.Add("--plugin-dir");
            arguments.Add(Path.GetFullPath(options.PluginDirectory));
        }

        foreach (var argument in options.ExtraArguments)
        {
            var normalizedArgument = ArgumentValueNormalizer.NormalizeOptionalValue(argument);
            if (normalizedArgument is null ||
                string.Equals(normalizedArgument, "agent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalizedArgument, "stdio", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            arguments.Add(normalizedArgument);
        }

        arguments.Add("stdio");
        return arguments;
    }

    internal virtual IReadOnlyDictionary<string, string?> BuildEnvironmentVariables(
        GrokOptions options,
        IReadOnlyDictionary<string, string?> runtimeEnvironment)
    {
        var environment = new Dictionary<string, string?>(runtimeEnvironment, StringComparer.Ordinal);
        foreach (var entry in options.EnvironmentVariables)
        {
            environment[entry.Key] = entry.Value;
        }

        return environment;
    }

    /// <summary>
    /// Creates the ACP session client used for a single execution. The permission and question channels are wired here.
    /// </summary>
    /// <param name="startContext">The subprocess start context.</param>
    /// <param name="options">The execution options that supply the permission and question channels.</param>
    /// <param name="run">The state shared by the permission handler and the terminal mapping.</param>
    /// <returns>The ACP session client.</returns>
    internal virtual IAcpSessionClient CreateSessionClient(ProcessStartContext startContext, GrokOptions options, GrokRunState run)
    {
        return new AcpSessionClient(
            CreateAcpTransport(startContext),
            agentNameHint: Name,
            permissionRequestHandler: BuildPermissionHandler(options, run),
            preferOneTimePermission: false,
            advertiseFileSystem: false,
            // Grok replays the stored conversation as session/update notifications during session/load. That replay is
            // history, not output of the resumed turn, so the client drops it.
            suppressSessionLoadReplay: true,
            extensionRequestHandler: (method, parameters, cancellationToken) =>
                HandleExtensionRequestAsync(method, parameters, options.AskUserQuestionHandler, cancellationToken));
    }

    /// <summary>
    /// Creates the raw ACP transport used by the session client.
    /// </summary>
    /// <param name="startContext">The subprocess start context.</param>
    /// <returns>The ACP transport.</returns>
    protected virtual IAcpTransport CreateAcpTransport(ProcessStartContext startContext)
    {
        return new SubprocessAcpTransport(_processManager, startContext);
    }

    private async IAsyncEnumerable<CliMessage> ExecuteOneShotAsync(
        GrokOptions options,
        string prompt,
        string workingDirectory,
        ProcessStartContext startContext,
        GrokRunState run,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var sessionClient = CreateSessionClient(startContext, options, run);
        using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startupCts.CancelAfter(options.StartupTimeout ?? DefaultStartupTimeout);

        await sessionClient.ConnectAsync(startupCts.Token).ConfigureAwait(false);
        var initializeResult = await sessionClient.InitializeAsync(startupCts.Token).ConfigureAwait(false);
        var inlineImages = ToInlineImages(options.ImageAttachments, initializeResult);
        if (!string.IsNullOrWhiteSpace(options.SessionId) && !SupportsLoadSession(initializeResult))
        {
            // Resume is session/load. Without the capability, the request is refused instead of sent.
            throw new NotSupportedException("Grok did not advertise agentCapabilities.loadSession, so this session cannot be resumed. Start a new session instead.");
        }

        var sessionHandle = await sessionClient.StartSessionAsync(
            workingDirectory,
            options.SessionId,
            options.Model,
            startupCts.Token).ConfigureAwait(false);

        yield return GrokAcpMessageMapper.CreateSessionLifecycleMessage(sessionHandle);

        using var receiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var promptRun = new GrokPromptRun(
            sessionClient,
            sessionHandle.SessionId,
            receiveCancellation,
            options.Steering,
            ReadInlineImageCapability(initializeResult));
        var userCancelled = false;

        promptRun.AttachSteering();
        try
        {
            // The prompt result is read by StreamPromptMessagesAsync once the notification stream has ended.
            _ = promptRun.StartFirstPrompt(prompt, inlineImages, cancellationToken);

            await using var messages = StreamPromptMessagesAsync(
                    sessionClient,
                    sessionHandle.SessionId,
                    promptRun,
                    run,
                    receiveCancellation.Token,
                    cancellationToken)
                .GetAsyncEnumerator(cancellationToken);

            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await messages.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    userCancelled = true;
                    break;
                }

                if (!hasNext)
                {
                    break;
                }

                yield return messages.Current;
            }
        }
        finally
        {
            // Stops steers from starting after the run has ended, and reports any steer still pending as not consumed.
            promptRun.Close();
        }

        if (userCancelled)
        {
            // A real user cancel: tell Grok to stop, then report the turn as cancelled.
            await TryCancelSessionAsync(sessionClient, sessionHandle.SessionId).ConfigureAwait(false);
            yield return GrokAcpMessageMapper.CreateCancelledMessage(sessionHandle.SessionId, GrokAcpMessageMapper.UserCancelledReason);
        }
    }

    private static async IAsyncEnumerable<CliMessage> StreamPromptMessagesAsync(
        IAcpSessionClient sessionClient,
        string sessionId,
        GrokPromptRun promptRun,
        GrokRunState run,
        CancellationToken receiveToken,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var updateEnumerator = sessionClient.ReceiveNotificationsAsync(receiveToken)
            .GetAsyncEnumerator(receiveToken);

        Exception? streamFailure = null;
        while (true)
        {
            AcpNotification? notification = null;
            try
            {
                if (!await updateEnumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }

                notification = updateEnumerator.Current;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && receiveToken.IsCancellationRequested)
            {
                // The receive loop stops when no prompt is outstanding. That is the normal end of the stream.
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                streamFailure = new InvalidOperationException($"Grok stream ended unexpectedly: {ex.Message}", ex);
                break;
            }

            if (streamFailure is not null || notification is null)
            {
                break;
            }

            // The end-of-prompt marker is the stream's own boundary. It is not a message, and it can end the stream.
            if (GrokPromptRun.IsCompletionMarker(notification))
            {
                if (promptRun.OnCompletionMarker())
                {
                    break;
                }

                continue;
            }

            foreach (var message in GrokAcpMessageMapper.NormalizeNotification(notification))
            {
                if (string.Equals(message.Type, "assistant", StringComparison.Ordinal))
                {
                    run.AssistantTextStreamed = true;
                }

                yield return message;
            }
        }

        if (streamFailure is not null)
        {
            yield return GrokAcpMessageMapper.CreateTerminalFailureMessage(sessionId, streamFailure);
            yield break;
        }

        // The result of the last prompt started. A steered first prompt that was cancelled is not the run's result.
        var latestPrompt = promptRun.LatestPrompt;
        JsonElement promptResult = default;
        Exception? promptFailure = null;
        try
        {
            if (latestPrompt is not null)
            {
                promptResult = await latestPrompt.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            promptFailure = ex;
        }

        if (promptFailure is AcpRpcException rpcFailure)
        {
            yield return GrokAcpMessageMapper.CreateRpcFailureMessage(sessionId, rpcFailure);
            yield break;
        }

        if (promptFailure is not null)
        {
            yield return GrokAcpMessageMapper.CreateTerminalFailureMessage(sessionId, promptFailure);
            yield break;
        }

        // When no text chunk was streamed, the prompt result's own text is the answer, as with the other ACP providers.
        if (!run.AssistantTextStreamed &&
            GrokAcpMessageMapper.TryGetPromptOutputText(promptResult) is { Length: > 0 } fallbackText)
        {
            yield return GrokAcpMessageMapper.CreateFallbackAssistantMessage(sessionId, fallbackText);
        }

        yield return GrokAcpMessageMapper.CreateTerminalMessage(sessionId, promptResult, run.PermissionRejected);
    }

    private static async Task TryCancelSessionAsync(IAcpSessionClient sessionClient, string sessionId)
    {
        try
        {
            await sessionClient.CancelSessionAsync(sessionId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The turn is reported as cancelled either way. A failed notification must not hide the cancel.
        }
    }

    private static IReadOnlyList<AcpImageBlock> ToInlineImages(IReadOnlyList<GrokImageAttachment> attachments, JsonElement initializeResult)
    {
        if (attachments.Count == 0)
        {
            return [];
        }

        if (!ReadInlineImageCapability(initializeResult))
        {
            throw new NotSupportedException(
                "Grok did not advertise image prompts (promptCapabilities.image), so the attached images cannot be sent.");
        }

        return attachments
            .Select(attachment => new AcpImageBlock(attachment.MediaType, Convert.ToBase64String(attachment.Bytes)))
            .ToArray();
    }

    private static bool ReadInlineImageCapability(JsonElement initializeResult)
    {
        if (initializeResult.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (initializeResult.TryGetProperty("agentCapabilities", out var agentCapabilities) &&
            agentCapabilities.ValueKind == JsonValueKind.Object &&
            ReadPromptImage(agentCapabilities) is { } nested)
        {
            return nested;
        }

        return ReadPromptImage(initializeResult) ?? false;
    }

    private static bool SupportsLoadSession(JsonElement initializeResult)
    {
        return initializeResult.ValueKind == JsonValueKind.Object &&
            initializeResult.TryGetProperty("agentCapabilities", out var capabilities) &&
            capabilities.ValueKind == JsonValueKind.Object &&
            capabilities.TryGetProperty("loadSession", out var loadSession) &&
            loadSession.ValueKind == JsonValueKind.True;
    }

    private static bool? ReadPromptImage(JsonElement element)
    {
        if (element.TryGetProperty("promptCapabilities", out var promptCapabilities) &&
            promptCapabilities.ValueKind == JsonValueKind.Object &&
            promptCapabilities.TryGetProperty("image", out var image) &&
            image.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return image.GetBoolean();
        }

        return null;
    }

    internal static AcpPermissionRequestHandler BuildPermissionHandler(GrokOptions options, GrokRunState run)
    {
        return async (request, cancellationToken) =>
        {
            var decision = options.PermissionDecisionHandler is null
                ? null
                : await options.PermissionDecisionHandler(request, cancellationToken).ConfigureAwait(false);

            if (decision is { IsCancelled: false, SelectedOptionId: { } selectedOptionId })
            {
                var chosen = request.Options.FirstOrDefault(option => string.Equals(option.OptionId, selectedOptionId, StringComparison.Ordinal));
                if (chosen is not null && IsRejectKind(chosen.Kind))
                {
                    run.PermissionRejected = true;
                }

                return decision;
            }

            // No decision channel, or the user chose nothing: reject. Grok never gets an automatic allow.
            run.PermissionRejected = true;
            var rejectOption = request.Options.FirstOrDefault(option => IsRejectKind(option.Kind));
            return rejectOption is null
                ? AcpPermissionDecision.Cancelled
                : AcpPermissionDecision.Select(rejectOption.OptionId);
        };
    }

    internal static async Task<JsonElement?> HandleExtensionRequestAsync(
        string method,
        JsonElement parameters,
        Func<GrokUserQuestionRequest, CancellationToken, Task<GrokUserQuestionResponse?>>? askHandler,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(method, GrokUserQuestionRequest.MethodName, StringComparison.Ordinal))
        {
            // Unknown agent requests keep the existing behavior: the client answers them with -32601.
            return null;
        }

        // The question is always answered. Without a usable request or a handler, it is declined so the turn does not hang.
        if (askHandler is null || !GrokUserQuestionRequest.TryParse(parameters, out var request) || request is null)
        {
            return CreateCancelledAnswer();
        }

        GrokUserQuestionResponse? response;
        try
        {
            response = await askHandler(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failing handler declines the question. It must not take the whole turn down.
            response = null;
        }

        return response is null ? CreateCancelledAnswer() : CreateAcceptedAnswer(request, response);
    }

    private static JsonElement CreateCancelledAnswer()
    {
        return JsonSerializer.SerializeToElement(new { outcome = "cancelled" });
    }

    private static JsonElement CreateAcceptedAnswer(GrokUserQuestionRequest request, GrokUserQuestionResponse response)
    {
        var answers = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var question in request.Questions)
        {
            if (!response.Answers.TryGetValue(question.Question, out var labels) || labels.Count == 0)
            {
                continue;
            }

            // A multi-select question takes an array of labels. A single-select question takes one label.
            answers[question.Question] = question.MultiSelect ? labels.ToArray() : labels[0];
        }

        return JsonSerializer.SerializeToElement(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["outcome"] = "accepted",
            ["answers"] = answers
        });
    }

    private static bool IsRejectKind(string kind)
    {
        return kind.StartsWith("reject", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IReadOnlyDictionary<string, string?>> ResolveRuntimeEnvironmentAsync(CancellationToken cancellationToken)
    {
        if (_runtimeEnvironmentResolver is null)
        {
            return new Dictionary<string, string?>();
        }

        return await _runtimeEnvironmentResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
    }

    private string? ResolveExecutablePath(GrokOptions options, IReadOnlyDictionary<string, string?> runtimeEnvironment)
    {
        if (!string.IsNullOrWhiteSpace(options.ExecutablePath))
        {
            return _executableResolver.ResolveExecutablePath(options.ExecutablePath, runtimeEnvironment);
        }

        return _executableResolver.ResolveProviderExecutable("Grok", DefaultExecutableCandidates, runtimeEnvironment).ResolvedPath;
    }

    private static string ResolveWorkingDirectory(string? workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Path.GetFullPath(workingDirectory);
        }

        return Directory.GetCurrentDirectory();
    }

    private static string DescribeInitializeResult(JsonElement initializeResult)
    {
        if (initializeResult.ValueKind == JsonValueKind.Object)
        {
            if (initializeResult.TryGetProperty("agentInfo", out var agentInfo) &&
                agentInfo.ValueKind == JsonValueKind.Object)
            {
                var name = TryGetString(agentInfo, "name");
                var version = TryGetString(agentInfo, "version");
                if (!string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(version))
                {
                    return string.Join(" ", new[] { name, version }.Where(static value => !string.IsNullOrWhiteSpace(value)));
                }
            }

            if (initializeResult.TryGetProperty("protocolVersion", out var protocolVersion))
            {
                return $"ACP protocol {protocolVersion}";
            }
        }

        return "ACP initialize succeeded";
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var propertyElement) &&
               propertyElement.ValueKind == JsonValueKind.String
            ? propertyElement.GetString()
            : null;
    }
}
