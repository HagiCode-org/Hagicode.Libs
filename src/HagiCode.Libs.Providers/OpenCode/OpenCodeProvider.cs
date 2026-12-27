using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HagiCode.Libs.Providers.OpenCode;

/// <summary>
/// Runs OpenCode executions over <c>opencode acp</c>: one child process per execution, JSON-RPC over stdio, the session protocol
/// of the Agent Client Protocol, and the OpenCode extensions (<c>_session/steering</c>, the question form through
/// <c>elicitation/create</c>).
/// </summary>
public class OpenCodeProvider : ICliProvider<OpenCodeOptions>
{
    private const string ProviderName = "opencode";
    private const string SessionNewMethod = "session/new";
    private const string SessionResumeMethod = "session/resume";
    private const string SessionPromptMethod = "session/prompt";
    private const string SessionUpdateMethod = "session/update";
    private const string ElicitationMethod = "elicitation/create";
    private const string PromptCompletedKind = "prompt_completed";
    private const string ConfigOptionUpdateKind = "config_option_update";
    private const string AgentMessageChunkKind = "agent_message_chunk";
    private const string EndTurnStopReason = "end_turn";
    private const string ResumeModeStarted = "started";
    private const string ResumeModeResumed = "resumed";
    private const string ResumeModeRestarted = "restarted";

    private static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CancelGracePeriod = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProbeModelWait = TimeSpan.FromSeconds(2);

    private readonly CliExecutableResolver _executableResolver;
    private readonly CliProcessManager _processManager;
    private readonly IRuntimeEnvironmentResolver? _runtimeEnvironmentResolver;
    private readonly OpenCodeProcessLauncher _launcher;
    private readonly ILogger<OpenCodeProvider> _logger;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenCodeProvider" /> class.
    /// </summary>
    public OpenCodeProvider(
        CliExecutableResolver executableResolver,
        CliProcessManager processManager,
        IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null,
        ILogger<OpenCodeProvider>? logger = null)
    {
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
        _processManager = processManager ?? throw new ArgumentNullException(nameof(processManager));
        _runtimeEnvironmentResolver = runtimeEnvironmentResolver;
        _launcher = new OpenCodeProcessLauncher(_executableResolver);
        _logger = logger ?? NullLogger<OpenCodeProvider>.Instance;
    }

    /// <inheritdoc />
    public string Name => ProviderName;

    /// <inheritdoc />
    public bool IsAvailable => _executableResolver.ResolveProviderExecutable("OpenCode", ["opencode"]).IsFound;

    /// <inheritdoc />
    public async IAsyncEnumerable<CliMessage> ExecuteAsync(
        OpenCodeOptions options,
        string prompt,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ValidateOptions(options);

        var runtimeEnvironment = await ResolveRuntimeEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        var executablePath = _launcher.ResolveExecutablePath(options, runtimeEnvironment)
            ?? throw new FileNotFoundException(
                "Unable to locate the OpenCode executable. Set OpenCodeOptions.ExecutablePath, or install 'opencode' and make it available on PATH.");
        var workingDirectory = ResolveWorkingDirectory(options);
        var startContext = _launcher.CreateStartContext(options, executablePath, runtimeEnvironment, workingDirectory);

        // One process serves this execution only; it is closed when the enumerator is disposed or the turn ends.
        await using var client = CreateSessionClient(startContext, options);
        var handshake = await HandshakeAsync(client, options, workingDirectory, cancellationToken).ConfigureAwait(false);

        yield return OpenCodeAcpMessageMapper.CreateSessionLifecycleMessage(
            handshake.Session.SessionId,
            handshake.Session.ResumeMode,
            handshake.Session.RequestedSessionId,
            handshake.ImagesSupported);

        await foreach (var message in RunTurnAsync(client, handshake.Session.SessionId, options, prompt, handshake.ImagesSupported, cancellationToken).ConfigureAwait(false))
        {
            yield return message;
        }
    }

