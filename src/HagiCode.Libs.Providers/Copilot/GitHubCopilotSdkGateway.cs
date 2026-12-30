using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using HagiCode.Libs.Core.Process;
using Microsoft.Copilot;

namespace HagiCode.Libs.Providers.Copilot;

internal sealed class GitHubCopilotSdkGateway : ICopilotSdkGateway
{
    private static readonly TimeSpan IdleCancellationGracePeriod = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ResumeRetryBaseDelay = TimeSpan.FromSeconds(2);
    private static readonly int ResumeRetryMaxAttempts = 3;

    private static readonly TimeSpan DefaultIdleWatchdogInterval = TimeSpan.FromSeconds(5);

    private readonly ICopilotSdkClientFactory _clientFactory;
    private readonly TimeSpan _idleWatchdogInterval;
    private readonly CliProcessManager? _processManager;
    private readonly ICliResourceLimitProvider? _resourceLimitProvider;

    internal GitHubCopilotSdkGateway()
        : this(processManager: null)
    {
    }

    internal GitHubCopilotSdkGateway(CliProcessManager? processManager, ICliResourceLimitProvider? resourceLimitProvider = null)
        : this(new GitHubCopilotSdkClientFactory(), processManager: processManager, resourceLimitProvider: resourceLimitProvider)
    {
    }

    internal GitHubCopilotSdkGateway(
        ICopilotSdkClientFactory clientFactory,
        TimeSpan? idleWatchdogInterval = null,
        CliProcessManager? processManager = null,
        ICliResourceLimitProvider? resourceLimitProvider = null)
    {
        _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        _processManager = processManager;
        _resourceLimitProvider = resourceLimitProvider;
        _idleWatchdogInterval = idleWatchdogInterval ?? DefaultIdleWatchdogInterval;
    }

