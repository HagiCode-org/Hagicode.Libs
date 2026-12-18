using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Telemetry;

/// <summary>
/// Base class for per-session extractors. Guarantees that <see cref="Extract" /> never throws: a failure becomes a
/// counted rejection and marks the groups listed by <see cref="GroupsAffectedByFailure" /> as partial.
/// Derived classes read the message structure and must reduce all text to names, counts and lengths.
/// </summary>
public abstract class SessionTelemetryExtractorBase : ISessionTelemetryExtractor
{
    /// <inheritdoc />
    public abstract string ProviderName { get; }

    /// <inheritdoc />
    public abstract TelemetryCompleteness Capabilities { get; }

    /// <summary>Groups marked partial when an event cannot be parsed. Defaults to every group the provider collects.</summary>
    protected virtual IEnumerable<TelemetryMetricGroup> GroupsAffectedByFailure =>
        Capabilities.States.Where(static x => x.Value != TelemetryCollectionState.NotCollected).Select(static x => x.Key);

    /// <inheritdoc />
    public TelemetryExtraction Extract(CliMessage message)
    {
        try
        {
            if (message is null)
            {
                return Rejected();
            }

            return ExtractCore(message);
        }
        catch (Exception)
        {
            return Rejected();
        }
    }

    /// <summary>Extracts telemetry from one message. May throw; the base class converts that into a rejection.</summary>
    protected abstract TelemetryExtraction ExtractCore(CliMessage message);

    /// <summary>Creates the result for an event that could not be parsed.</summary>
    protected TelemetryExtraction Rejected()
    {
        var completeness = TelemetryCompleteness.Empty;
        foreach (var group in GroupsAffectedByFailure)
        {
            completeness = completeness.WithPartial(group);
        }

        return new TelemetryExtraction(new SessionTelemetryDelta { Completeness = completeness }, null, 1);
    }

    /// <summary>Gets the UTF-8 byte length of the raw JSON of an element (the information volume of a message).</summary>
    protected static long ByteLength(JsonElement element) =>
        element.ValueKind is JsonValueKind.Undefined ? 0 : System.Text.Encoding.UTF8.GetByteCount(element.GetRawText());

    /// <summary>Reads a string property, or <see langword="null" />.</summary>
    protected static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Reads a non-negative integer property, or <see langword="null" />.</summary>
    protected static long? GetLong(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0
            ? number
            : null;

    /// <summary>Reads a decimal property, or <see langword="null" />.</summary>
    protected static decimal? GetDecimal(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && number >= 0
            ? number
            : null;
}

/// <summary>
/// An extractor for a provider whose stream exposes nothing countable. It declares every group not collected,
/// and still counts messages when <c>countMessages</c> is requested by a derived type.
/// </summary>
public sealed class NotCollectedSessionTelemetryExtractor : SessionTelemetryExtractorBase
{
    private readonly string _providerName;

    /// <summary>Creates the extractor.</summary>
    /// <param name="providerName">The provider name.</param>
    public NotCollectedSessionTelemetryExtractor(string providerName)
    {
        _providerName = providerName;
        Capabilities = TelemetryCompleteness.ForAll(TelemetryCollectionState.NotCollected);
    }

    /// <inheritdoc />
    public override string ProviderName => _providerName;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities { get; }

    /// <inheritdoc />
    protected override TelemetryExtraction ExtractCore(CliMessage message) => TelemetryExtraction.None;
}

/// <summary>
/// A factory that creates extractors with a delegate. Provider folders derive from it to stay declarative.
/// </summary>
public abstract class SessionTelemetryExtractorFactoryBase : ISessionTelemetryExtractorFactory
{
    /// <inheritdoc />
    public abstract string ProviderName { get; }

    /// <inheritdoc />
    public abstract TelemetryCompleteness Capabilities { get; }

    /// <inheritdoc />
    public abstract ISessionTelemetryExtractor Create();
}
