using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Grok;

/// <summary>
/// Telemetry extractor for the Grok provider. Source events: agent_message_chunk/agent_thought_chunk, tool_call and tool_call_update (rawInput, rawOutput, status, locations), and the prompt result _meta (modelId, token counts, costUsdTicks) carried as usage.
/// Startup load and skill invocations are not exposed by the stream. Tool timing is measured by the extractor between the first
/// event of a tool call and its terminal status, because the stream carries no timestamps.
/// </summary>
public sealed class GrokTelemetryExtractor : AcpBatchBTelemetryExtractor
{
    /// <summary>The provider name this extractor belongs to.</summary>
    public const string Provider = "grok";

    /// <summary>The declared capabilities.</summary>
    public static TelemetryCompleteness DeclaredCapabilities { get; } = new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
    {
        [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.ToolCalls] = TelemetryCollectionState.Collected,
        [TelemetryMetricGroup.EditedFiles] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.InformationVolume] = TelemetryCollectionState.Collected,
        [TelemetryMetricGroup.Tokens] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.Turns] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EndStatus] = TelemetryCollectionState.Partial,
    });

    /// <summary>Creates the extractor.</summary>
    /// <param name="timeProvider">The clock used to time tool calls.</param>
    public GrokTelemetryExtractor(TimeProvider? timeProvider = null)
        : base(Provider, DeclaredCapabilities, timeProvider)
    {
    }
}

/// <summary>Creates <see cref="GrokTelemetryExtractor" /> instances.</summary>
public sealed class GrokTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    /// <inheritdoc />
    public override string ProviderName => GrokTelemetryExtractor.Provider;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => GrokTelemetryExtractor.DeclaredCapabilities;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new GrokTelemetryExtractor();
}