    public async Task<ICopilotSdkRuntime> CreateRuntimeAsync(
        CopilotSdkRequest request,
        CancellationToken cancellationToken = default)
    {
        CopilotFusionCompatibility.ThrowIfGatewayCannotApply(request);
        using var startupCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startupCancellationTokenSource.CancelAfter(request.StartupTimeout);

        ICopilotSdkClient? client = null;
        CopilotPendingQuestions? pendingQuestions = null;
        OwnedCopilotCli? ownedCli = null;
        try
        {
            // Each session run gets its own headless CLI with an isolated launch environment.
            if (request.CliUrl is null && request.OwnerSessionId is not null)
            {
                ownedCli = await OwnedCopilotCli.StartAsync(
                        _processManager,
                        request.CliPath,
                        request.WorkingDirectory,
                        request.CliArgs,
                        request.OwnerSessionId,
                        request.StartupTimeout,
                        startupCancellationTokenSource.Token,
                        request.EnvironmentVariables,
                        _resourceLimitProvider)
                    .ConfigureAwait(false);
            }

            client = _clientFactory.Create(BuildClientOptions(request, ownedCli));
            pendingQuestions = request.UserInputHandler is null
                ? null
                : new CopilotPendingQuestions(request.UserInputHandler, request.QuestionTimeout, cancellationToken);
            ICopilotSdkSession session;
            CopilotSdkStreamEvent lifecycleEvent;
            if (!string.IsNullOrWhiteSpace(request.SessionId))
            {
                try
                {
                    session = await ResumeWithRetryAsync(client, request, pendingQuestions, startupCancellationTokenSource.Token)
                        .ConfigureAwait(false);
                    lifecycleEvent = new CopilotSdkStreamEvent(
                        CopilotSdkStreamEventType.SessionResumed,
                        SessionId: session.SessionId,
                        RequestedSessionId: request.SessionId);
                }
                catch (Exception ex) when (EnumerateExceptionMessages(ex).Any(IsAuthenticationFailure) && string.IsNullOrWhiteSpace(request.GitHubToken))
                {
                    // A broken GitHub CLI login cannot be recovered by a fresh session, so fail
                    // fast with an actionable message instead of silently retrying the same path.
                    throw new InvalidOperationException(NormalizeFailureMessage(ex.Message), ex);
                }
                catch (Exception ex) when (ShouldFallbackToFreshSession(ex, request))
                {
                    // Resume failed for a recoverable reason (session gone/expired or a transient
                    // network blip). Fall back to a fresh session so the request still executes.
                    // When an explicit GitHub token is configured, this also recovers auth failures.
                    session = await client.CreateSessionAsync(
                        ConfigureSession(new CreateSessionOptions { SessionId = request.SessionId }, request, pendingQuestions),
                        startupCancellationTokenSource.Token).ConfigureAwait(false);
                    lifecycleEvent = new CopilotSdkStreamEvent(
                        CopilotSdkStreamEventType.SessionStarted,
                        SessionId: session.SessionId,
                        RequestedSessionId: request.SessionId);
                }
            }
            else
            {
                session = await client.CreateSessionAsync(
                    ConfigureSession(new CreateSessionOptions { SessionId = request.SessionId }, request, pendingQuestions),
                    startupCancellationTokenSource.Token).ConfigureAwait(false);
                lifecycleEvent = new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.SessionStarted,
                    SessionId: session.SessionId);
            }

            return new PooledCopilotSdkRuntime(client, session, lifecycleEvent, pendingQuestions, _idleWatchdogInterval, ownedCli);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && startupCancellationTokenSource.IsCancellationRequested)
        {
            pendingQuestions?.Dispose();
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            if (ownedCli is not null)
            {
                await ownedCli.DisposeAsync().ConfigureAwait(false);
            }

            throw new InvalidOperationException(
                NormalizeFailureMessage(rawMessage: null, startupTimedOut: true, startupTimeout: request.StartupTimeout),
                ex);
        }
        catch
        {
            pendingQuestions?.Dispose();
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            if (ownedCli is not null)
            {
                await ownedCli.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    public async IAsyncEnumerable<CopilotSdkStreamEvent> SendPromptAsync(
        CopilotSdkRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var runtime = await CreateRuntimeAsync(request, cancellationToken).ConfigureAwait(false);
        await foreach (var eventData in runtime.SendPromptAsync(request, cancellationToken).ConfigureAwait(false))
        {
            yield return eventData;
        }
    }

    internal static string NormalizeFailureMessage(
        string? rawMessage,
        bool startupTimedOut = false,
        TimeSpan? startupTimeout = null,
        bool idleTimedOut = false,
        TimeSpan? idleTimeout = null)
    {
        if (startupTimedOut)
        {
            var timeout = startupTimeout ?? TimeSpan.Zero;
            return $"[startup_timeout] Copilot CLI startup timed out after {timeout.TotalSeconds:0} seconds.";
        }

        if (idleTimedOut)
        {
            var timeout = idleTimeout ?? TimeSpan.Zero;
            return $"[idle_timeout] Copilot CLI stream timed out after {timeout.TotalSeconds:0} seconds without any session events.";
        }

        if (!string.IsNullOrWhiteSpace(rawMessage))
        {
            if (IsAuthenticationFailure(rawMessage))
            {
                return $"[copilot_auth_failed] GitHub Copilot could not authenticate through the logged-in GitHub CLI user. " +
                       $"Original error: {rawMessage}. " +
                       "Set CopilotOptions.AuthSource = GitHubToken with a valid GitHubToken, or run 'gh auth login' in the runtime environment.";
            }

            if (CopilotCliCompatibility.TryExtractRejectedOption(rawMessage) is not null)
            {
                return CopilotCliCompatibility.DescribeUnknownOption(rawMessage);
            }
        }

        return rawMessage ?? "GitHub Copilot stream failed.";
    }

    // A Fusion compatibility refusal is terminal on create, restore and retry alike: no fresh session or retry can make the
    // combination supported. It is checked before the generic InvalidOperationException rule, which would otherwise allow it.
    private static bool IsFusionCompatibilityFailure(Exception exception)
    {
        return exception is CopilotFusionCompatibilityException
               || EnumerateExceptionMessages(exception).Any(static message => message.Contains("[copilot_fusion_", StringComparison.Ordinal));
    }

    private static bool ShouldFallbackToFreshSession(Exception exception, CopilotSdkRequest request)
    {
        if (IsFusionCompatibilityFailure(exception))
        {
            return false;
        }

        if (exception is InvalidOperationException)
        {
            return true;
        }

        var messages = EnumerateExceptionMessages(exception).ToList();

        // Authentication failures can only be recovered by a fresh session when we can
        // authenticate independently of the broken GitHub CLI login, i.e. via an explicit token.
        if (messages.Any(IsAuthenticationFailure))
        {
            return !string.IsNullOrWhiteSpace(request.GitHubToken);
        }

        // Recoverable resume failures (session gone/expired, transient network blips) are worth
        // retrying or falling back to a fresh session.
        return messages.Any(IsResumeFailure);
    }

    public async Task<IReadOnlyList<CopilotSdkModelInfo>> ListModelsAsync(
        CopilotSdkRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var startupCancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startupCancellationTokenSource.CancelAfter(request.StartupTimeout);

        ICopilotSdkClient? client = null;
        try
        {
            client = _clientFactory.Create(BuildClientOptions(request));
            return await client.ListModelsAsync(startupCancellationTokenSource.Token).ConfigureAwait(false);
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<ICopilotSdkSession> ResumeWithRetryAsync(
        ICopilotSdkClient client,
        CopilotSdkRequest request,
        CopilotPendingQuestions? pendingQuestions,
        CancellationToken cancellationToken)
    {
        Exception? lastException = null;
        for (var attempt = 0; attempt < ResumeRetryMaxAttempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(ResumeRetryBaseDelay * attempt, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                return await client.ResumeSessionAsync(
                    request.SessionId!,
                    ConfigureSession(new ResumeSessionOptions(), request, pendingQuestions),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!EnumerateExceptionMessages(ex).Any(IsAuthenticationFailure) && !IsFusionCompatibilityFailure(ex))
            {
                // Authentication and Fusion compatibility failures are deterministic and not worth retrying; transient or
                // unknown resume failures get another attempt before we fall back to a fresh session.
                lastException = ex;
            }
        }

        throw lastException ?? new InvalidOperationException("Copilot session resume failed after retries.");
    }

    private static bool IsAuthenticationFailure(string message)
        => message.Contains("no authentication info available", StringComparison.OrdinalIgnoreCase)
           || message.Contains("authentication failed", StringComparison.OrdinalIgnoreCase)
           || message.Contains("failed to fetch github cli user login", StringComparison.OrdinalIgnoreCase);

    private static bool IsResumeFailure(string message)
        => message.Contains("session.resume", StringComparison.OrdinalIgnoreCase)
           || message.Contains("request session.resume failed", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> EnumerateExceptionMessages(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            if (!string.IsNullOrWhiteSpace(current.Message))
            {
                yield return current.Message;
            }

            if (current.InnerException is null)
            {
                yield break;
            }
        }
    }

    internal static SessionEventDispatchResult DispatchSessionEvent(
        SessionEvent evt,
        bool sawDelta,
        CopilotPendingQuestions? pendingQuestions = null,
        CopilotEventSourceTracker? sourceTracker = null,
        CopilotFusionTurnTracker? fusionTracker = null)
    {
        var events = new List<CopilotSdkStreamEvent>();
        var missingParent = false;
        var parentToolUseId = sourceTracker?.Resolve(evt, out missingParent);
        if (missingParent)
        {
            events.Add(new CopilotSdkStreamEvent(
                CopilotSdkStreamEventType.Diagnostic,
                Content: $"Copilot subagent {evt.AgentId} has no known parent tool call; its messages will use a separate group."));
        }

        string? sessionId = evt switch
        {
            SessionStartEvent sessionStartEvent => sessionStartEvent.Data?.SessionId,
            _ => null
        };

        switch (evt)
        {
            case SessionStartEvent sessionStartEvent:
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.SessionStarted,
                    SessionId: FirstNonEmpty(sessionStartEvent.Data?.SessionId, sessionId)));
                break;

            case SessionResumeEvent:
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.SessionResumed,
                    SessionId: sessionId));
                break;

#pragma warning disable MCPSDK001 // Fusion events and attribution are exposed as experimental typed SDK APIs.
            case SessionFusionResolvedEvent fusionResolvedEvent:
                fusionTracker?.ObserveResolved(evt, fusionResolvedEvent.Data);
                break;

            case SessionFusionRouteFailedEvent:
                fusionTracker?.ObserveRouteFailed(evt);
                break;

            case AssistantFusionPhaseCompletedEvent phaseCompletedEvent:
                fusionTracker?.ObservePhaseCompleted(evt, phaseCompletedEvent.Data);
                break;

            case SessionFusionCompletedEvent fusionCompletedEvent:
                if (fusionTracker?.ObserveCompleted(evt, fusionCompletedEvent.Data) is { } fallbackSnapshot)
                {
                    events.Add(fallbackSnapshot with { SessionId = sessionId });
                }

                break;
#pragma warning restore MCPSDK001

            case AssistantMessageDeltaEvent deltaEvent when !string.IsNullOrEmpty(deltaEvent.Data.DeltaContent):
                if (fusionTracker?.ShouldSuppressDraftDelta(evt) == true)
                {
                    break;
                }

                sawDelta = true;
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.TextDelta,
                    SessionId: sessionId,
                    Content: deltaEvent.Data.DeltaContent,
                    MessageId: deltaEvent.Data.MessageId));
                break;

            case AssistantMessageDeltaEvent:
                break;

            case AssistantMessageEvent messageEvent when !string.IsNullOrEmpty(messageEvent.Data.Content):
                if (fusionTracker?.ShouldEmitAssistantMessage(evt, messageEvent.Data) == false)
                {
                    break;
                }

#pragma warning disable MCPSDK001 // Fusion attribution is exposed as an experimental typed SDK API.
                var fusion = messageEvent.Data.Fusion;
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.AssistantSnapshot,
                    SessionId: sessionId,
                    Content: messageEvent.Data.Content,
                    MessageId: messageEvent.Data.MessageId,
                    FusionId: fusion?.FusionId,
                    FusionPhaseId: fusion?.PhaseId,
                    FusionPhaseKind: fusion?.PhaseKind,
                    FusionCommitId: fusion?.CommitId,
                    FusionPattern: fusion?.Pattern));
