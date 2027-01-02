namespace HagiCode.Libs.Providers.Qwen;

/// <summary>The result of asking a running Qwen Code execution to take a follow-up message.</summary>
public enum QwenSteerResult
{
    /// <summary>The message is queued for the running turn. Its outcome is reported through <see cref="QwenRunSteering.OutcomeObserved"/>.</summary>
    Sent,

    /// <summary>The execution has no running turn. Nothing is reported for the steer.</summary>
    NotSteerable
}

/// <summary>The eventual result of one accepted Qwen Code steer.</summary>
public enum QwenSteerOutcome
{
    /// <summary>Qwen Code took the message into the running turn.</summary>
    Consumed,

    /// <summary>The turn ended before Qwen Code asked for queued messages.</summary>
    NotConsumed
}

/// <summary>Outcome data for one accepted Qwen Code steer.</summary>
public sealed class QwenSteerOutcomeEventArgs(string steerId, QwenSteerOutcome outcome) : EventArgs
{
    /// <summary>Gets the caller-provided steer identity.</summary>
    public string SteerId { get; } = steerId;

    /// <summary>Gets whether Qwen Code took the message into the turn.</summary>
    public QwenSteerOutcome Outcome { get; } = outcome;
}

/// <summary>Per-execution channel for steering a running Qwen Code turn.</summary>
/// <remarks>
/// Qwen Code pulls queued messages with its <c>craft/drainMidTurnQueue</c> request, which it sends after a tool call. A message
/// queued while the turn makes no further tool call is therefore reported as <see cref="QwenSteerOutcome.NotConsumed"/> when the
/// turn ends, and the caller delivers it as the next prompt.
/// </remarks>
public sealed class QwenRunSteering
{
    private readonly object _gate = new();
    private readonly List<(string Id, string Text)> _queue = [];
    private bool _active;

    /// <summary>Raised once for every accepted steer when its outcome is resolved.</summary>
    public event EventHandler<QwenSteerOutcomeEventArgs>? OutcomeObserved;

    /// <summary>Queues follow-up text for the running turn.</summary>
    public Task<QwenSteerResult> SteerAsync(string steerId, string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(steerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_active)
            {
                return Task.FromResult(QwenSteerResult.NotSteerable);
            }

            _queue.Add((steerId, text));
            return Task.FromResult(QwenSteerResult.Sent);
        }
    }

    internal bool HasPending
    {
        get
        {
            lock (_gate)
            {
                return _queue.Count > 0;
            }
        }
    }

    internal void Start()
    {
        lock (_gate)
        {
            _active = true;
        }
    }

    internal IReadOnlyList<string> Drain()
    {
        var taken = Take(close: false);
        foreach (var (id, _) in taken)
        {
            OutcomeObserved?.Invoke(this, new QwenSteerOutcomeEventArgs(id, QwenSteerOutcome.Consumed));
        }

        return taken.Select(static item => item.Text).ToArray();
    }

    internal void End()
    {
        foreach (var (id, _) in Take(close: true))
        {
            OutcomeObserved?.Invoke(this, new QwenSteerOutcomeEventArgs(id, QwenSteerOutcome.NotConsumed));
        }
    }

    private (string Id, string Text)[] Take(bool close)
    {
        lock (_gate)
        {
            if (close)
            {
                _active = false;
            }

            var taken = _queue.ToArray();
            _queue.Clear();
            return taken;
        }
    }
}
