using System.Runtime.CompilerServices;
using System.Text.Json;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using Microsoft.Copilot;

namespace HagiCode.Libs.Providers.Copilot;

/// <summary>
/// Implements GitHub Copilot integration through the SDK-managed Copilot session path.
/// </summary>
public class CopilotProvider : ICliProvider<CopilotOptions>, ICopilotModelCapabilityReader, ICopilotFusionCompatibilityPreflight
{
    private static readonly string[] DefaultExecutableCandidates = ["copilot"];

    // ListModels does not start a session, so this text is never sent. BuildSdkRequest only requires a non-empty prompt.
    private const string CapabilityReadPlaceholderPrompt = "Copilot model capability read; no prompt is sent.";

    private readonly CliExecutableResolver _executableResolver;
    private readonly CliProcessManager _processManager;
    private readonly ICopilotSdkGateway _gateway;
    private readonly IRuntimeEnvironmentResolver? _runtimeEnvironmentResolver;

    /// <summary>
    /// Initializes a new instance of the <see cref="CopilotProvider" /> class.
    /// </summary>
    /// <param name="executableResolver">The executable resolver.</param>
    /// <param name="processManager">The process manager used for version probing.</param>
    /// <param name="runtimeEnvironmentResolver">The optional runtime environment resolver.</param>
    public CopilotProvider(
        CliExecutableResolver executableResolver,
        CliProcessManager processManager,
        IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null)
        : this(executableResolver, processManager, new GitHubCopilotSdkGateway(processManager), runtimeEnvironmentResolver)
    {
    }

    internal CopilotProvider(
        CliExecutableResolver executableResolver,
        CliProcessManager processManager,
        ICopilotSdkGateway gateway,
        IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null)
    {
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
        _processManager = processManager ?? throw new ArgumentNullException(nameof(processManager));
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        _runtimeEnvironmentResolver = runtimeEnvironmentResolver;
    }

    /// <inheritdoc />
    public string Name => "copilot";

    /// <inheritdoc />
    public bool IsAvailable => ResolvePreferredDiscoveredExecutablePath(environmentVariables: null) is not null;

    /// <inheritdoc />
    public async IAsyncEnumerable<CliMessage> ExecuteAsync(
        CopilotOptions options,
        string prompt,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);

        var runtimeEnvironment = await ResolveRuntimeEnvironmentAsync(cancellationToken);
        var executablePath = ResolveExecutablePath(options, runtimeEnvironment)
            ?? throw new FileNotFoundException(CliExecutableNotFoundMessage.Describe(
                "Unable to locate a Copilot executable. Install @github/copilot and ensure the CLI or a VS Code Copilot Chat shim is on PATH.",
                "Copilot",
                _executableResolver.ResolveProviderExecutable("Copilot", DefaultExecutableCandidates, runtimeEnvironment)));
        var steering = options.Steering;
        var steerTurn = steering is null ? null : new CopilotSteerTurn(steering, options.SteerDeliveryTimeout);
        var sdkRequest = BuildSdkRequest(options, prompt, executablePath, runtimeEnvironment, steerTurn);
        await EnsureFusionExecutionCompatibleAsync(sdkRequest, cancellationToken).ConfigureAwait(false);