    /// <inheritdoc />
    public async Task<CliProviderTestResult> PingAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var probe = await ProbeAsync(new OpenCodeOptions(), cancellationToken).ConfigureAwait(false);
        return new CliProviderTestResult
        {
            ProviderName = Name,
            Success = probe.Success,
            Version = probe.AgentVersion,
            ErrorMessage = probe.ErrorMessage,
        };
    }

    /// <summary>
    /// Runs a short-lived <c>opencode acp</c> process: handshake, a new session and at most a short wait for the model options. No prompt
    /// is sent. Failures are returned, not thrown, with the stage that failed.
    /// </summary>
    /// <param name="options">The probe options. Only the executable, working directory and environment are used; null uses the defaults.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    public async Task<OpenCodeProbeResult> ProbeAsync(OpenCodeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        options ??= new OpenCodeOptions();

        try
        {
            var runtimeEnvironment = await ResolveRuntimeEnvironmentAsync(cancellationToken).ConfigureAwait(false);
            var executablePath = _launcher.ResolveExecutablePath(options, runtimeEnvironment);
            if (executablePath is null)
            {
                return FailedProbe("locate", "Unable to locate the OpenCode executable. Install 'opencode' or set OpenCodeOptions.ExecutablePath.");
            }

            var workingDirectory = ResolveWorkingDirectory(options);
            var startContext = _launcher.CreateStartContext(options, executablePath, runtimeEnvironment, workingDirectory);
            await using var client = CreateSessionClient(startContext, options);
            var handshake = await HandshakeAsync(client, options, workingDirectory, cancellationToken).ConfigureAwait(false);

            var models = ReadModelOptionsInResponse(handshake.Session.Response);
            var defaultModel = ReadDefaultModelInResponse(handshake.Session.Response);
            using (var waitSource = CreateTimeoutSource(cancellationToken, ProbeModelWait))
            {
                try
                {
                    await foreach (var notification in client.ReceiveNotificationsAsync(waitSource.Token).ConfigureAwait(false))
                    {
                        if (!IsConfigOptionUpdate(notification, handshake.Session.SessionId, out var configOptions))
                        {
                            continue;
                        }

                        models = ReadModelOptions(configOptions);
                        defaultModel = ReadDefaultModel(configOptions) ?? defaultModel;
                        break;
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The bounded wait passed: the model options of the session creation are used.
                }
            }

            var agentInfo = ReadAgentInfo(handshake.Initialize);
            return new OpenCodeProbeResult
            {
                Success = true,
                AgentName = agentInfo.Name,
                AgentVersion = agentInfo.Version,
                AuthenticationMethod = ReadFirstAuthenticationMethod(handshake.Initialize),
                ImagesSupported = handshake.ImagesSupported,
                SessionId = handshake.Session.SessionId,
                Models = models,
                DefaultModel = defaultModel,
            };
        }
        catch (OpenCodeExecutionException exception)
        {
            return FailedProbe(exception.Stage, exception.Message);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return FailedProbe("probe", exception.Message);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Creates the ACP client of one execution. The client advertises the question form and answers permission requests with the
    /// caller's handler or the one-time allow default.
    /// </summary>
    protected virtual IAcpSessionClient CreateSessionClient(ProcessStartContext startContext, OpenCodeOptions options)
    {
        return new AcpSessionClient(
            CreateAcpTransport(startContext),
            ProviderName,
            options.PermissionHandler,
            preferOneTimePermission: true,
            suppressSessionLoadReplay: false,
            advertiseFileSystem: false,
            offerElicitationForm: true,
            elicitationRequestHandler: (request, token) => AnswerQuestionAsync(options, request, token));
    }

    /// <summary>
    /// Creates the raw transport that runs the <c>opencode acp</c> child process.
    /// </summary>
    protected virtual IAcpTransport CreateAcpTransport(ProcessStartContext startContext)
    {
        return new SubprocessAcpTransport(_processManager, startContext);
    }

    private static void ValidateOptions(OpenCodeOptions options)
    {
        if (options.UserInputHandler is not null)
        {
            OpenCodeUserInput.ValidateQuestionTimeout(options.QuestionTimeout, nameof(options.QuestionTimeout));
        }

        OpenCodeAgentWorkTurn.ValidateTimeouts(options.AgentWorkWaitTimeout, options.AgentWorkSettleInterval);

        if (options.Steering is not null)
        {
            var timeout = options.SteerDeliveryTimeout;
            if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
            {
                throw new ArgumentOutOfRangeException(nameof(options.SteerDeliveryTimeout), timeout, "SteerDeliveryTimeout must be positive and finite.");
            }
        }

        if (options.WorkingDirectory is not null)
        {
            ValidateAbsoluteDirectory(options.WorkingDirectory, nameof(options.WorkingDirectory));
        }

        foreach (var directory in options.AdditionalDirectories)
        {
            ValidateAbsoluteDirectory(directory, nameof(options.AdditionalDirectories));
        }
    }

    private static void ValidateAbsoluteDirectory(string directory, string parameterName)
    {
        if (!Path.IsPathFullyQualified(directory) || directory.IndexOfAny(['*', '?', '[']) >= 0)
        {
            throw new ArgumentException(
                $"OpenCode cannot use '{directory}' in {parameterName}: the path must be absolute and must not contain glob characters.",
                parameterName);
        }
    }

    private static string ResolveWorkingDirectory(OpenCodeOptions options)
    {
        var workingDirectory = ArgumentValueNormalizer.NormalizeOptionalValue(options.WorkingDirectory);
        if (workingDirectory is null)
        {
            return Directory.GetCurrentDirectory();
        }

        ValidateAbsoluteDirectory(workingDirectory, nameof(options.WorkingDirectory));
        return workingDirectory;
    }

    private async Task<IReadOnlyDictionary<string, string?>> ResolveRuntimeEnvironmentAsync(CancellationToken cancellationToken)
    {
        if (_runtimeEnvironmentResolver is null)
        {
            return new Dictionary<string, string?>();
        }

        return await _runtimeEnvironmentResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<OpenCodeHandshake> HandshakeAsync(
        IAcpSessionClient client,
        OpenCodeOptions options,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var startupTimeout = options.StartupTimeout ?? DefaultStartupTimeout;
        var requestTimeout = options.RequestTimeout ?? DefaultRequestTimeout;

        var initialize = await RunStageAsync("handshake", startupTimeout, cancellationToken, async token =>
        {
            await client.ConnectAsync(token).ConfigureAwait(false);
            return await client.InitializeAsync(token).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var session = await RunStageAsync("session", startupTimeout, cancellationToken, token =>
            OpenSessionAsync(client, options, workingDirectory, token)).ConfigureAwait(false);

        await RunStepAsync("configuration", requestTimeout, cancellationToken, token =>
            ApplyConfigurationAsync(client, session, options, token)).ConfigureAwait(false);

        return new OpenCodeHandshake(initialize, session, ReadImageSupport(initialize));
    }

    private async Task<OpenCodeSessionOpen> OpenSessionAsync(
        IAcpSessionClient client,
        OpenCodeOptions options,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var additionalDirectories = options.AdditionalDirectories.ToArray();
        var requestedSessionId = ArgumentValueNormalizer.NormalizeOptionalValue(options.SessionId);
        if (requestedSessionId is not null)
        {
            try
            {
                var resumed = await client.SendRequestAsync(
                    SessionResumeMethod,
                    new
                    {
                        sessionId = requestedSessionId,
                        cwd = workingDirectory,
                        additionalDirectories,
                        mcpServers = Array.Empty<object>(),
                    },
                    cancellationToken).ConfigureAwait(false);
                return new OpenCodeSessionOpen(requestedSessionId, ResumeModeResumed, requestedSessionId, resumed);
            }
            catch (InvalidOperationException exception) when (IsRpcFailure(exception, SessionResumeMethod))
            {
                // The session is unknown or belongs to another working directory: a new session replaces it, and the lifecycle message says so.
                _logger.LogInformation(
                    "OpenCode could not resume session {SessionId}; a new session is created. Reason: {Reason}",
                    requestedSessionId,
                    exception.Message);
            }

            var restarted = await client.SendRequestAsync(
                SessionNewMethod,
                CreateNewSessionParameters(workingDirectory, additionalDirectories),
                cancellationToken).ConfigureAwait(false);
            return new OpenCodeSessionOpen(ReadSessionId(restarted), ResumeModeRestarted, requestedSessionId, restarted);
        }

        var created = await client.SendRequestAsync(
            SessionNewMethod,
            CreateNewSessionParameters(workingDirectory, additionalDirectories),
            cancellationToken).ConfigureAwait(false);
        return new OpenCodeSessionOpen(ReadSessionId(created), ResumeModeStarted, null, created);
    }

    private static object CreateNewSessionParameters(string workingDirectory, string[] additionalDirectories)
    {
        return new
        {
            cwd = workingDirectory,
            additionalDirectories,
            mcpServers = Array.Empty<object>(),
        };
    }

    private static async Task ApplyConfigurationAsync(
        IAcpSessionClient client,
        OpenCodeSessionOpen session,
        OpenCodeOptions options,
        CancellationToken cancellationToken)
    {
        var selections = new (string Category, string Label, string? Value)[]
        {
            ("model", "model", options.Model),
            ("thought_level", "effort", options.Effort),
            ("mode", "mode", options.Mode),
        };

        foreach (var (category, label, rawValue) in selections)
        {
            var value = ArgumentValueNormalizer.NormalizeOptionalValue(rawValue);
            if (value is null)
            {
                continue;
            }

            var configId = FindConfigOptionIdInResponse(session.Response, category)
                ?? throw new InvalidOperationException(
                    $"OpenCode does not offer a {label} option, so '{value}' cannot be selected.");

            try
            {
                await client.SetConfigOptionAsync(session.SessionId, configId, value, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    $"OpenCode rejected the {label} '{value}': {exception.Message}",
                    exception);
            }
        }
    }

    private async IAsyncEnumerable<CliMessage> RunTurnAsync(
        IAcpSessionClient client,
        string sessionId,
        OpenCodeOptions options,
        string prompt,
        bool imagesSupported,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var output = Channel.CreateUnbounded<CliMessage>(new UnboundedChannelOptions { SingleReader = true });
        var pumpSource = new CancellationTokenSource();
        var state = new TurnState();
        var tracker = options.EmitAgentWorkSnapshots ? new OpenCodeAgentWorkTracker(sessionId) : null;
        var callerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelRegistration = cancellationToken.Register(() => callerCancelled.TrySetResult());

        var steering = options.Steering is null
            ? null
            : new OpenCodeSteerTurn(client, sessionId, options.Steering, options.SteerDeliveryTimeout, imagesSupported);
        steering?.Start();

        var images = imagesSupported ? options.Images : Array.Empty<AcpImageBlock>();
        var promptTask = SendPromptAsync(client, sessionId, prompt, images, pumpSource.Token);
        _ = promptTask.ContinueWith(
            task =>
            {
                if (task.IsFaulted || task.IsCanceled)
                {
                    pumpSource.Cancel();
                }
            },
            TaskScheduler.Default);

        var pump = Task.Run(
            () => PumpTurnAsync(client, sessionId, options, tracker, state, output.Writer, callerCancelled.Task, pumpSource.Token),
            CancellationToken.None);

        try
        {
            await foreach (var message in output.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                yield return message;
            }

            await pump.ConfigureAwait(false);

            if (!state.PromptCompleted)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    // The caller cancelled and OpenCode did not answer within the grace period: the turn ends as cancelled.
                    yield return OpenCodeAcpMessageMapper.CreateTerminalMessage(
                        sessionId,
                        OpenCodeAcpMessageMapper.CancelledStopReason,
                        state.Text.ToString(),
                        null);
                    yield break;
                }

                // The prompt request failed, which is reported by awaiting it; otherwise the stream ended early.
                await AwaitPromptAsync(promptTask).ConfigureAwait(false);
                throw new OpenCodeExecutionException(
                    "prompt",
                    "OpenCode ended the session stream before the prompt completed. " + DescribeStream(state));
            }

            await AwaitPromptAsync(promptTask).ConfigureAwait(false);
            var assistantText = state.Text.ToString();
            var stopReason = state.StopReason ?? EndTurnStopReason;
            if (stopReason == EndTurnStopReason)
            {
                if (string.IsNullOrWhiteSpace(assistantText))
                {
                    throw new OpenCodeExecutionException(
                        "prompt",
                        "OpenCode finished the prompt with stop reason 'end_turn' but sent no assistant text. " + DescribeStream(state));
                }
            }
            else if (stopReason != OpenCodeAcpMessageMapper.CancelledStopReason)
            {
                throw new OpenCodeExecutionException("prompt", $"OpenCode stopped the prompt with stop reason '{stopReason}'.");
            }

            yield return OpenCodeAcpMessageMapper.CreateTerminalMessage(sessionId, stopReason, assistantText, state.Usage);
        }
        finally
        {
            if (!state.PromptCompleted)
            {
                // The consumer stopped early or the turn was abandoned: the running turn is interrupted.
                await TrySendCancelAsync(client, sessionId, CancellationToken.None).ConfigureAwait(false);
            }

            pumpSource.Cancel();
            steering?.Dispose();
            try
            {
                await pump.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The pump records its error on the output channel; teardown must not hide the original result.
            }

            try
            {
                await promptTask.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Observed here so a late prompt failure is not an unobserved task exception.
            }
        }
    }

    /// <summary>
    /// Reads the notifications of the turn in stream order, maps them to messages and keeps the turn open while subagents run after
    /// the prompt completed. It completes the output channel when the turn ends.
    /// </summary>
    private static async Task PumpTurnAsync(
        IAcpSessionClient client,
        string sessionId,
        OpenCodeOptions options,
        OpenCodeAgentWorkTracker? tracker,
        TurnState state,
        ChannelWriter<CliMessage> writer,
        Task callerCancelled,
        CancellationToken pumpToken)
    {
        Exception? terminal = null;
        var enumerator = client.ReceiveNotificationsAsync(pumpToken).GetAsyncEnumerator();
        try
        {
            var cancelRequested = false;
            var holding = false;
            DateTimeOffset? graceDeadline = null;
            var pending = enumerator.MoveNextAsync().AsTask();

            while (true)
            {
                WaitOutcome outcome;
                if (!state.PromptCompleted)
                {
                    if (graceDeadline is { } grace && DateTimeOffset.UtcNow >= grace)
                    {
                        break;
                    }

                    var timeout = graceDeadline is { } deadline ? RemainingUntil(deadline) : Timeout.InfiniteTimeSpan;
                    outcome = await WaitNextAsync(pending, timeout, cancelRequested ? NeverCompleted : callerCancelled, pumpToken).ConfigureAwait(false);
                    if (outcome == WaitOutcome.CallerCancelled)
                    {
                        cancelRequested = true;
                        graceDeadline = DateTimeOffset.UtcNow + CancelGracePeriod;
                        await TrySendCancelAsync(client, sessionId, pumpToken).ConfigureAwait(false);
                        continue;
                    }

                    if (outcome == WaitOutcome.TimedOut)
                    {
                        break;
                    }
                }
                else
                {
                    if (tracker is null || !tracker.HasChildren)
                    {
                        break;
                    }

                    if (tracker.HasActiveWork)
                    {
                        if (!holding)
                        {
                            tracker.HoldActive();
                            holding = true;
                            EmitSnapshot(tracker, writer);
                        }

                        var timeout = options.AgentWorkWaitTimeout == Timeout.InfiniteTimeSpan
                            ? Timeout.InfiniteTimeSpan
                            : RemainingUntil(state.CompletedAt + options.AgentWorkWaitTimeout);
                        outcome = await WaitNextAsync(pending, timeout, callerCancelled, pumpToken).ConfigureAwait(false);
                    }
                    else
                    {
                        if (holding)
                        {
                            tracker.ReleaseHold();
                            holding = false;
                            EmitSnapshot(tracker, writer);
                        }

                        outcome = await WaitNextAsync(pending, options.AgentWorkSettleInterval, callerCancelled, pumpToken).ConfigureAwait(false);
                    }

                    if (outcome is WaitOutcome.TimedOut or WaitOutcome.CallerCancelled)
                    {
                        // The wait timeout passed or the caller cancelled while subagents ran: they are reported as stopped.
                        tracker.StopActive();
                        tracker.ReleaseHold();
                        EmitSnapshot(tracker, writer);
                        break;
                    }
                }

                if (outcome == WaitOutcome.Ended)
                {
                    break;
                }

                ProcessNotification(enumerator.Current, sessionId, options, tracker, state, writer);
                pending = enumerator.MoveNextAsync().AsTask();
            }
        }
        catch (OperationCanceledException) when (pumpToken.IsCancellationRequested)
        {
            // The turn ended: the iterator stopped the pump.
        }
        catch (Exception exception)
        {
            // A failure of the stream or the process during the turn is a prompt-stage failure, whichever path reports it first.
            terminal = exception is OpenCodeExecutionException
                ? exception
                : new OpenCodeExecutionException("prompt", "OpenCode failed during the prompt: " + exception.Message, exception);
        }
        finally
        {
            try
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A pending read may refuse disposal while the turn is being torn down.
            }

            writer.TryComplete(terminal);
        }
    }

    private static void ProcessNotification(
        AcpNotification notification,
        string sessionId,
        OpenCodeOptions options,
        OpenCodeAgentWorkTracker? tracker,
        TurnState state,
        ChannelWriter<CliMessage> writer)
    {
        if (string.Equals(notification.Method, SessionUpdateMethod, StringComparison.Ordinal))
        {
            ProcessSessionUpdate(notification.Parameters, sessionId, tracker, state, writer);
            return;
        }

        if (string.Equals(notification.Method, ElicitationMethod, StringComparison.Ordinal) &&
            options.UserInputHandler is not null &&
            TryReadQuestion(notification.Parameters, out var question))
        {
            writer.TryWrite(OpenCodeAcpMessageMapper.CreateQuestionMessage(question));
        }
    }

    private static void ProcessSessionUpdate(
        JsonElement parameters,
        string sessionId,
        OpenCodeAgentWorkTracker? tracker,
        TurnState state,
        ChannelWriter<CliMessage> writer)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("update", out var update) ||
            update.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (OpenCodeAcpMessageMapper.IsChildSessionUpdate(parameters, update))
        {
            // Child updates are observed for the agent work only; they never enter the transcript.
            tracker?.ObserveUpdate(parameters, update);
            EmitSnapshot(tracker, writer);
            return;
        }

        var updateSessionId = OpenCodeAcpMessageMapper.ReadString(parameters, "sessionId");
        if (updateSessionId is not null && !string.Equals(updateSessionId, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        var kind = OpenCodeAcpMessageMapper.ReadString(update, "sessionUpdate");
        if (string.Equals(kind, PromptCompletedKind, StringComparison.Ordinal))
        {
            state.MarkPromptCompleted(update, parameters);
            tracker?.MarkPromptCompleted();
            return;
        }

        if (kind is not null && !state.UpdateKinds.Contains(kind))
        {
            state.UpdateKinds.Add(kind);
        }

        if (string.Equals(kind, AgentMessageChunkKind, StringComparison.Ordinal))
        {
            state.Text.Append(OpenCodeAcpMessageMapper.ReadContentText(update));
        }

        tracker?.ObserveUpdate(parameters, update);
        foreach (var message in OpenCodeAcpMessageMapper.MapUpdate(sessionId, update))
        {
            writer.TryWrite(message);
        }

        EmitSnapshot(tracker, writer);
    }

    private static void EmitSnapshot(OpenCodeAgentWorkTracker? tracker, ChannelWriter<CliMessage> writer)
    {
        var snapshot = tracker?.TakeSnapshot();
        if (snapshot is not null)
        {
            writer.TryWrite(snapshot.ToCliMessage());
        }
    }

    /// <summary>
    /// Awaits the prompt request. A failure of the transport or the process, such as the process exiting mid-turn, is reported as a
    /// <c>prompt</c>-stage <see cref="OpenCodeExecutionException" /> that keeps the underlying exception.
    /// </summary>
    private static async Task AwaitPromptAsync(Task<JsonElement> promptTask)
    {
        try
        {
            await promptTask.ConfigureAwait(false);
        }
        catch (OpenCodeExecutionException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new OpenCodeExecutionException("prompt", "OpenCode failed the prompt: " + exception.Message, exception);
        }
    }

    private static async Task<JsonElement> SendPromptAsync(
        IAcpSessionClient client,
        string sessionId,
        string prompt,
        IReadOnlyList<AcpImageBlock> images,
        CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendPromptWithCompletionMarkerAsync(sessionId, prompt, images, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception) when (images.Count > 0 && IsImageRejection(exception))
        {
            // The agent refused the image blocks. The prompt text is sent alone; the caller's path manifest still names the images.
            return await client.SendPromptWithCompletionMarkerAsync(sessionId, prompt, Array.Empty<AcpImageBlock>(), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<AcpElicitationDecision?> AnswerQuestionAsync(
        OpenCodeOptions options,
        AcpElicitationRequest elicitation,
        CancellationToken cancellationToken)
    {
        var handler = options.UserInputHandler;
        if (handler is null || !OpenCodeUserInput.TryCreateRequest(elicitation, out var question))
        {
            return AcpElicitationDecision.Declined;
        }

        using var questionSource = CreateTimeoutSource(cancellationToken, options.QuestionTimeout);
        try
        {
            var response = await handler(question, questionSource.Token).ConfigureAwait(false);
            if (response is null)
            {
                return AcpElicitationDecision.Declined;
            }

            return AcpElicitationDecision.Accept(OpenCodeUserInput.CreateElicitationContent(question, response));
        }
        catch (Exception)
        {
            // A timed-out, failed or cancelled question is declined, so the agent is never left waiting.
            return AcpElicitationDecision.Declined;
        }
    }

    private static bool TryReadQuestion(JsonElement wrapper, out OpenCodeUserInputRequest question)
    {
        question = null!;
        if (wrapper.ValueKind != JsonValueKind.Object || !wrapper.TryGetProperty("parameters", out var parameters))
        {
            return false;
        }

        var requestId = OpenCodeAcpMessageMapper.ReadString(wrapper, "requestId") ?? string.Empty;
        return OpenCodeUserInput.TryCreateRequest(AcpElicitationRequest.FromParameters(parameters, requestId), out question);
    }

    private static async Task<T> RunStageAsync<T>(
        string stage,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<T>> action)
    {
        using var stageSource = CreateTimeoutSource(cancellationToken, timeout);
        try
        {
            return await action(stageSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new OpenCodeExecutionException(
                stage,
                $"OpenCode did not answer the {stage} stage within {timeout.TotalSeconds:0.#} seconds.");
        }
        catch (OpenCodeExecutionException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new OpenCodeExecutionException(stage, $"OpenCode {stage} failed: {exception.Message}", exception);
        }
    }

    private static Task RunStepAsync(
        string stage,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task> action)
    {
        return RunStageAsync(stage, timeout, cancellationToken, async token =>
        {
            await action(token).ConfigureAwait(false);
            return true;
        });
    }

    private static async Task<WaitOutcome> WaitNextAsync(
        Task<bool> pending,
        TimeSpan timeout,
        Task callerCancelled,
        CancellationToken pumpToken)
    {
        var timeoutTask = timeout == Timeout.InfiniteTimeSpan
            ? NeverCompleted
            : Task.Delay(timeout, pumpToken);
        var completed = await Task.WhenAny(pending, callerCancelled, timeoutTask).ConfigureAwait(false);
        if (ReferenceEquals(completed, pending))
        {
            return await pending.ConfigureAwait(false) ? WaitOutcome.Next : WaitOutcome.Ended;
        }

        if (ReferenceEquals(completed, callerCancelled))
        {
            return WaitOutcome.CallerCancelled;
        }

        return WaitOutcome.TimedOut;
    }

    private static async Task TrySendCancelAsync(IAcpSessionClient client, string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            await client.CancelSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancelling is best effort: a process that already exited has nothing left to interrupt.
        }
    }

    private static bool IsRpcFailure(Exception exception, string method)
    {
        return exception.Message.StartsWith($"ACP method '{method}' failed", StringComparison.Ordinal);
    }

    internal static bool IsImageRejection(Exception exception, string method = SessionPromptMethod)
    {
        return IsRpcFailure(exception, method) &&
               exception.Message.Contains("image", StringComparison.OrdinalIgnoreCase);
    }

    private static CancellationTokenSource CreateTimeoutSource(CancellationToken cancellationToken, TimeSpan timeout)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout != Timeout.InfiniteTimeSpan)
        {
            source.CancelAfter(timeout);
        }

        return source;
    }

    private static TimeSpan RemainingUntil(DateTimeOffset deadline)
    {
        var remaining = deadline - DateTimeOffset.UtcNow;
        return remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining;
    }

    private static string ReadSessionId(JsonElement result)
    {
        return OpenCodeAcpMessageMapper.ReadString(result, "sessionId")
               ?? throw new InvalidOperationException("OpenCode did not return a session identifier.");
    }

    private static string? FindConfigOptionIdInResponse(JsonElement sessionResponse, string category)
    {
        if (sessionResponse.ValueKind != JsonValueKind.Object ||
            !sessionResponse.TryGetProperty("configOptions", out var configOptions))
        {
            return null;
        }

        return FindConfigOptionId(configOptions, category);
    }

    private static string? FindConfigOptionId(JsonElement configOptions, string category)
    {
        if (configOptions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var option in configOptions.EnumerateArray())
        {
            if (string.Equals(OpenCodeAcpMessageMapper.ReadString(option, "category"), category, StringComparison.Ordinal))
            {
                return OpenCodeAcpMessageMapper.ReadString(option, "id");
            }
        }

        return null;
    }

    private static IReadOnlyList<OpenCodeModelOption> ReadModelOptionsInResponse(JsonElement sessionResponse)
    {
        return sessionResponse.ValueKind == JsonValueKind.Object && sessionResponse.TryGetProperty("configOptions", out var configOptions)
            ? ReadModelOptions(configOptions)
            : [];
    }

    private static IReadOnlyList<OpenCodeModelOption> ReadModelOptions(JsonElement configOptions)
    {
        var models = new List<OpenCodeModelOption>();
        var modelOption = FindConfigOption(configOptions, "model");
        if (modelOption is not { ValueKind: JsonValueKind.Object } option || !option.TryGetProperty("options", out var entries))
        {
            return models;
        }

        AddModelEntries(entries, models);
        return models;
    }

    private static void AddModelEntries(JsonElement entries, List<OpenCodeModelOption> models)
    {
        if (entries.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var entry in entries.EnumerateArray())
        {
            // A grouped entry carries its models in a nested options array.
            if (entry.TryGetProperty("options", out var nested))
            {
                AddModelEntries(nested, models);
                continue;
            }

            var value = OpenCodeAcpMessageMapper.ReadString(entry, "value");
            if (value is not null)
            {
                models.Add(new OpenCodeModelOption(value, OpenCodeAcpMessageMapper.ReadString(entry, "name") ?? value));
            }
        }
    }

    private static string? ReadDefaultModelInResponse(JsonElement sessionResponse)
    {
        return sessionResponse.ValueKind == JsonValueKind.Object && sessionResponse.TryGetProperty("configOptions", out var configOptions)
            ? ReadDefaultModel(configOptions)
            : null;
    }

    private static string? ReadDefaultModel(JsonElement configOptions)
    {
        return FindConfigOption(configOptions, "model") is { ValueKind: JsonValueKind.Object } option
            ? OpenCodeAcpMessageMapper.ReadString(option, "currentValue")
            : null;
    }

    private static JsonElement? FindConfigOption(JsonElement configOptions, string category)
    {
        if (configOptions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var option in configOptions.EnumerateArray())
        {
            if (string.Equals(OpenCodeAcpMessageMapper.ReadString(option, "category"), category, StringComparison.Ordinal))
            {
                return option;
            }
        }

        return null;
    }

    private static bool IsConfigOptionUpdate(AcpNotification notification, string sessionId, out JsonElement configOptions)
    {
        configOptions = default;
        if (!string.Equals(notification.Method, SessionUpdateMethod, StringComparison.Ordinal) ||
            !notification.Parameters.TryGetProperty("update", out var update) ||
            update.ValueKind != JsonValueKind.Object ||
            !string.Equals(OpenCodeAcpMessageMapper.ReadString(update, "sessionUpdate"), ConfigOptionUpdateKind, StringComparison.Ordinal))
        {
            return false;
        }

        var updateSessionId = OpenCodeAcpMessageMapper.ReadString(notification.Parameters, "sessionId");
        if (updateSessionId is not null && !string.Equals(updateSessionId, sessionId, StringComparison.Ordinal))
        {
            return false;
        }

        return update.TryGetProperty("configOptions", out configOptions) && configOptions.ValueKind == JsonValueKind.Array;
    }

    private static bool ReadImageSupport(JsonElement initialize)
    {
        return initialize.ValueKind == JsonValueKind.Object &&
               initialize.TryGetProperty("agentCapabilities", out var capabilities) &&
               capabilities.ValueKind == JsonValueKind.Object &&
               capabilities.TryGetProperty("promptCapabilities", out var prompt) &&
               prompt.ValueKind == JsonValueKind.Object &&
               prompt.TryGetProperty("image", out var image) &&
               image.ValueKind == JsonValueKind.True;
    }

    private static (string? Name, string? Version) ReadAgentInfo(JsonElement initialize)
    {
        if (initialize.ValueKind != JsonValueKind.Object || !initialize.TryGetProperty("agentInfo", out var info) || info.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        return (OpenCodeAcpMessageMapper.ReadString(info, "name"), OpenCodeAcpMessageMapper.ReadString(info, "version"));
    }

    private static string? ReadFirstAuthenticationMethod(JsonElement initialize)
    {
        if (initialize.ValueKind != JsonValueKind.Object ||
            !initialize.TryGetProperty("authMethods", out var methods) ||
            methods.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var method in methods.EnumerateArray())
        {
            var id = OpenCodeAcpMessageMapper.ReadString(method, "id");
            if (id is not null)
            {
                return id;
            }
        }

        return null;
    }

    private static OpenCodeProbeResult FailedProbe(string stage, string message)
    {
        return new OpenCodeProbeResult
        {
            Success = false,
            FailureStage = stage,
            ErrorMessage = message,
        };
    }

    private static string DescribeStream(TurnState state)
    {
        return state.UpdateKinds.Count == 0
            ? "No session updates were received."
            : $"Update kinds seen: {string.Join(", ", state.UpdateKinds)}.";
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            throw new ObjectDisposedException(nameof(OpenCodeProvider));
        }
    }

    private static readonly Task NeverCompleted = new TaskCompletionSource().Task;

    private enum WaitOutcome
    {
        Next,
        Ended,
        TimedOut,
        CallerCancelled,
    }

    private sealed record OpenCodeHandshake(JsonElement Initialize, OpenCodeSessionOpen Session, bool ImagesSupported);

    private sealed record OpenCodeSessionOpen(string SessionId, string ResumeMode, string? RequestedSessionId, JsonElement Response);

    private sealed class TurnState
    {
        public StringBuilder Text { get; } = new();

        public List<string> UpdateKinds { get; } = [];

        public bool PromptCompleted { get; private set; }

        public string? StopReason { get; private set; }

        public JsonElement? Usage { get; private set; }

        public DateTimeOffset CompletedAt { get; private set; }

        public void MarkPromptCompleted(JsonElement update, JsonElement parameters)
        {
            PromptCompleted = true;
            CompletedAt = DateTimeOffset.UtcNow;
            StopReason = OpenCodeAcpMessageMapper.ReadString(update, "stopReason") ?? EndTurnStopReason;
            if (parameters.TryGetProperty("result", out var result) &&
                result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("usage", out var usage) &&
                usage.ValueKind == JsonValueKind.Object)
            {
                Usage = usage.Clone();
            }
        }
    }
}
