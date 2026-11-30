using System.Text.Json;
using HagiCode.Libs.Core.Acp;

namespace HagiCode.Libs.Providers.OpenCode;

/// <summary>The result of asking a running OpenCode execution to take a follow-up message.</summary>
public enum OpenCodeSteerResult
{
    /// <summary>OpenCode answered that the steer was injected into the running turn. Its outcome is reported through <see cref="OpenCodeRunSteering.OutcomeObserved"/>.</summary>
    Sent,

    /// <summary>The execution has no running turn, the process reported no running turn or no prompt, or the steer failed. Nothing is reported for the steer.</summary>
    NotSteerable
}

/// <summary>The eventual result of one accepted OpenCode steer.</summary>
public enum OpenCodeSteerOutcome
{
    /// <summary>OpenCode reported the steer as injected into the running turn.</summary>
    Consumed,

    /// <summary>The turn ended, or the process exited, before the steering answer arrived.</summary>
    NotConsumed
}

/// <summary>Outcome data for one accepted OpenCode steer.</summary>
public sealed class OpenCodeSteerOutcomeEventArgs(string steerId, OpenCodeSteerOutcome outcome) : EventArgs
{
    /// <summary>Gets the caller-provided steer identity, which is also the <c>clientUserMessageId</c> sent to OpenCode.</summary>
    public string SteerId { get; } = steerId;

    /// <summary>Gets whether OpenCode injected the steer into the turn.</summary>
    public OpenCodeSteerOutcome Outcome { get; } = outcome;
}

/// <summary>Per-execution channel for steering a running OpenCode turn.</summary>
/// <remarks>
/// Create a new handle for each execution. The provider attaches it when the prompt starts and detaches it when the execution's
/// stream ends, so a steer sent earlier or later returns <see cref="OpenCodeSteerResult.NotSteerable"/> without sending anything.
/// A steer is sent with the <c>_session/steering</c> extension method and the steer's own <c>clientUserMessageId</c>. The answer
/// <c>injected</c> is the consumption signal; other answers are not steerable. A steer that is still waiting for its answer when
/// the turn ends is reported as <see cref="OpenCodeSteerOutcome.NotConsumed"/>, once.
/// </remarks>
public sealed class OpenCodeRunSteering
{
    private readonly object _gate = new();
    private Func<string, string, CancellationToken, Task<OpenCodeSteerResult>>? _sink;

    /// <summary>Raised once for every accepted steer when its outcome is resolved.</summary>
    public event EventHandler<OpenCodeSteerOutcomeEventArgs>? OutcomeObserved;

    /// <summary>Asks the attached execution to deliver follow-up text into its running turn.</summary>
    public Task<OpenCodeSteerResult> SteerAsync(string steerId, string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(steerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        Func<string, string, CancellationToken, Task<OpenCodeSteerResult>>? sink;
        lock (_gate)
        {
            sink = _sink;
        }

        return sink is null
            ? Task.FromResult(OpenCodeSteerResult.NotSteerable)
            : sink(steerId, text, cancellationToken);
    }

    internal void Attach(Func<string, string, CancellationToken, Task<OpenCodeSteerResult>> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate)
        {
            _sink = sink;
        }
    }

    internal void Detach()
    {
        lock (_gate)
        {
            _sink = null;
        }
    }

    internal void Report(string steerId, OpenCodeSteerOutcome outcome)
    {
        OutcomeObserved?.Invoke(this, new OpenCodeSteerOutcomeEventArgs(steerId, outcome));
    }
}

/// <summary>
/// Sends the steers of one OpenCode turn and reports each accepted steer exactly once. A steer is accepted only when its answer is
/// <c>injected</c>. A steer whose answer has not arrived when the turn ends is reported as not consumed, and its late answer is ignored.
/// </summary>
internal sealed class OpenCodeSteerTurn : IDisposable
{
    internal const string SteeringMethod = "_session/steering";

    private readonly IAcpSessionClient _client;
    private readonly string _sessionId;
    private readonly OpenCodeRunSteering _handle;
    private readonly TimeSpan _deliveryTimeout;
    private readonly object _gate = new();
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private bool _active;

    public OpenCodeSteerTurn(IAcpSessionClient client, string sessionId, OpenCodeRunSteering handle, TimeSpan deliveryTimeout)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _deliveryTimeout = deliveryTimeout;
    }

    /// <summary>
    /// Attaches the handle to this turn. Steers are accepted from now until <see cref="End"/>.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            _active = true;
        }

        _handle.Attach(SteerAsync);
    }

    /// <summary>
    /// Sends one steer. Returns <see cref="OpenCodeSteerResult.Sent"/> only when the answer is <c>injected</c>.
    /// </summary>
    public async Task<OpenCodeSteerResult> SteerAsync(string steerId, string text, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!_active)
            {
                return OpenCodeSteerResult.NotSteerable;
            }

            _inFlight.Add(steerId);
        }

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (_deliveryTimeout != Timeout.InfiniteTimeSpan)
            {
                linked.CancelAfter(_deliveryTimeout);
            }

            var answer = await _client.InvokeExtensionRequestAsync(
                    SteeringMethod,
                    new
                    {
                        sessionId = _sessionId,
                        clientUserMessageId = steerId,
                        prompt = new[]
                        {
                            new
                            {
                                type = "text",
                                text,
                            },
                        },
                    },
                    linked.Token)
                .ConfigureAwait(false);

            var injected = answer.ValueKind == JsonValueKind.Object &&
                           answer.TryGetProperty("outcome", out var outcome) &&
                           outcome.ValueKind == JsonValueKind.String &&
                           string.Equals(outcome.GetString(), "injected", StringComparison.Ordinal);

            if (!Resolve(steerId))
            {
                // The turn ended first and already reported this steer as not consumed.
                return OpenCodeSteerResult.NotSteerable;
            }

            if (!injected)
            {
                return OpenCodeSteerResult.NotSteerable;
            }

            _handle.Report(steerId, OpenCodeSteerOutcome.Consumed);
            return OpenCodeSteerResult.Sent;
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A refused or timed-out steer is not reported: nothing was accepted for it.
            Resolve(steerId);
            _ = exception;
            return OpenCodeSteerResult.NotSteerable;
        }
    }

    /// <summary>
    /// Ends the turn: detaches the handle and reports each steer still waiting for its answer as not consumed.
    /// </summary>
    public void End()
    {
        List<string> pending;
        lock (_gate)
        {
            _active = false;
            pending = _inFlight.ToList();
            _inFlight.Clear();
        }

        _handle.Detach();
        foreach (var steerId in pending)
        {
            _handle.Report(steerId, OpenCodeSteerOutcome.NotConsumed);
        }
    }

    public void Dispose()
    {
        End();
    }

    /// <summary>
    /// Removes the steer from the in-flight set. Returns false when the turn already resolved it.
    /// </summary>
    private bool Resolve(string steerId)
    {
        lock (_gate)
        {
            return _inFlight.Remove(steerId);
        }
    }
}