#pragma warning restore MCPSDK001
                break;

            case AssistantMessageEvent:
                break;

            case AssistantReasoningEvent reasoningEvent when !string.IsNullOrEmpty(reasoningEvent.Data.Content):
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.ReasoningDelta,
                    SessionId: sessionId,
                    Content: reasoningEvent.Data.Content,
                    ReasoningId: reasoningEvent.Data.ReasoningId,
                    IsAuthoritativeReasoningReplay: true));
                break;

            case AssistantReasoningEvent:
                break;

            case AssistantReasoningDeltaEvent reasoningDeltaEvent when !string.IsNullOrEmpty(reasoningDeltaEvent.Data.DeltaContent):
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.ReasoningDelta,
                    SessionId: sessionId,
                    Content: reasoningDeltaEvent.Data.DeltaContent,
                    ReasoningId: reasoningDeltaEvent.Data.ReasoningId,
                    IsAuthoritativeReasoningReplay: false));
                break;

            case AssistantReasoningDeltaEvent:
                break;

            case AssistantStreamingDeltaEvent streamingDeltaEvent:
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.StreamingDelta,
                    SessionId: sessionId,
                    TotalResponseSizeBytes: streamingDeltaEvent.Data.TotalResponseSizeBytes));
                break;

            case ToolExecutionStartEvent toolStartEvent:
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.ToolExecutionStart,
                    SessionId: sessionId,
                    ToolName: FirstNonEmpty(toolStartEvent.Data.ToolName, toolStartEvent.Data.McpToolName),
                    ToolCallId: toolStartEvent.Data.ToolCallId,
                    ToolArguments: toolStartEvent.Data.Arguments));
                break;

            case ToolExecutionCompleteEvent toolCompleteEvent:
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.ToolExecutionEnd,
                    SessionId: sessionId,
                    Content: ExtractToolExecutionContent(toolCompleteEvent),
                    ToolCallId: toolCompleteEvent.Data.ToolCallId,
                    ToolSucceeded: toolCompleteEvent.Data.Success,
                    ToolImages: toolCompleteEvent.Data.Result?.Contents?
                        .OfType<ToolExecutionCompleteContentImage>()
                        .Select(static image => new CopilotToolImage(image.Data, image.MimeType))
                        .ToArray()));
                break;

            case SessionErrorEvent errorEvent:
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.Error,
                    SessionId: sessionId,
                    ErrorMessage: NormalizeFailureMessage(errorEvent.Data.Message)));
                break;

            // Without a handler these events keep their raw fallback below, as before user-input support.
            case UserInputRequestedEvent userInputRequestedEvent when pendingQuestions is not null:
                pendingQuestions.RecordRequested(userInputRequestedEvent.Data);
                break;

            case UserInputCompletedEvent userInputCompletedEvent when pendingQuestions is not null:
                if (pendingQuestions.RecordCompleted(userInputCompletedEvent.Data.RequestId) is { } closedEvent)
                {
                    events.Add(closedEvent);
                }

                break;

            default:
                events.Add(new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.RawEvent,
                    SessionId: sessionId,
                    Content: SerializeEventForDiagnostics(evt),
                    RawEventType: evt.GetType().Name));
                break;
        }

        return new SessionEventDispatchResult(
            sawDelta,
            sourceTracker is null
                ? events
                : events.Select(item => item with { ParentToolUseId = parentToolUseId, SourceTracked = true }).ToArray());
    }

