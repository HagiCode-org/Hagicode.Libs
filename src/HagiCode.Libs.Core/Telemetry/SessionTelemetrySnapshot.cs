namespace HagiCode.Libs.Core.Telemetry;

/// <summary>
/// The accumulated telemetry record of one session.
/// </summary>
/// <param name="SessionId">The session ID.</param>
/// <param name="Versions">The versions the record was written with.</param>
/// <param name="Metrics">The accumulated metrics.</param>
public sealed record SessionTelemetrySnapshot(string SessionId, SessionTelemetryVersions Versions, SessionTelemetryDelta Metrics)
{
    /// <summary>Gets the time the session was first observed.</summary>
    public DateTimeOffset? StartedAtUtc => Metrics.StartedAtUtc;

    /// <summary>Gets the end status. A record without an end status is running.</summary>
    public SessionTelemetryEndStatus EndStatus => Metrics.EndStatus ?? SessionTelemetryEndStatus.Running;

    /// <summary>Creates an empty snapshot written with the current versions.</summary>
    public static SessionTelemetrySnapshot CreateEmpty(string sessionId) => new(sessionId, SessionTelemetryVersions.Current, SessionTelemetryDelta.Empty);

    /// <summary>Applies a delta. The versions of the existing record are kept.</summary>
    public SessionTelemetrySnapshot Apply(SessionTelemetryDelta delta)
    {
        ArgumentNullException.ThrowIfNull(delta);
        return this with { Metrics = Metrics.Merge(delta) };
    }
}

/// <summary>
/// An identified batch of changes for one session. The batch ID makes the application idempotent.
/// </summary>
/// <param name="SessionId">The session ID.</param>
/// <param name="BatchId">The stable batch identity, <c>{sessionId}:{epoch}:{sequence}</c>.</param>
/// <param name="Delta">The change.</param>
/// <param name="Versions">The versions to write when the record is created.</param>
public sealed record SessionTelemetryBatch(string SessionId, string BatchId, SessionTelemetryDelta Delta, SessionTelemetryVersions Versions);
