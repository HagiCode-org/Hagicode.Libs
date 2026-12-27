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
/// ACP has no steer method. A steer cancels the running turn with <c>session/cancel</c> and then sends a second
/// <c>session/prompt</c> on the same session. Grok 2.x queues a prompt sent while a turn runs instead of interrupting it, so
/// without the cancel the steer would wait for the turn to finish. The interrupted prompt returns <c>cancelled</c>, which is not
/// reported as the run's result. If the cancel cannot be sent, the steered prompt is still sent and runs after the turn. The
/// outcome is known only when the steered prompt finishes.
/// </para>
/// </remarks>
public sealed class GrokRunSteering
{
    private readonly object _gate = new();
    private Func<string, string, CancellationToken, Task<GrokSteerResult>>? _sink;
    private Func<string, string, IReadOnlyList<GrokImageAttachment>, CancellationToken, Task<GrokSteerResult>>? _imageSink;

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
            if (sink is null && _imageSink is { } imageSink)
            {
                sink = (id, message, token) => imageSink(id, message, [], token);
            }
        }

        return sink is null
            ? Task.FromResult(GrokSteerResult.NotSteerable)
            : sink(steerId, text, cancellationToken);
    }

    /// <summary>
    /// Asks the running execution to take a follow-up message with images. The images are delivered by the same rule as the
    /// images of the execution's first prompt. With an empty list this is the text-only steer.
    /// </summary>
    /// <param name="steerId">A caller-chosen id that is unique among the steers of this execution.</param>
    /// <param name="text">The text of the follow-up message.</param>
    /// <param name="images">The images of the follow-up message, in order.</param>
    /// <param name="cancellationToken">Cancels the send.</param>
    /// <returns>
    /// The same results as the text-only overload. It also answers <see cref="GrokSteerResult.NotSteerable" />, writing nothing, when
    /// an image cannot be sent or the execution cannot take images with a steer, so an image is never dropped silently.
    /// </returns>
    public Task<GrokSteerResult> SteerAsync(string steerId, string text, IReadOnlyList<GrokImageAttachment> images, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count == 0)
        {
            return SteerAsync(steerId, text, cancellationToken);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(steerId);
        ArgumentNullException.ThrowIfNull(text);

        Func<string, string, IReadOnlyList<GrokImageAttachment>, CancellationToken, Task<GrokSteerResult>>? sink;
        lock (_gate)
        {
            sink = _imageSink;
        }

        return sink is null || string.IsNullOrWhiteSpace(text) || !images.All(static image => image is { Bytes.Length: > 0 } && !string.IsNullOrWhiteSpace(image.MediaType))
            ? Task.FromResult(GrokSteerResult.NotSteerable)
            : sink(steerId, text, images, cancellationToken);
    }

    internal void Attach(Func<string, string, CancellationToken, Task<GrokSteerResult>> sink)
    {
        lock (_gate)
        {
            _sink = sink;
            _imageSink = null;
        }
    }

    /// <summary>Connects the handle to an execution that can also send images with a steer.</summary>
    internal void Attach(Func<string, string, IReadOnlyList<GrokImageAttachment>, CancellationToken, Task<GrokSteerResult>> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (_gate)
        {
            _imageSink = sink;
            _sink = null;
        }
    }

    internal void Detach()
    {
        lock (_gate)
        {
            _sink = null;
            _imageSink = null;
        }
    }

    internal void RaiseOutcome(string steerId, GrokSteerOutcome outcome)
    {
        OutcomeObserved?.Invoke(this, new GrokSteerOutcomeEventArgs(steerId, outcome));
    }
}