#pragma warning disable MCPSDK001 // Fusion events and attribution are exposed as experimental typed SDK APIs.
    // Multi-phase HydraFusion turns (critique/cascade) stream staged drafts and then replay authoritative
    // assistant.message commits carrying fusion.commitId. Hold back root-scope draft text until commit so
    // approved drafts are not emitted twice and revised drafts never leak ahead of the final answer.
    internal sealed class CopilotFusionTurnTracker
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _emittedMessageIds = new(StringComparer.Ordinal);
        private bool _isStagedTurn;
        private bool _committedOutputSeen;
        private string? _fusionPattern;
        private string? _lastStagedFallbackText;

        public void ObserveResolved(SessionEvent evt, SessionFusionResolvedData? data)
        {
            if (!IsRootEvent(evt) || data is null)
            {
                return;
            }

            lock (_gate)
            {
                ResetLocked();
                _fusionPattern = data.Pattern.Value;
                _isStagedTurn = data.Pattern != FusionPattern.Single;
            }
        }

        public void ObserveRouteFailed(SessionEvent evt)
        {
            if (!IsRootEvent(evt))
            {
                return;
            }

            lock (_gate)
            {
                ResetLocked();
            }
        }

        public void ObservePhaseCompleted(SessionEvent evt, AssistantFusionPhaseCompletedData? data)
        {
            if (!IsRootEvent(evt) || data is null)
            {
                return;
            }

            lock (_gate)
            {
                if (!_isStagedTurn
                    || data.ConversationScope != FusionConversationScope.Root
                    || data.Status != FusionPhaseStatus.Succeeded
                    || data.PhaseKind == FusionPhaseKind.Critic
                    || data.PhaseKind == FusionPhaseKind.Judge)
                {
                    return;
                }

                if (!string.IsNullOrEmpty(data.Content))
                {
                    _lastStagedFallbackText = data.Content;
                }
            }
        }

        public CopilotSdkStreamEvent? ObserveCompleted(SessionEvent evt, SessionFusionCompletedData? data)
        {
            if (!IsRootEvent(evt))
            {
                return null;
            }

            lock (_gate)
            {
                CopilotSdkStreamEvent? fallbackEvent = null;
                if (_isStagedTurn && !_committedOutputSeen && !string.IsNullOrEmpty(_lastStagedFallbackText))
                {
                    fallbackEvent = new CopilotSdkStreamEvent(
                        CopilotSdkStreamEventType.AssistantSnapshot,
                        Content: _lastStagedFallbackText,
                        FusionId: data?.FusionId,
                        FusionPhaseId: data?.FinalSourcePhaseId,
                        FusionCommitId: data?.CommitId,
                        FusionPattern: data?.Pattern.Value ?? _fusionPattern);
                }

                ResetLocked();
                return fallbackEvent;
            }
        }

        public bool ShouldSuppressDraftDelta(SessionEvent evt)
        {
            if (!IsRootEvent(evt))
            {
                return false;
            }

            lock (_gate)
            {
                return _isStagedTurn;
            }
        }

        public bool ShouldEmitAssistantMessage(SessionEvent evt, AssistantMessageData data)
        {
            if (!IsRootEvent(evt))
            {
                return true;
            }

            lock (_gate)
            {
                if (!string.IsNullOrWhiteSpace(data.MessageId) && _emittedMessageIds.Contains(data.MessageId))
                {
                    return false;
                }

                var hasCommitId = !string.IsNullOrWhiteSpace(data.Fusion?.CommitId);
                if (_isStagedTurn && !hasCommitId)
                {
                    if (!string.IsNullOrEmpty(data.Content))
                    {
                        _lastStagedFallbackText = data.Content;
                    }

                    return false;
                }

                if (hasCommitId)
                {
                    _committedOutputSeen = true;
                }

                if (!string.IsNullOrWhiteSpace(data.MessageId))
                {
                    _emittedMessageIds.Add(data.MessageId);
                }

                return true;
            }
        }

        private void ResetLocked()
        {
            _isStagedTurn = false;
            _committedOutputSeen = false;
            _fusionPattern = null;
            _lastStagedFallbackText = null;
            _emittedMessageIds.Clear();
        }

        private static bool IsRootEvent(SessionEvent evt) => string.IsNullOrWhiteSpace(evt.AgentId);
    }