        // The handle is attached only while this iterator runs. The finally detaches it however the run ends, so a steer
        // sent later finds nothing to write to.
        steering?.Attach(steerTurn!.SteerAsync);
        try
        {
            foreach (var diagnostic in CopilotCliCompatibility.BuildCliArgs(options).Diagnostics)
            {
                yield return CreateDiagnosticMessage(diagnostic);
            }

            await foreach (var eventData in _gateway.SendPromptAsync(sdkRequest, cancellationToken).ConfigureAwait(false))
            {
                var mappedMessage = MapEvent(eventData);
                if (mappedMessage is null)
                {
                    continue;
                }

                yield return mappedMessage;
                if (IsTerminalMessage(mappedMessage.Type))
                {
                    yield break;
                }
            }
        }
        finally
        {
            if (steering is not null)
            {
                steerTurn!.Close();
                steering.Detach();
            }
        }
    }

    /// <inheritdoc />
    public async Task<CliProviderTestResult> PingAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var runtimeEnvironment = await ResolveRuntimeEnvironmentAsync(cancellationToken);
            var executablePath = ResolvePreferredDiscoveredExecutablePath(runtimeEnvironment);
            if (executablePath is null)
            {
                return new CliProviderTestResult
                {
                    ProviderName = Name,
                    Success = false,
                    ErrorMessage = "No Copilot executable was found. Install @github/copilot or set CopilotOptions.ExecutablePath to a resolvable CLI path."
                };
            }

            var version = await TryGetVersionAsync(executablePath, runtimeEnvironment, cancellationToken);
            if (version is not null)
            {
                return new CliProviderTestResult
                {
                    ProviderName = Name,
                    Success = true,
                    Version = version
                };
            }

            return new CliProviderTestResult
            {
                ProviderName = Name,
                Success = false,
                ErrorMessage = "Copilot executable was found, but the SDK startup path could not confirm readiness because version probing failed. Run 'copilot --version' manually to inspect the installation."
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

    internal virtual CopilotSdkRequest BuildSdkRequest(
        CopilotOptions options,
        string prompt,
        string executablePath,
        IReadOnlyDictionary<string, string?> runtimeEnvironment,
        CopilotSteerTurn? steering = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(runtimeEnvironment);

        ValidateOptions(options);
        var cliArgResult = CopilotCliCompatibility.BuildCliArgs(options);

        return new CopilotSdkRequest(
            Prompt: prompt,
            Model: options.Model,
            WorkingDirectory: options.WorkingDirectory,
            SessionId: ArgumentValueNormalizer.NormalizeOptionalValue(options.SessionId),
            CliPath: executablePath,
            CliUrl: options.CliUrl,
            GitHubToken: options.AuthSource == CopilotAuthSource.GitHubToken ? options.GitHubToken : null,
            UseLoggedInUser: options.AuthSource != CopilotAuthSource.GitHubToken,
            Timeout: options.Timeout,
            IdleTimeout: options.IdleTimeout,
            StartupTimeout: options.StartupTimeout,
            CliArgs: cliArgResult.CliArgs,
            EnvironmentVariables: BuildEnvironmentVariables(options, runtimeEnvironment),
            UserInputHandler: options.UserInputHandler,
            QuestionTimeout: options.QuestionTimeout,
            Images: options.Images,
            Steering: steering,
            FusionTier: options.FusionTier,
            FusionTierIsExplicitlyUnset: options.FusionTierIsExplicitlyUnset
                && string.Equals(options.Model, "fusion", StringComparison.OrdinalIgnoreCase),
            OwnerSessionId: OwnedCopilotCli.OwnerSessionIdOf(runtimeEnvironment));
    }

    internal virtual IReadOnlyDictionary<string, string?> BuildEnvironmentVariables(
        CopilotOptions options,
        IReadOnlyDictionary<string, string?> runtimeEnvironment)
    {
        var environment = new Dictionary<string, string?>(runtimeEnvironment, StringComparer.Ordinal)
        {
            ["COPILOT_INTERNAL_ORIGINATOR_OVERRIDE"] = "hagicode_libs_csharp"
        };

        foreach (var entry in options.EnvironmentVariables)
        {
            environment[entry.Key] = entry.Value;
        }

        return environment;
    }

    internal virtual string? ResolveExecutablePath(
        CopilotOptions options,
        IReadOnlyDictionary<string, string?> runtimeEnvironment)
    {
        if (!string.IsNullOrWhiteSpace(options.ExecutablePath))
        {
            return CopilotExecutablePathPolicy.SelectPreferredPath(
                _executableResolver.ResolveExecutablePaths(options.ExecutablePath, runtimeEnvironment));
        }

        return ResolvePreferredDiscoveredExecutablePath(runtimeEnvironment);
    }

    private string? ResolvePreferredDiscoveredExecutablePath(
        IReadOnlyDictionary<string, string?>? environmentVariables)
    {
        // The registry policy decides which installs are accepted (on Windows only a native executable). The shim preference then picks among them.
        var lookup = _executableResolver.ResolveProviderExecutable("Copilot", DefaultExecutableCandidates, environmentVariables);
        return CopilotExecutablePathPolicy.SelectPreferredPath(lookup.AcceptedPaths);
    }

    private static void ValidateOptions(CopilotOptions options)
    {
        if (options.AuthSource == CopilotAuthSource.GitHubToken && string.IsNullOrWhiteSpace(options.GitHubToken))
        {
            throw new InvalidOperationException("CopilotOptions.GitHubToken is required when AuthSource is GitHubToken.");
        }

        if (options.Timeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("CopilotOptions.Timeout must be greater than zero.");
        }

        if (options.StartupTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("CopilotOptions.StartupTimeout must be greater than zero.");
        }

        if (options.IdleTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("CopilotOptions.IdleTimeout must be greater than zero.");
        }

        if (options.FusionTier is { } fusionTier && !Enum.IsDefined(fusionTier))
        {
            throw new InvalidOperationException("CopilotOptions.FusionTier must be Standard, High, or Max.");
        }

        if (options.FusionTier is not null && options.FusionTierIsExplicitlyUnset)
        {
            throw new InvalidOperationException("CopilotOptions cannot set a Fusion tier and explicitly unset it together.");
        }

        if (options.FusionTier is not null && !CopilotFusionCompatibility.IsFusionModel(options.Model))
        {
            throw new InvalidOperationException(
                $"CopilotOptions.FusionTier requires Model 'fusion' but Model is '{options.Model ?? "unspecified"}'. " +
                "A concrete Fusion tier is not silently dropped for a single model.");
        }

        if (options.SteerDeliveryTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("CopilotOptions.SteerDeliveryTimeout must be greater than zero.");
        }

        if (options.QuestionTimeout != Timeout.InfiniteTimeSpan && options.QuestionTimeout <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("CopilotOptions.QuestionTimeout must be greater than zero or Timeout.InfiniteTimeSpan.");
        }

        ValidateImages(options.Images);
    }

    // The messages name the position and the media type only, never the bytes.
    private static void ValidateImages(IReadOnlyList<CopilotImageAttachment> images)
    {
        for (var index = 0; index < images.Count; index++)
        {
            var image = images[index];
            if (image is null)
            {
                throw new InvalidOperationException($"CopilotOptions.Images[{index}] is null.");
            }

            if (image.Data.IsEmpty)
            {
                throw new InvalidOperationException($"CopilotOptions.Images[{index}] has no data.");
            }

            if (string.IsNullOrWhiteSpace(image.MediaType) || !image.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"CopilotOptions.Images[{index}] has media type '{image.MediaType}', which is not an image media type.");
            }
        }
    }

    /// <inheritdoc />
    public async Task<CopilotModelImageCapability?> GetImageCapabilityAsync(
        CopilotOptions options,
        string? model,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }

        try
        {
            var runtimeEnvironment = await ResolveRuntimeEnvironmentAsync(cancellationToken).ConfigureAwait(false);
            var executablePath = ResolveExecutablePath(options, runtimeEnvironment);
            if (executablePath is null)
            {
                return null;
            }

            var request = BuildSdkRequest(
                options with { Model = model, Images = [] },
                CapabilityReadPlaceholderPrompt,
                executablePath,
                runtimeEnvironment);
            var models = await _gateway.ListModelsAsync(request, cancellationToken).ConfigureAwait(false);
            return MapImageCapability(models, model);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static CopilotModelImageCapability? MapImageCapability(IReadOnlyList<CopilotSdkModelInfo> models, string model)
    {
        var entry = models.FirstOrDefault(candidate => string.Equals(candidate.Id, model, StringComparison.Ordinal));
        if (entry?.SupportsVision is not { } supportsVision)
        {
            return null;
        }

        if (!supportsVision)
        {
            return new CopilotModelImageCapability(SupportsVision: false);
        }

        return new CopilotModelImageCapability(
            SupportsVision: true,
            MaxPromptImages: PositiveOrNull(entry.MaxPromptImages),
            MaxPromptImageSize: PositiveOrNull(entry.MaxPromptImageSize),
            SupportedMediaTypes: entry.SupportedMediaTypes is { Count: > 0 } mediaTypes ? mediaTypes : null);
    }

    private static int? PositiveOrNull(long? value) => value is > 0 ? (int)Math.Min(value.Value, int.MaxValue) : null;

    private async Task<IReadOnlyDictionary<string, string?>> ResolveRuntimeEnvironmentAsync(CancellationToken cancellationToken)
    {
        if (_runtimeEnvironmentResolver is null)
        {
            return new Dictionary<string, string?>();
        }

        return await _runtimeEnvironmentResolver.ResolveAsync(cancellationToken);
    }

    private async Task<string?> TryGetVersionAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> runtimeEnvironment,
        CancellationToken cancellationToken)
    {
        foreach (var arguments in new[]
                 {
                     new[] { "version" },
                     new[] { "--version" },
                     new[] { "-v" }
                 })
        {
            var result = await _processManager.ExecuteAsync(
                new ProcessStartContext
                {
                    ExecutablePath = executablePath,
                    Arguments = arguments,
                    EnvironmentVariables = runtimeEnvironment,
                    Timeout = TimeSpan.FromSeconds(15),
                    ApplyResourceLimits = false
                },
                cancellationToken);

            if (result.ExitCode == 0)
            {
                var version = result.StandardOutput.Trim();
                if (!string.IsNullOrWhiteSpace(version))
                {
                    return version;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Decides whether a Fusion request may reach the SDK. Probes only the executable the SDK will launch, and throws
    /// before any session create, restore or prompt send unless the outcome is supported.
    /// </summary>
    private async Task EnsureFusionExecutionCompatibleAsync(CopilotSdkRequest sdkRequest, CancellationToken cancellationToken)
    {
        if (!CopilotFusionCompatibility.IsFusionModel(sdkRequest.Model)
            && sdkRequest.FusionTier is null)
        {
            return;
        }

        // Concrete tiers with a non-Fusion model, undefined tiers and explicit-unset conflicts are rejected by ValidateOptions.
        var cliVersion = await TryProbeCliVersionForFusionAsync(sdkRequest, cancellationToken).ConfigureAwait(false);
        var cliSupportsTier = await TryProbeCliFusionTierForFusionAsync(sdkRequest, cancellationToken).ConfigureAwait(false);
        var operation = sdkRequest.FusionTierIsExplicitlyUnset
            ? CopilotFusionOperation.Reset
            : string.IsNullOrWhiteSpace(sdkRequest.SessionId)
                ? CopilotFusionOperation.Create
                : CopilotFusionOperation.Restore;
        var compatibility = CopilotFusionCompatibility.Evaluate(
            sdkRequest.CliPath,
            cliVersion,
            cliSupportsTier,
            CopilotFusionCompatibility.GetSdkVersion(),
            CopilotFusionCompatibility.HasTypedFusionTierApi,
            CopilotFusionCompatibility.GatewayMapsTypedFusionTier,
            sdkRequest.Model,
            sdkRequest.FusionTier,
            operation,
            officialDefaultVerified: true,
            resetSupported: false);
        if (compatibility.Status != CopilotFusionCompatibilityStatus.Supported)
        {
            throw new CopilotFusionCompatibilityException(compatibility.Message);
        }
    }

    /// <inheritdoc />
    public async Task<CopilotFusionPreflightResult> CheckFusionCompatibilityAsync(
        CopilotOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var runtimeEnvironment = await ResolveRuntimeEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        var executablePath = ResolveExecutablePath(options, runtimeEnvironment);
        if (executablePath is null)
        {
            return new CopilotFusionPreflightResult(
                CopilotFusionPreflightStatus.NotChecked,
                "No Copilot executable was found, so the Fusion compatibility check could not run.");
        }

        // Same decision as ExecuteAsync: the request is built for the resolved executable and runs the same gate, with no session or send.
        var sdkRequest = BuildSdkRequest(options, CapabilityReadPlaceholderPrompt, executablePath, runtimeEnvironment);
        try
        {
            await EnsureFusionExecutionCompatibleAsync(sdkRequest, cancellationToken).ConfigureAwait(false);
            return new CopilotFusionPreflightResult(CopilotFusionPreflightStatus.Supported, null);
        }
        catch (CopilotFusionCompatibilityException exception)
        {
            return new CopilotFusionPreflightResult(CopilotFusionPreflightStatus.Blocked, exception.Message);
        }
    }

    // A probe that cannot run leaves its fact unknown; it never becomes a support claim.
    private async Task<string?> TryProbeCliVersionForFusionAsync(CopilotSdkRequest sdkRequest, CancellationToken cancellationToken)
    {
        try
        {
            return await TryGetVersionAsync(sdkRequest.CliPath, sdkRequest.EnvironmentVariables, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<bool?> TryProbeCliFusionTierForFusionAsync(CopilotSdkRequest sdkRequest, CancellationToken cancellationToken)
    {
        try
        {
            return await TryGetCliFusionTierSupportAsync(sdkRequest.CliPath, sdkRequest.EnvironmentVariables, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<bool?> TryGetCliFusionTierSupportAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> environmentVariables,
        CancellationToken cancellationToken)
    {
        var result = await _processManager.ExecuteAsync(
            new ProcessStartContext
            {
                ExecutablePath = executablePath,
                Arguments = ["--help"],
                EnvironmentVariables = environmentVariables,
                Timeout = TimeSpan.FromSeconds(15),
                ApplyResourceLimits = false
            },
            cancellationToken).ConfigureAwait(false);

        if (result.ExitCode != 0)
        {
            return null;
        }

        if ((result.StandardOutput + Environment.NewLine + result.StandardError).Contains("--fusion-tier", StringComparison.Ordinal))
        {
            return true;
        }

        // Some releases hide Fusion from help but validate its flag before starting any session.
        var validation = await _processManager.ExecuteAsync(
            new ProcessStartContext
            {
                ExecutablePath = executablePath,
                Arguments = ["--fusion-tier", "__hagicode_invalid_tier__"],
                EnvironmentVariables = environmentVariables,
                Timeout = TimeSpan.FromSeconds(15),
                ApplyResourceLimits = false
            },
            cancellationToken).ConfigureAwait(false);
        var output = validation.StandardOutput + Environment.NewLine + validation.StandardError;
        if (validation.ExitCode != 0
            && output.Contains("invalid value '__hagicode_invalid_tier__' for '--fusion-tier", StringComparison.Ordinal)
            && output.Contains("standard, high, max", StringComparison.Ordinal))
        {
            return true;
        }

        return validation.ExitCode != 0 && output.Contains("--fusion-tier", StringComparison.Ordinal)
            && (output.Contains("unknown option", StringComparison.OrdinalIgnoreCase)
                || output.Contains("unexpected argument", StringComparison.OrdinalIgnoreCase))
            ? false
            : null;
    }

    private static CliMessage? MapEvent(CopilotSdkStreamEvent eventData)
    {
        var sessionId = eventData.SessionId;
        var requestedSessionId = eventData.RequestedSessionId;

        return eventData.Type switch
        {
            CopilotSdkStreamEventType.SessionStarted =>
                CreateMessage("session.started", new Dictionary<string, object?>
                {
                    ["type"] = "session.started",
                    ["session_id"] = sessionId,
                    ["requested_session_id"] = requestedSessionId
                }),
            CopilotSdkStreamEventType.SessionResumed =>
                CreateMessage("session.resumed", new Dictionary<string, object?>
                {
                    ["type"] = "session.resumed",
                    ["session_id"] = sessionId,
                    ["requested_session_id"] = requestedSessionId
                }),
            CopilotSdkStreamEventType.SessionReused =>
                CreateMessage("session.reused", new Dictionary<string, object?>
                {
                    ["type"] = "session.reused",
                    ["session_id"] = sessionId,
                    ["requested_session_id"] = requestedSessionId,
                    ["reuse_key"] = requestedSessionId ?? sessionId
                }),
            CopilotSdkStreamEventType.TextDelta when !string.IsNullOrEmpty(eventData.Content) =>
                CreateAssistantMessage(eventData, isAuthoritativeSnapshot: false),
            CopilotSdkStreamEventType.AssistantSnapshot when !string.IsNullOrEmpty(eventData.Content) =>
                CreateAssistantMessage(eventData, isAuthoritativeSnapshot: true),
            CopilotSdkStreamEventType.ReasoningDelta when !string.IsNullOrEmpty(eventData.Content) =>
                CreateMessage("reasoning", new Dictionary<string, object?>
                {
                    ["type"] = "reasoning",
                    ["session_id"] = sessionId,
                    ["text"] = eventData.Content,
                    ["reasoning_id"] = eventData.ReasoningId,
                    ["is_authoritative_replay"] = eventData.IsAuthoritativeReasoningReplay,
                    ["parent_tool_use_id"] = eventData.ParentToolUseId,
                    ["source_tracked"] = eventData.SourceTracked
                }),
            CopilotSdkStreamEventType.StreamingDelta when eventData.TotalResponseSizeBytes.HasValue =>
                CreateMessage("streaming.delta", new Dictionary<string, object?>
                {
                    ["type"] = "streaming.delta",
                    ["session_id"] = sessionId,
                    ["total_response_size_bytes"] = eventData.TotalResponseSizeBytes.Value,
                    ["parent_tool_use_id"] = eventData.ParentToolUseId,
                    ["source_tracked"] = eventData.SourceTracked
                }),
            CopilotSdkStreamEventType.ToolExecutionStart =>
                CreateMessage("tool.started", new Dictionary<string, object?>
                {
                    ["type"] = "tool.started",
                    ["session_id"] = sessionId,
                    ["tool_name"] = eventData.ToolName,
                    ["tool_call_id"] = eventData.ToolCallId,
                    ["arguments"] = eventData.ToolArguments,
                    ["parent_tool_use_id"] = eventData.ParentToolUseId,
                    ["source_tracked"] = eventData.SourceTracked
                }),
            CopilotSdkStreamEventType.ToolExecutionEnd =>
                CreateMessage("tool.completed", new Dictionary<string, object?>
                {
                    ["type"] = "tool.completed",
                    ["session_id"] = sessionId,
                    ["tool_name"] = eventData.ToolName,
                    ["tool_call_id"] = eventData.ToolCallId,
                    ["text"] = eventData.Content,
                    ["images"] = eventData.ToolImages?.Select(static image => new { type = "image", data = image.Data, mimeType = image.MimeType }).ToArray(),
                    ["parent_tool_use_id"] = eventData.ParentToolUseId,
                    ["source_tracked"] = eventData.SourceTracked,
                    ["failed"] = eventData.ToolSucceeded is false
                        || (eventData.ToolSucceeded is null && LooksLikeToolFailure(eventData.Content))
                }),
            CopilotSdkStreamEventType.Error =>
                CreateMessage("error", new Dictionary<string, object?>
                {
                    ["type"] = "error",
                    ["session_id"] = sessionId,
                    ["message"] = eventData.ErrorMessage ?? "GitHub Copilot stream failed."
                }),
            CopilotSdkStreamEventType.Completed =>
                CreateMessage("result", new Dictionary<string, object?>
                {
                    ["type"] = "result",
                    ["session_id"] = sessionId,
                    ["status"] = "completed"
                }),
            CopilotSdkStreamEventType.RawEvent =>
                CreateMessage("event.raw", new Dictionary<string, object?>
                {
                    ["type"] = "event.raw",
                    ["session_id"] = sessionId,
                    ["raw_event_type"] = eventData.RawEventType,
                    ["text"] = eventData.Content
                }),
            CopilotSdkStreamEventType.QuestionRequested when eventData.QuestionId is not null =>
                CreateMessage(CopilotUserInputRequest.MessageType, new Dictionary<string, object?>
                {
                    ["type"] = CopilotUserInputRequest.MessageType,
                    ["session_id"] = sessionId,
                    ["request_id"] = eventData.QuestionId,
                    ["question"] = eventData.Question,
                    ["choices"] = eventData.Choices ?? [],
                    ["allow_freeform"] = eventData.AllowFreeform
                }),
            CopilotSdkStreamEventType.QuestionClosed when eventData.QuestionId is not null =>
                CreateMessage(CopilotUserInputRequest.ClosedMessageType, new Dictionary<string, object?>
                {
                    ["type"] = CopilotUserInputRequest.ClosedMessageType,
                    ["session_id"] = sessionId,
                    ["request_id"] = eventData.QuestionId
                }),
            CopilotSdkStreamEventType.Diagnostic when !string.IsNullOrEmpty(eventData.Content) =>
                CreateDiagnosticMessage(eventData.Content),
            _ => null
        };
    }

    private static bool LooksLikeToolFailure(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        return content.Contains("error", StringComparison.OrdinalIgnoreCase)
               || content.Contains("failed", StringComparison.OrdinalIgnoreCase)
               || content.Contains("exception", StringComparison.OrdinalIgnoreCase)
               || content.Contains("denied", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTerminalMessage(string type)
        => string.Equals(type, "result", StringComparison.OrdinalIgnoreCase)
           || string.Equals(type, "error", StringComparison.OrdinalIgnoreCase);

    private static CliMessage CreateAssistantMessage(
        CopilotSdkStreamEvent eventData,
        bool isAuthoritativeSnapshot)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "assistant",
            ["role"] = "assistant",
            ["session_id"] = eventData.SessionId,
            ["text"] = eventData.Content,
            ["parent_tool_use_id"] = eventData.ParentToolUseId,
            ["source_tracked"] = eventData.SourceTracked,
            ["is_authoritative_snapshot"] = isAuthoritativeSnapshot
        };

        AddIfPresent(payload, "message_id", eventData.MessageId);
        AddIfPresent(payload, "fusion_id", eventData.FusionId);
        AddIfPresent(payload, "fusion_phase_id", eventData.FusionPhaseId);
        AddIfPresent(payload, "fusion_phase_kind", eventData.FusionPhaseKind);
        AddIfPresent(payload, "fusion_commit_id", eventData.FusionCommitId);
        AddIfPresent(payload, "fusion_pattern", eventData.FusionPattern);

        return CreateMessage("assistant", payload);
    }

    private static void AddIfPresent(Dictionary<string, object?> payload, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            payload[key] = value;
        }
    }

    private static CliMessage CreateDiagnosticMessage(string message)
        => CreateMessage("diagnostic", new
        {
            type = "diagnostic",
            message
        });

    private static CliMessage CreateMessage(string type, object payload)
        => new(type, JsonSerializer.SerializeToElement(payload));
}
