using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Antigravity;

/// <summary>
/// Telemetry extractor for the Antigravity provider. Source events: agent_message_chunk/agent_thought_chunk, tool_call and tool_call_update (kind, name, status, rawInput, locations), and the usage object of the session/prompt result.
/// Startup load and skill invocations are not exposed by the stream. Tool timing is measured by the extractor between the first
/// event of a tool call and its terminal status, because the stream carries no timestamps.
/// </summary>
public sealed class AntigravityTelemetryExtractor : AcpBatchBTelemetryExtractor
{
    /// <summary>The provider name this extractor belongs to.</summary>
    public const string Provider = "antigravity";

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
    public AntigravityTelemetryExtractor(TimeProvider? timeProvider = null)
        : base(Provider, DeclaredCapabilities, timeProvider)
    {
    }
}

/// <summary>Creates <see cref="AntigravityTelemetryExtractor" /> instances.</summary>
public sealed class AntigravityTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    /// <inheritdoc />
    public override string ProviderName => AntigravityTelemetryExtractor.Provider;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => AntigravityTelemetryExtractor.DeclaredCapabilities;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new AntigravityTelemetryExtractor();
}
