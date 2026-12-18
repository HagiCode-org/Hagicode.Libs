using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Junie;

/// <summary>
/// Telemetry extractor for the Junie provider. Source events: chunks, tool_call and tool_call_update, and the prompt result (usage collected only when the result reports it).
/// Startup load and skill invocations are not exposed by the stream. Tool timing is measured by the extractor between the first
/// event of a tool call and its terminal status, because the stream carries no timestamps.
/// </summary>
public sealed class JunieTelemetryExtractor : AcpBatchBTelemetryExtractor
{
    /// <summary>The provider name this extractor belongs to.</summary>
    public const string Provider = "junie";

    /// <summary>The declared capabilities.</summary>
    public static TelemetryCompleteness DeclaredCapabilities { get; } = new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
    {
        [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.ToolCalls] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EditedFiles] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.InformationVolume] = TelemetryCollectionState.Collected,
        [TelemetryMetricGroup.Tokens] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.Turns] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EndStatus] = TelemetryCollectionState.Partial,
    });

    /// <summary>Creates the extractor.</summary>
    /// <param name="timeProvider">The clock used to time tool calls.</param>
    public JunieTelemetryExtractor(TimeProvider? timeProvider = null)
        : base(Provider, DeclaredCapabilities, timeProvider)
    {
    }
}

/// <summary>Creates <see cref="JunieTelemetryExtractor" /> instances.</summary>
public sealed class JunieTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    /// <inheritdoc />
    public override string ProviderName => JunieTelemetryExtractor.Provider;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => JunieTelemetryExtractor.DeclaredCapabilities;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new JunieTelemetryExtractor();
}