#pragma warning restore MCPSDK001

    internal sealed class CopilotEventSourceTracker
    {
        private readonly Dictionary<string, string> _parentByAgent = new(StringComparer.Ordinal);

        public string? Resolve(SessionEvent evt, out bool missingParent)
        {
            missingParent = false;
            var parentToolUseId = (evt as SubagentStartedEvent)?.Data.ToolCallId;
            var agentId = evt.AgentId;
            if (string.IsNullOrWhiteSpace(agentId))
            {
                return string.IsNullOrWhiteSpace(parentToolUseId) ? null : parentToolUseId;
            }

            lock (_parentByAgent)
            {
                if (_parentByAgent.TryGetValue(agentId, out var knownParent))
                {
                    return knownParent;
                }

                // A resumed child may emit reasoning before its parent tool call is observed.
                var resolved = string.IsNullOrWhiteSpace(parentToolUseId)
                    ? $"copilot-agent:{agentId}"
                    : parentToolUseId;
                missingParent = string.IsNullOrWhiteSpace(parentToolUseId);
                _parentByAgent.Add(agentId, resolved);
                return resolved;
            }
        }
    }

    internal static CopilotClientOptions BuildClientOptions(CopilotSdkRequest request, OwnedCopilotCli? ownedCli = null)
    {
        if (ownedCli is not null)
        {
            // Like any TCP runtime, the headless CLI manages its own startup configuration: the SDK rejects GitHub client
            // options here, and the CLI runs as the logged-in user it was started under.
            return new CopilotClientOptions
            {
                Mode = CopilotClientMode.CodingAgent,
                Runtime = RuntimeConnection.ForTcp(OwnedCopilotCli.LoopbackHost, ownedCli.Port, ownedCli.ConnectionToken),
            };
        }

        if (!string.IsNullOrWhiteSpace(request.CliUrl))
        {
            return new CopilotClientOptions
            {
                Mode = CopilotClientMode.CodingAgent,
                Runtime = BuildAttachedRuntime(request.CliUrl)
            };
        }

        return new CopilotClientOptions
        {
            Mode = CopilotClientMode.CodingAgent,
            Runtime = RuntimeConnection.ForSpawnedStdio(
                path: string.IsNullOrWhiteSpace(request.CliPath) ? null : request.CliPath,
                args: [.. request.CliArgs],
                environment: CopilotProcessEnvironment.Create(request.EnvironmentVariables),
                workingDirectory: request.WorkingDirectory),
            GitHub = new ClientGitHubOptions { UseLoggedInUser = request.UseLoggedInUser }
        };
    }

    private static RuntimeConnection BuildAttachedRuntime(string url)
    {
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Copilot CLI URL must use plaintext TCP.", nameof(url));
        }

        if (int.TryParse(url, out var port))
        {
            return RuntimeConnection.ForTcp("localhost", port);
        }

        // The v1 SDK defaulted bare hostnames to port 443 and http URLs to port 80.
        var uri = new Uri(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? url : $"https://{url}");
        return RuntimeConnection.ForTcp(uri.Host.Trim('[', ']'), uri.Port);
    }

    private static TOptions ConfigureSession<TOptions>(
        TOptions options, CopilotSdkRequest request, CopilotPendingQuestions? pendingQuestions)
        where TOptions : SessionOptionsBase
    {
        options.Model = request.Model;
        options.WorkingDirectory = request.WorkingDirectory;
        var capi = BuildCapiOptions(request);
        if (capi is not null || request.GitHubToken is not null)
        {
            options.GitHub = new SessionGitHubOptions { Capi = capi, Token = request.GitHubToken };
        }

        options.Events = new SessionEventOptions { Streaming = true };
        options.Permissions = new SessionPermissionOptions { OnRequest = PermissionHandler.ApproveAll };
        options.Hooks = new SessionHookOptions { Handlers = CreateAllowAllHooks() };
        if (pendingQuestions is not null)
        {
            options.Interaction = new SessionInteractionOptions { OnUserInputRequest = pendingQuestions.HandleAsync };
        }

        return options;
    }

    private static CapiSessionOptions? BuildCapiOptions(CopilotSdkRequest request)
    {
        if (request.FusionTier is not { } tier)
        {
            return null;
        }

#pragma warning disable MCPSDK001 // Fusion is exposed as an experimental typed SDK API.
        return new CapiSessionOptions
        {
            FusionTier = new Microsoft.Copilot.Rpc.FusionTier(CopilotFusionTierJsonConverter.ToWireValue(tier))
        };
#pragma warning restore MCPSDK001
    }

    private static SessionHooks CreateAllowAllHooks()
    {
        return new SessionHooks
        {
            OnPreToolUse = static (_, _) => Task.FromResult<PreToolUseHookOutput?>(new PreToolUseHookOutput
            {
                PermissionDecision = "allow",
                PermissionDecisionReason = "HagiCode Copilot SDK gateway pre-approves tool calls for managed autonomous execution."
            })
        };
    }

    internal static async IAsyncEnumerable<CopilotSdkStreamEvent> StreamProducedEventsAsync(
        Func<ChannelWriter<CopilotSdkStreamEvent>, CancellationToken, Task> producer,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateUnbounded<CopilotSdkStreamEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        var producerTask = Task.Run(async () =>
        {
            try
            {
                await producer(channel.Writer, cancellationToken);
                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, CancellationToken.None);

        await foreach (var eventData in channel.Reader.ReadAllAsync(cancellationToken))
        {
            yield return eventData;
        }

        await producerTask;
    }

    private static async Task CopyEventsAsync(
        IAsyncEnumerable<CopilotSdkStreamEvent> source,
        ChannelWriter<CopilotSdkStreamEvent> writer,
        CancellationToken cancellationToken)
    {
        await foreach (var eventData in source.WithCancellation(cancellationToken))
        {
            writer.TryWrite(eventData);
        }
    }

    private static string? ExtractToolExecutionContent(ToolExecutionCompleteEvent toolCompleteEvent)
    {
        if (!toolCompleteEvent.Data.Success)
        {
            return FirstNonEmpty(
                toolCompleteEvent.Data.Error?.Message,
                toolCompleteEvent.Data.Error?.Code,
                toolCompleteEvent.Data.Result?.DetailedContent,
                toolCompleteEvent.Data.Result?.Content,
                SerializeForDiagnostics(WithoutImages(toolCompleteEvent)));
        }

        return FirstNonEmpty(
            toolCompleteEvent.Data.Result?.DetailedContent,
            toolCompleteEvent.Data.Result?.Content,
            SerializeForDiagnostics(WithoutImages(toolCompleteEvent)));
    }

    // Images travel in ToolImages; serialized into the result text their base64 would only bloat it.
    private static ToolExecutionCompleteContent[]? WithoutImages(ToolExecutionCompleteEvent toolCompleteEvent)
    {
        var contents = toolCompleteEvent.Data.Result?.Contents?
            .Where(static content => content is not ToolExecutionCompleteContentImage)
            .ToArray();
        return contents is { Length: > 0 } ? contents : null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
    }

    private static string? SerializeForDiagnostics(object? value)
    {
        if (value is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Serialize(value);
        }
        catch
        {
            return value.ToString();
        }
    }

    // Raw events are serialized whole, and a user.message echo repeats the sent attachments, so image blob data is replaced
    // before the text leaves the gateway. An event without image blobs keeps its original serialization.
    private static string? SerializeEventForDiagnostics(object value)
    {
        JsonNode? node;
        try
        {
            node = JsonSerializer.SerializeToNode(value);
        }
        catch
        {
            return SerializeForDiagnostics(value);
        }

        return RedactBlobAttachmentData(node) ? JsonSerializer.Serialize(node) : SerializeForDiagnostics(value);
    }

    // A blob attachment is recognized by its type, or by its place in an attachments list, because the SDK's echo does not
    // always carry the type discriminator on the attachment itself.
    private static bool RedactBlobAttachmentData(JsonNode? node, bool inAttachments = false)
    {
        switch (node)
        {
            case JsonArray array:
            {
                var redacted = false;
                foreach (var item in array)
                {
                    redacted |= RedactBlobAttachmentData(item, inAttachments);
                }

                return redacted;
            }

            case JsonObject obj:
            {
                var redacted = false;
                if ((inAttachments || IsBlobAttachment(obj))
                    && FindPropertyName(obj, "data") is { } dataName
                    && obj[dataName] is JsonValue dataValue
                    && dataValue.TryGetValue<string>(out var data))
                {
                    obj[dataName] = $"[redacted base64 image data, {data.Length} characters]";
                    redacted = true;
                }

                foreach (var child in obj)
                {
                    redacted |= RedactBlobAttachmentData(
                        child.Value,
                        string.Equals(child.Key, "attachments", StringComparison.OrdinalIgnoreCase));
                }

                return redacted;
            }

            default:
                return false;
        }
    }

    private static bool IsBlobAttachment(JsonObject obj)
    {
        return FindPropertyName(obj, "type") is { } typeName
               && obj[typeName] is JsonValue typeValue
               && typeValue.TryGetValue<string>(out var type)
               && string.Equals(type, "blob", StringComparison.Ordinal);
    }

    private static string? FindPropertyName(JsonObject obj, string name)
    {
        return obj
            .Select(static entry => entry.Key)
            .FirstOrDefault(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));
    }

    private static MessageOptions BuildMessageOptions(CopilotSdkRequest request)
    {
        return new MessageOptions
        {
            Prompt = request.Prompt,
            Attachments = BuildAttachments(request.Images)
        };
    }

    // A steer is sent with the immediate mode into the running turn: no abort and no second turn. Without images it carries
    // no attachment field.
    private static MessageOptions BuildSteerMessageOptions(string text, IReadOnlyList<CopilotImageAttachment> images)
    {
        return new MessageOptions
        {
            Prompt = text,
            Mode = "immediate",
            Attachments = BuildAttachments(images)
        };
    }

    // Images travel on the send that carries them, as inline blobs. The base64 string exists only for this call.
    private static List<Attachment>? BuildAttachments(IReadOnlyList<CopilotImageAttachment>? images)
    {
        if (images is null or { Count: 0 })
        {
            return null;
        }

        return images
            .Select(static image => (Attachment)new AttachmentBlob
            {
                Data = Convert.ToBase64String(image.Data.Span),
                MimeType = image.MediaType,
                DisplayName = image.FileName ?? "image"
            })
            .ToList();
    }

    internal sealed record SessionEventDispatchResult(bool SawDelta, IReadOnlyList<CopilotSdkStreamEvent> Events);

    private sealed class PooledCopilotSdkRuntime(
        ICopilotSdkClient client,
        ICopilotSdkSession session,
        CopilotSdkStreamEvent lifecycleEvent,
        CopilotPendingQuestions? pendingQuestions,
        TimeSpan idleWatchdogInterval,
        OwnedCopilotCli? ownedCli = null) : ICopilotSdkRuntime
    {
        private bool _lifecycleEventSent;
        private Task? _shutdownTask;

        public string SessionId => session.SessionId;

        public async IAsyncEnumerable<CopilotSdkStreamEvent> SendPromptAsync(
            CopilotSdkRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var eventData in StreamProducedEventsAsync(async (writer, streamCancellationToken) =>
            {
                var terminalEventWritten = 0;
                var sawDelta = false;
                var sourceTracker = new CopilotEventSourceTracker();
                var fusionTracker = new CopilotFusionTurnTracker();
                var lastEventUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
                using var requestCancellationTokenSource =
                    CancellationTokenSource.CreateLinkedTokenSource(streamCancellationToken);
                using var idleWatchdogCancellationTokenSource =
                    CancellationTokenSource.CreateLinkedTokenSource(streamCancellationToken);
                var forcedShutdownSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                void RecordProgress()
                {
                    Interlocked.Exchange(ref lastEventUtcTicks, DateTimeOffset.UtcNow.UtcTicks);
                }

                bool TryWriteTerminal(CopilotSdkStreamEvent terminalEvent)
                {
                    if (Interlocked.Exchange(ref terminalEventWritten, 1) != 0)
                    {
                        return false;
                    }

                    // Unconfirmed steers are settled before the terminal event, so their outcomes come before the run ends.
                    request.Steering?.Close();
                    RecordProgress();
                    writer.TryWrite(terminalEvent);
                    return true;
                }

                if (!_lifecycleEventSent)
                {
                    _lifecycleEventSent = true;
                    writer.TryWrite(lifecycleEvent);
                    RecordProgress();
                }

                // Questions are written to the same stream, in the order they arrive, and close the idle clock when they end.
                pendingQuestions?.Attach(writer, RecordProgress);

                using var subscription = session.On(evt =>
                {
                    // The echo of a steer is the user message with its text. The event is still dispatched below as before.
                    if (evt is UserMessageEvent userMessage)
                    {
                        request.Steering?.ObserveUserMessage(userMessage.Data?.Content);
                    }

                    var dispatchResult = DispatchSessionEvent(evt, sawDelta, pendingQuestions, sourceTracker, fusionTracker);
                    sawDelta = dispatchResult.SawDelta;

                    foreach (var mappedEvent in dispatchResult.Events)
                    {
                        var normalizedEvent = mappedEvent.SessionId is null || mappedEvent.RequestedSessionId is null
                            ? mappedEvent with
                            {
                                SessionId = mappedEvent.SessionId ?? SessionId,
                                RequestedSessionId = mappedEvent.RequestedSessionId ?? request.SessionId
                            }
                            : mappedEvent;

                        if (normalizedEvent.Type == CopilotSdkStreamEventType.Error)
                        {
                            // Unconfirmed steers are settled before the error ends the run.
                            request.Steering?.Close();
                            Interlocked.Exchange(ref terminalEventWritten, 1);
                        }

                        RecordProgress();
                        writer.TryWrite(normalizedEvent);
                    }
                });

                // With a user-input handler the SDK waits without a limit; the request deadline is enforced by the watchdog so
                // that time spent waiting for an answer does not count against it.
                Func<Task> startTurn = () => session.SendAndWaitAsync(
                    BuildMessageOptions(request),
                    pendingQuestions is null ? request.Timeout : Timeout.InfiniteTimeSpan,
                    requestCancellationTokenSource.Token);

                // A steer is accepted only through the steering run, which starts the turn under its own gate and is closed before
                // the terminal event. Without steering the turn starts exactly as before.
                var sendTask = request.Steering is { } steering
                    ? steering.Start(
                        (text, images, steerCancellation) => session.SendAsync(BuildSteerMessageOptions(text, images), steerCancellation),
                        startTurn)
                    : startTurn();

                var idleWatchdogTask = StartIdleWatchdogAsync(
                    request,
                    () => new DateTimeOffset(Interlocked.Read(ref lastEventUtcTicks), TimeSpan.Zero),
                    requestCancellationTokenSource,
                    sendTask,
                    forcedShutdownSignal,
                    TryWriteTerminal,
                    pendingQuestions,
                    idleWatchdogInterval,
                    idleWatchdogCancellationTokenSource.Token);

                try
                {
                    var completedTask = await Task.WhenAny(sendTask, forcedShutdownSignal.Task);
                    if (ReferenceEquals(completedTask, forcedShutdownSignal.Task))
                    {
                        return;
                    }

                    await sendTask;
                }
                catch (OperationCanceledException) when (streamCancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException) when (requestCancellationTokenSource.IsCancellationRequested)
                {
                    TryWriteTerminal(new CopilotSdkStreamEvent(
                        CopilotSdkStreamEventType.Error,
                        SessionId: SessionId,
                        ErrorMessage: NormalizeFailureMessage(
                            rawMessage: null,
                            idleTimedOut: true,
                            idleTimeout: request.IdleTimeout)));
                }
                catch (Exception ex)
                {
                    TryWriteTerminal(new CopilotSdkStreamEvent(
                        CopilotSdkStreamEventType.Error,
                        SessionId: SessionId,
                        ErrorMessage: NormalizeFailureMessage(ex.Message)));
                }
                finally
                {
                    request.Steering?.Close();
                    requestCancellationTokenSource.Cancel();
                    idleWatchdogCancellationTokenSource.Cancel();

                    try
                    {
                        await idleWatchdogTask;
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    if (Interlocked.CompareExchange(ref terminalEventWritten, 0, 0) == 0)
                    {
                        // Tool-call turns must always terminate so upstream Orleans and UI layers
                        // do not remain stuck in a running state after the SDK returns.
                        TryWriteTerminal(new CopilotSdkStreamEvent(
                            CopilotSdkStreamEventType.Completed,
                            SessionId: SessionId));
                    }
                }
            }, cancellationToken))
            {
                yield return eventData;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await ShutdownTransportAsync();
        }

        private Task ShutdownTransportAsync()
        {
            var existing = Volatile.Read(ref _shutdownTask);
            if (existing != null)
            {
                return existing;
            }

            var created = ShutdownTransportCoreAsync();
            var prior = Interlocked.CompareExchange(ref _shutdownTask, created, null);
            return prior ?? created;
        }

        private async Task ShutdownTransportCoreAsync()
        {
            // Pending callbacks return first, so the session can be disposed without waiting for an answer.
            pendingQuestions?.Dispose();

            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            try
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            // The CLI this runtime started is stopped after its client has disconnected from it.
            if (ownedCli is not null)
            {
                try
                {
                    await ownedCli.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private async Task StartIdleWatchdogAsync(
            CopilotSdkRequest request,
            Func<DateTimeOffset> getLastEventUtc,
            CancellationTokenSource requestCancellationTokenSource,
            Task sendTask,
            TaskCompletionSource<bool> forcedShutdownSignal,
            Func<CopilotSdkStreamEvent, bool> tryWriteTerminal,
            CopilotPendingQuestions? pendingQuestions,
            TimeSpan watchdogInterval,
            CancellationToken cancellationToken)
        {
            using var watchdogTimer = new PeriodicTimer(watchdogInterval);
            var requestStartedTimestamp = Stopwatch.GetTimestamp();

            try
            {
                while (await watchdogTimer.WaitForNextTickAsync(cancellationToken))
                {
                    if (sendTask.IsCompleted ||
                        requestCancellationTokenSource.IsCancellationRequested ||
                        cancellationToken.IsCancellationRequested)
                    {
                        return;
                    }

                    // A pending question pauses both the idle clock and the request deadline. The idle clock restarts
                    // when the last question closes, because the closing records progress.
                    if (pendingQuestions is { PendingCount: > 0 })
                    {
                        continue;
                    }

                    string errorMessage;
                    if (pendingQuestions is not null &&
                        Stopwatch.GetElapsedTime(requestStartedTimestamp) - pendingQuestions.PausedDuration >= request.Timeout)
                    {
                        errorMessage = $"[request_timeout] GitHub Copilot request exceeded {request.Timeout.TotalSeconds:0} seconds, not counting time spent waiting for an answer.";
                    }
                    else
                    {
                        var idleFor = DateTimeOffset.UtcNow - getLastEventUtc();
                        if (idleFor < request.IdleTimeout)
                        {
                            continue;
                        }

                        errorMessage = NormalizeFailureMessage(
                            rawMessage: null,
                            idleTimedOut: true,
                            idleTimeout: request.IdleTimeout);
                    }

                    tryWriteTerminal(new CopilotSdkStreamEvent(
                        CopilotSdkStreamEventType.Error,
                        SessionId: SessionId,
                        ErrorMessage: errorMessage));

                    requestCancellationTokenSource.Cancel();

                    var graceCompletedTask = await Task.WhenAny(
                        sendTask,
                        Task.Delay(IdleCancellationGracePeriod, cancellationToken));

                    if (!ReferenceEquals(graceCompletedTask, sendTask))
                    {
                        await ShutdownTransportAsync();
                        forcedShutdownSignal.TrySetResult(true);
                    }

                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
        }
    }
}
