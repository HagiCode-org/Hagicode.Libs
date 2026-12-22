using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Execution;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Resolves the provider's executable, runs the probe under a time limit, and turns failures into a snapshot status.
/// </summary>
internal abstract class ProviderQuotaProbeBase : IProviderQuotaProbe
{
    /// <summary>The default time limit of one probe. Claude Code also runs the user's hooks before <c>/usage</c>.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly CliExecutableResolver _executableResolver;
    private readonly IRuntimeEnvironmentResolver? _runtimeEnvironmentResolver;
    private readonly TimeProvider _timeProvider;

    protected ProviderQuotaProbeBase(
        CliExecutableResolver executableResolver,
        IRuntimeEnvironmentResolver? runtimeEnvironmentResolver,
        TimeSpan? timeout,
        TimeProvider? timeProvider)
    {
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
        _runtimeEnvironmentResolver = runtimeEnvironmentResolver;
        _timeProvider = timeProvider ?? TimeProvider.System;
        Timeout = timeout ?? DefaultTimeout;
    }

    /// <inheritdoc />
    public abstract string ProviderName { get; }

    /// <summary>Gets the time limit of one probe.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>Gets the install-registry key, such as <c>ClaudeCode</c>.</summary>
    protected abstract string ExecutableProviderKey { get; }

    /// <summary>Gets the executable names to look for, in order.</summary>
    protected abstract IReadOnlyList<string> ExecutableCandidates { get; }

    /// <summary>Gets the command or call the probe makes, for <see cref="ProviderQuotaSnapshot.Source" />.</summary>
    protected abstract string Source { get; }

    /// <summary>
    /// Gets the directory the CLI runs in. The temporary directory keeps project settings and project hooks of the host's
    /// working directory out of the probe.
    /// </summary>
    protected static string WorkingDirectory => Path.GetTempPath();

    /// <inheritdoc />
    public async Task<ProviderQuotaSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ProviderQuotaSnapshot snapshot;
        try
        {
            var environment = _runtimeEnvironmentResolver is null
                ? new Dictionary<string, string?>(StringComparer.Ordinal)
                : await _runtimeEnvironmentResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
            var executablePath = SelectExecutable(
                _executableResolver.ResolveProviderExecutable(ExecutableProviderKey, ExecutableCandidates, environment));
            if (executablePath is null)
            {
                snapshot = QuotaText.Status(
                    ProviderName,
                    ProviderQuotaStatus.ExecutableNotFound,
                    $"No executable named {string.Join(" or ", ExecutableCandidates)} was found.");
            }
            else
            {
                using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutSource.CancelAfter(Timeout);
                try
                {
                    snapshot = await ProbeCoreAsync(executablePath, environment, timeoutSource.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    snapshot = TimedOut();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var message = InnermostMessage(exception);
            snapshot = QuotaText.Status(
                ProviderName,
                QuotaText.LooksSignedOut(message) ? ProviderQuotaStatus.NotSignedIn : ProviderQuotaStatus.Failed,
                message);
        }

        return snapshot with
        {
            Source = string.IsNullOrEmpty(snapshot.Source) ? Source : snapshot.Source,
            CapturedAtUtc = _timeProvider.GetUtcNow()
        };
    }

    /// <summary>Reads the quota with the resolved executable. Throwing reports <see cref="ProviderQuotaStatus.Failed" />.</summary>
    protected abstract Task<ProviderQuotaSnapshot> ProbeCoreAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken cancellationToken);

    /// <summary>Picks the executable from the lookup. Copilot prefers its shim over the native binary.</summary>
    protected virtual string? SelectExecutable(CliExecutableLookupResult lookup) => lookup.ResolvedPath;

    protected ProviderQuotaSnapshot TimedOut()
        => QuotaText.Status(ProviderName, ProviderQuotaStatus.TimedOut, $"{Source} did not answer within {Timeout.TotalSeconds:0} seconds.");

    private static string InnermostMessage(Exception exception)
    {
        var current = exception;
        while (current is AggregateException { InnerException: { } inner })
        {
            current = inner;
        }

        return current.Message;
    }
}

/// <summary>
/// A probe that runs one CLI command and reads its output.
/// </summary>
internal abstract class CliCommandQuotaProbe : ProviderQuotaProbeBase
{
    private readonly ICliExecutionFacade _executionFacade;

    protected CliCommandQuotaProbe(
        CliExecutableResolver executableResolver,
        ICliExecutionFacade executionFacade,
        IRuntimeEnvironmentResolver? runtimeEnvironmentResolver,
        TimeSpan? timeout,
        TimeProvider? timeProvider)
        : base(executableResolver, runtimeEnvironmentResolver, timeout, timeProvider)
    {
        _executionFacade = executionFacade ?? throw new ArgumentNullException(nameof(executionFacade));
    }

    /// <summary>Gets the command's arguments.</summary>
    protected abstract IReadOnlyList<string> Arguments { get; }

    /// <summary>Reads the command's output.</summary>
    protected abstract ProviderQuotaSnapshot Parse(CliExecutionResult result);

    /// <summary>
    /// Adds what the command does not print to the parsed snapshot. Claude Code reads its limit resets here.
    /// </summary>
    protected virtual Task<ProviderQuotaSnapshot> CompleteAsync(
        ProviderQuotaSnapshot snapshot,
        CliExecutionResult result,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken cancellationToken)
        => Task.FromResult(snapshot);

    protected sealed override async Task<ProviderQuotaSnapshot> ProbeCoreAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken cancellationToken)
    {
        // The facade resolves the runtime environment itself; the probe passes no overrides.
        var result = await _executionFacade.ExecuteAsync(
            new CliExecutionRequest
            {
                ExecutablePath = executablePath,
                Arguments = Arguments,
                WorkingDirectory = WorkingDirectory,
                Timeout = Timeout,
                ApplyResourceLimits = false
            },
            cancellationToken).ConfigureAwait(false);

        return result.Status switch
        {
            CliExecutionStatus.TimedOut => TimedOut(),
            CliExecutionStatus.Cancelled => throw new OperationCanceledException(cancellationToken),
            CliExecutionStatus.Rejected => QuotaText.Status(
                ProviderName,
                ProviderQuotaStatus.Failed,
                result.Diagnostics.FirstOrDefault()?.Message ?? $"The execution policy rejected {result.CommandPreview}."),
            _ => await CompleteAsync(Parse(result), result, environment, cancellationToken).ConfigureAwait(false)
        };
    }
}
