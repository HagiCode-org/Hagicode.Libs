using System.Runtime.CompilerServices;
using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Qwen;

/// <summary>
/// Runs Qwen Code executions over <c>qwen --acp</c>: one child process per execution, JSON-RPC over stdio. Questions arrive as
/// <c>elicitation/create</c> forms and steers are pulled by the agent through <c>craft/drainMidTurnQueue</c>.
/// </summary>
public class QwenProvider : ICliProvider<QwenOptions>
{
    private const string ProviderName = "qwen";
    private const string DrainMethod = "craft/drainMidTurnQueue";
    private const string CancelledStopReason = "cancelled";

    private static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CancelGracePeriod = TimeSpan.FromSeconds(10);

    private readonly CliExecutableResolver _executableResolver;
    private readonly CliProcessManager _processManager;
    private readonly IRuntimeEnvironmentResolver? _runtimeEnvironmentResolver;

    /// <summary>Initializes a new instance of the <see cref="QwenProvider"/> class.</summary>
    public QwenProvider(
        CliExecutableResolver executableResolver,
        CliProcessManager processManager,
        IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null)
    {
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
        _processManager = processManager ?? throw new ArgumentNullException(nameof(processManager));
        _runtimeEnvironmentResolver = runtimeEnvironmentResolver;
    }

    /// <inheritdoc />
    public string Name => ProviderName;

    /// <inheritdoc />
    public bool IsAvailable => _executableResolver.ResolveProviderExecutable("Qwen", ["qwen"]).IsFound;

