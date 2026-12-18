using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Core.Telemetry;

/// <summary>
/// Accepts telemetry deltas for one session and exposes the current accumulated snapshot.
/// </summary>
public interface ISessionTelemetryCollector
{
    /// <summary>Gets the session ID.</summary>
    string SessionId { get; }

    /// <summary>Accepts a delta. Must not throw and must not block.</summary>
    /// <param name="delta">The delta.</param>
    void Collect(SessionTelemetryDelta delta);

    /// <summary>Gets the current accumulated snapshot.</summary>
    SessionTelemetrySnapshot GetSnapshot();
}

/// <summary>
/// The result of extracting telemetry from one provider event.
/// </summary>
/// <param name="Delta">The extracted change. Empty when the event carries nothing relevant.</param>
/// <param name="EventKey">A stable key when the provider event can be replayed (for example after a resume), otherwise <see langword="null" />.</param>
/// <param name="RejectedCount">Events or fragments that could not be parsed. The affected group is marked partial in <paramref name="Delta" />.</param>
public sealed record TelemetryExtraction(SessionTelemetryDelta Delta, string? EventKey = null, int RejectedCount = 0)
{
    /// <summary>An extraction that carries nothing.</summary>
    public static TelemetryExtraction None { get; } = new(SessionTelemetryDelta.Empty);
}

/// <summary>
/// Turns the native events of one Agent CLI into telemetry deltas. An instance is stateful and belongs to one session.
/// Implementations must never throw, never store message text, command text or paths, and mark groups they cannot provide.
/// </summary>
public interface ISessionTelemetryExtractor
{
    /// <summary>Gets the provider name this extractor belongs to.</summary>
    string ProviderName { get; }

    /// <summary>Gets what this extractor collects, by metric group.</summary>
    TelemetryCompleteness Capabilities { get; }

    /// <summary>Extracts telemetry from one provider message.</summary>
    /// <param name="message">The provider message.</param>
    /// <returns>The extraction result.</returns>
    TelemetryExtraction Extract(CliMessage message);
}

/// <summary>
/// Creates per-session extractors for one provider.
/// </summary>
public interface ISessionTelemetryExtractorFactory
{
    /// <summary>Gets the provider name (as registered in the provider registry).</summary>
    string ProviderName { get; }

    /// <summary>Gets what the extractors of this provider collect, by metric group.</summary>
    TelemetryCompleteness Capabilities { get; }

    /// <summary>Creates an extractor for a new session.</summary>
    ISessionTelemetryExtractor Create();
}

/// <summary>
/// A collector that accepts deltas and keeps nothing. Used when telemetry is disabled.
/// </summary>
public sealed class NoOpSessionTelemetryCollector : ISessionTelemetryCollector
{
    private readonly SessionTelemetrySnapshot _empty;

    /// <summary>Creates a no-op collector.</summary>
    /// <param name="sessionId">The session ID.</param>
    public NoOpSessionTelemetryCollector(string sessionId)
    {
        SessionId = sessionId;
        _empty = SessionTelemetrySnapshot.CreateEmpty(sessionId);
    }

    /// <inheritdoc />
    public string SessionId { get; }

    /// <inheritdoc />
    public void Collect(SessionTelemetryDelta delta)
    {
    }

    /// <inheritdoc />
    public SessionTelemetrySnapshot GetSnapshot() => _empty;
}
