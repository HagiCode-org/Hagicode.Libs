namespace HagiCode.Libs.Providers.Grok;

/// <summary>The result of asking a running Grok execution to take a follow-up message.</summary>
public enum GrokSteerResult
{
    /// <summary>The follow-up was sent as a prompt on the running session, so its outcome will be reported.</summary>
    Sent,

    /// <summary>The execution cannot take the steer now: no prompt is running, the run has ended, or the text is empty.</summary>
    NotSteerable
}

/// <summary>The eventual result of one accepted Grok steer.</summary>
public enum GrokSteerOutcome
{
    /// <summary>The steered prompt completed without a failure or cancel, so the run took the follow-up as its turn.</summary>
    Consumed,

    /// <summary>The steered prompt failed, was cancelled, or the run ended before it completed.</summary>
    NotConsumed
}

/// <summary>Outcome data for one accepted Grok steer.</summary>
public sealed class GrokSteerOutcomeEventArgs(string steerId, GrokSteerOutcome outcome) : EventArgs
{
    /// <summary>Gets the caller-provided steer identity.</summary>
    public string SteerId { get; } = steerId;

    /// <summary>Gets whether the run consumed the steer.</summary>
    public GrokSteerOutcome Outcome { get; } = outcome;
}

/// <summary>Per-execution channel for steering a running Grok session over ACP.</summary>
/// <remarks>
/// Create a new channel for each execution. The provider attaches it when the first prompt starts. Before that, and after the run
/// ends, <see cref="SteerAsync"/> returns <see cref="GrokSteerResult.NotSteerable"/> and writes nothing.
/// <para>
/// ACP has no steer method. A steer is a second <c>session/prompt</c> on the same session. Grok behaves in one of two ways, and the
/// run handles both. During streamed text the first prompt returns <c>cancelled</c>, and the steered prompt runs next. During a tool
/// call the first prompt is not cancelled: the steered prompt is queued and runs after the first one ends. In both cases the
/// outcome is known only when the steered prompt finishes.
/// </para>
/// </remarks>
public sealed class GrokRunSteering
{
    private readonly object _gate = new();
    private Func<string, string, CancellationToken, Task<GrokSteerResult>>? _sink;

    /// <summary>Raised once for every accepted steer when its outcome is resolved.</summary>
    public event EventHandler<GrokSteerOutcomeEventArgs>? OutcomeObserved;

    /// <summary>Sends follow-up text into the running session as a new prompt.</summary>
    /// <returns><see cref="GrokSteerResult.NotSteerable"/> for empty text, which is never written.</returns>
    public Task<GrokSteerResult> SteerAsync(string steerId, string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(steerId);
        ArgumentNullException.ThrowIfNull(text);

        if (string.IsNullOrWhiteSpace(text))
        {
            return Task.FromResult(GrokSteerResult.NotSteerable);
        }

        Func<string, string, CancellationToken, Task<GrokSteerResult>>? sink;
        lock (_gate)
        {
            sink = _sink;
        }

        return sink is null
            ? Task.FromResult(GrokSteerResult.NotSteerable)
            : sink(steerId, text, cancellationToken);
    }

    internal void Attach(Func<string, string, CancellationToken, Task<GrokSteerResult>> sink)
    {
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

    internal void RaiseOutcome(string steerId, GrokSteerOutcome outcome)
    {
        OutcomeObserved?.Invoke(this, new GrokSteerOutcomeEventArgs(steerId, outcome));
    }
}