    /// <inheritdoc />
    public async IAsyncEnumerable<CliMessage> ExecuteAsync(
        QwenOptions options,
        string prompt,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        var workingDirectory = ResolveWorkingDirectory(options);
        var startContext = await CreateStartContextAsync(options, workingDirectory, cancellationToken).ConfigureAwait(false);
        await using var client = CreateSessionClient(startContext, options);
        var initialize = await InitializeAsync(client, options, cancellationToken).ConfigureAwait(false);
        if (options.Images.Count > 0 && !AcceptsImages(initialize))
        {
            throw new InvalidOperationException(
                "Qwen Code did not advertise image prompts (promptCapabilities.image), so the attached images cannot be sent.");
        }

        var (sessionId, resumeMode, session) = await OpenSessionAsync(client, options, workingDirectory, cancellationToken).ConfigureAwait(false);
        // The model comes first: the reasoning levels on offer are those of the session's model.
        await ApplyModelAsync(client, sessionId, session, options, cancellationToken).ConfigureAwait(false);
        await ApplyReasoningEffortAsync(client, sessionId, options, cancellationToken).ConfigureAwait(false);

        yield return QwenAcpMessageMapper.CreateSessionLifecycleMessage(
            sessionId,
            resumeMode,
            ArgumentValueNormalizer.NormalizeOptionalValue(options.SessionId));

        var mapper = new QwenAcpMessageMapper(sessionId);
        var completed = false;
        var stopReason = "end_turn";
        using var pumpSource = new CancellationTokenSource();
        options.Steering?.Start();
        var promptTask = client.SendPromptWithCompletionMarkerAsync(sessionId, prompt, options.Images, pumpSource.Token);
        _ = promptTask.ContinueWith(
            static (task, state) =>
            {
                if (!task.IsCompletedSuccessfully)
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The run already ended.
                    }
                }
            },
            pumpSource,
            TaskScheduler.Default);

        // A caller cancellation interrupts the turn; the agent then answers the prompt with 'cancelled' within the grace period.
        using var cancelRegistration = cancellationToken.Register(() =>
        {
            _ = TrySendCancelAsync(client, sessionId);
            try
            {
                pumpSource.CancelAfter(CancelGracePeriod);
            }
            catch (ObjectDisposedException)
            {
                // The run already ended.
            }
        });

        try
        {
            await using var notifications = client.ReceiveNotificationsAsync(pumpSource.Token).GetAsyncEnumerator(CancellationToken.None);
            while (!completed)
            {
                try
                {
                    if (!await notifications.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }
                }
                catch (OperationCanceledException) when (pumpSource.IsCancellationRequested)
                {
                    break;
                }

                var notification = notifications.Current;
                var parameters = notification.Parameters;
                if (notification.Method == "elicitation/create")
                {
                    if (options.UserInputHandler is not null &&
                        parameters.TryGetProperty("parameters", out var form) &&
                        QwenUserInputRequest.TryCreate(
                            AcpElicitationRequest.FromParameters(form, QwenAcpMessageMapper.ReadString(parameters, "requestId") ?? string.Empty),
                            out var question))
                    {
                        yield return question.ToCliMessage();
                    }

                    continue;
                }

                if (notification.Method != "session/update" ||
                    !parameters.TryGetProperty("update", out var update) ||
                    QwenAcpMessageMapper.ReadString(parameters, "sessionId") is { } updateSessionId && updateSessionId != sessionId)
                {
                    continue;
                }

                if (QwenAcpMessageMapper.ReadString(update, "sessionUpdate") == "prompt_completed")
                {
                    completed = true;
                    stopReason = QwenAcpMessageMapper.ReadString(update, "stopReason") ?? stopReason;
                }
                else if (mapper.Map(update) is { } message)
                {
                    yield return message;
                }
            }

            if (cancellationToken.IsCancellationRequested && !completed)
            {
                yield return mapper.CreateTerminalMessage(CancelledStopReason);
                yield break;
            }

            // Surfaces the failure of the prompt request, for example an exited process or a model endpoint error.
            await promptTask.ConfigureAwait(false);
            if (!completed)
            {
                throw new InvalidOperationException("Qwen Code ended the session stream before the prompt completed.");
            }

            if (stopReason == "end_turn" && string.IsNullOrWhiteSpace(mapper.AssistantText))
            {
                throw new InvalidOperationException("Qwen Code finished the prompt without any assistant text.");
            }

            if (stopReason is not ("end_turn" or CancelledStopReason))
            {
                throw new InvalidOperationException($"Qwen Code stopped the prompt with stop reason '{stopReason}'.");
            }

            yield return mapper.CreateTerminalMessage(stopReason);
        }
        finally
        {
            if (!completed && !cancellationToken.IsCancellationRequested)
            {
                await TrySendCancelAsync(client, sessionId).ConfigureAwait(false);
            }

            options.Steering?.End();
            pumpSource.Cancel();
            try
            {
                await promptTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Already reported above, or the run was abandoned.
            }
        }
    }

    /// <inheritdoc />
    public async Task<CliProviderTestResult> PingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var options = new QwenOptions();
            var startContext = await CreateStartContextAsync(options, ResolveWorkingDirectory(options), cancellationToken).ConfigureAwait(false);
            await using var client = CreateSessionClient(startContext, options);
            var initialize = await InitializeAsync(client, options, cancellationToken).ConfigureAwait(false);
            return new CliProviderTestResult
            {
                ProviderName = Name,
                Success = true,
                Version = initialize.TryGetProperty("agentInfo", out var info) ? QwenAcpMessageMapper.ReadString(info, "version") : null,
            };
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new CliProviderTestResult { ProviderName = Name, Success = false, ErrorMessage = exception.Message };
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Creates the ACP client of one execution.</summary>
    protected virtual IAcpSessionClient CreateSessionClient(ProcessStartContext startContext, QwenOptions options)
    {
        return new AcpSessionClient(
            CreateAcpTransport(startContext),
            ProviderName,
            options.PermissionHandler,
            preferOneTimePermission: true,
            advertiseFileSystem: false,
            offerElicitationForm: true,
            elicitationRequestHandler: (request, token) => AnswerQuestionAsync(options, request, token),
            extensionRequestHandler: (method, parameters, _) => Task.FromResult(AnswerExtensionRequest(options, method, parameters)));
    }

    /// <summary>Creates the raw transport that runs the <c>qwen --acp</c> child process.</summary>
    protected virtual IAcpTransport CreateAcpTransport(ProcessStartContext startContext)
    {
        return new SubprocessAcpTransport(_processManager, startContext);
    }

    private static bool AcceptsImages(JsonElement initialize) =>
        initialize.TryGetProperty("agentCapabilities", out var agent) && agent.ValueKind == JsonValueKind.Object &&
        agent.TryGetProperty("promptCapabilities", out var prompt) && prompt.ValueKind == JsonValueKind.Object &&
        prompt.TryGetProperty("image", out var image) && image.ValueKind == JsonValueKind.True;

    private static JsonElement? AnswerExtensionRequest(QwenOptions options, string method, JsonElement parameters)
    {
        // An error answer would make the agent stop asking for the rest of the session, so an empty queue is answered too.
        if (method != DrainMethod)
        {
            return null;
        }

        if (parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("waitForUserInput", out var wait) &&
            wait.ValueKind == JsonValueKind.True)
        {
            return JsonSerializer.SerializeToElement(new { available = options.Steering?.HasPending == true });
        }

        // No 'items' property: the agent prefers it over 'messages', even when it is empty.
        return JsonSerializer.SerializeToElement(new { messages = options.Steering?.Drain() ?? [] });
    }

    private static async Task<AcpElicitationDecision?> AnswerQuestionAsync(
        QwenOptions options,
        AcpElicitationRequest elicitation,
        CancellationToken cancellationToken)
    {
        if (options.UserInputHandler is not { } handler || !QwenUserInputRequest.TryCreate(elicitation, out var question))
        {
            return AcpElicitationDecision.Declined;
        }

        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (options.QuestionTimeout != Timeout.InfiniteTimeSpan)
        {
            source.CancelAfter(options.QuestionTimeout);
        }

        try
        {
            var response = await handler(question, source.Token).ConfigureAwait(false);
            return response is null ? AcpElicitationDecision.Declined : AcpElicitationDecision.Accept(question.CreateContent(response));
        }
        catch (Exception)
        {
            // A timed-out, failed or cancelled question is declined, so the agent is never left waiting.
            return AcpElicitationDecision.Declined;
        }
    }

    private static string ResolveWorkingDirectory(QwenOptions options)
    {
        return ArgumentValueNormalizer.NormalizeOptionalValue(options.WorkingDirectory) ?? Directory.GetCurrentDirectory();
    }

    private async Task<ProcessStartContext> CreateStartContextAsync(
        QwenOptions options,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<string, string?> runtimeEnvironment = _runtimeEnvironmentResolver is null
            ? new Dictionary<string, string?>()
            : await _runtimeEnvironmentResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);

        var explicitPath = ArgumentValueNormalizer.NormalizeOptionalValue(options.ExecutablePath);
        var executablePath = explicitPath is not null
            ? _executableResolver.ResolveExecutablePath(explicitPath, runtimeEnvironment) ?? explicitPath
            : _executableResolver.ResolveProviderExecutable("Qwen", ["qwen"], runtimeEnvironment).ResolvedPath
              ?? throw new FileNotFoundException(
                  "Unable to locate the Qwen Code executable. Install '@qwen-code/qwen-code' or set QwenOptions.ExecutablePath.");

        var arguments = new List<string> { "--acp" };
        if (ArgumentValueNormalizer.NormalizeOptionalValue(options.Model) is { } model)
        {
            arguments.AddRange(["--model", model]);
        }

        if (ArgumentValueNormalizer.NormalizeOptionalValue(options.ApprovalMode) is { } approvalMode)
        {
            arguments.AddRange(["--approval-mode", approvalMode]);
        }

        arguments.AddRange(options.ExtraArguments);

        var environment = new Dictionary<string, string?>(
            RunEnvironment.Merge(options.RunEnvironmentVariables, runtimeEnvironment, null),
            StringComparer.Ordinal);
        foreach (var (key, value) in options.EnvironmentVariables)
        {
            environment[key] = value;
        }

        return new ProcessStartContext
        {
            ExecutablePath = executablePath,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            EnvironmentVariables = environment,
            Ownership = new CliProcessOwnershipRegistration
            {
                ProviderName = ProviderName,
                SessionId = options.SessionId,
            },
        };
    }

    private static async Task<JsonElement> InitializeAsync(
        IAcpSessionClient client,
        QwenOptions options,
        CancellationToken cancellationToken)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(options.StartupTimeout ?? DefaultStartupTimeout);
        try
        {
            await client.ConnectAsync(source.Token).ConfigureAwait(false);
            return await client.InitializeAsync(source.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Qwen Code did not answer the ACP handshake in time.");
        }
    }

    private static async Task<(string SessionId, string ResumeMode, JsonElement Session)> OpenSessionAsync(
        IAcpSessionClient client,
        QwenOptions options,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(options.StartupTimeout ?? DefaultStartupTimeout);
        var resumeMode = "started";
        try
        {
            if (ArgumentValueNormalizer.NormalizeOptionalValue(options.SessionId) is { } requested)
            {
                try
                {
                    // session/resume restores the context without replaying the history.
                    var resumed = await client.SendRequestAsync(
                        "session/resume",
                        new { sessionId = requested, cwd = workingDirectory, mcpServers = Array.Empty<object>() },
                        source.Token).ConfigureAwait(false);
                    return (requested, "resumed", resumed);
                }
                catch (InvalidOperationException)
                {
                    resumeMode = "restarted";
                }
            }

            var created = await client.SendRequestAsync(
                "session/new",
                new { cwd = workingDirectory, mcpServers = Array.Empty<object>() },
                source.Token).ConfigureAwait(false);
            var sessionId = QwenAcpMessageMapper.ReadString(created, "sessionId")
                            ?? throw new InvalidOperationException("Qwen Code did not return a session identifier.");
            return (sessionId, resumeMode, created);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Qwen Code did not create the session in time.");
        }
    }

    /// <summary>
    /// Puts the session on <see cref="QwenOptions.Model" />. <c>--model</c> alone is not enough: a resumed session keeps the model it was
    /// created with. A name that no <c>modelProviders</c> entry registers becomes a <c>$runtime|</c> model, which Qwen Code sends to the
    /// endpoint of its environment; <see cref="QwenOptions.RequireRegisteredModel" /> fails the run instead.
    /// </summary>
    private static async Task ApplyModelAsync(
        IAcpSessionClient client,
        string sessionId,
        JsonElement session,
        QwenOptions options,
        CancellationToken cancellationToken)
    {
        if (ArgumentValueNormalizer.NormalizeOptionalValue(options.Model) is not { } model)
        {
            return;
        }

        // A value of the model option is '<model id>(<auth type>)'; the id of an unregistered model starts with '$runtime|'.
        var prefix = model + "(";
        string? current = null;
        string? registered = null;
        if (session.ValueKind == JsonValueKind.Object &&
            session.TryGetProperty("configOptions", out var configOptions) && configOptions.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in configOptions.EnumerateArray())
            {
                if (QwenAcpMessageMapper.ReadString(option, "id") != "model" ||
                    !option.TryGetProperty("options", out var values) || values.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                current = QwenAcpMessageMapper.ReadString(option, "currentValue");
                registered = values.EnumerateArray()
                    .Select(static value => QwenAcpMessageMapper.ReadString(value, "value"))
                    .FirstOrDefault(value => value?.StartsWith(prefix, StringComparison.Ordinal) == true);
            }
        }

        if (registered is null)
        {
            if (options.RequireRegisteredModel)
            {
                throw new InvalidOperationException(
                    $"Qwen Code has no model '{model}' in modelProviders. Connect Qwen Code in Magpie or pick another model.");
            }

            return;
        }

        if (current?.StartsWith(prefix, StringComparison.Ordinal) != true)
        {
            await client.SetConfigOptionAsync(sessionId, "model", registered, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ApplyReasoningEffortAsync(
        IAcpSessionClient client,
        string sessionId,
        QwenOptions options,
        CancellationToken cancellationToken)
    {
        if (ArgumentValueNormalizer.NormalizeOptionalValue(options.ReasoningEffort) is not { } effort)
        {
            return;
        }

        try
        {
            await client.SetConfigOptionAsync(sessionId, "reasoning_effort", effort, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Qwen Code rejected the reasoning level '{effort}': {ex.Message}", ex);
        }
    }

    private static async Task TrySendCancelAsync(IAcpSessionClient client, string sessionId)
    {
        try
        {
            await client.CancelSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best effort: a process that already exited has nothing left to interrupt.
        }
    }
}
