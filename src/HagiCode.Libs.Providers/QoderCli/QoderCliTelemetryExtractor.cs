using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.QoderCli;

/// <summary>
/// Extracts session telemetry from the mapped QoderCli ACP message stream. QoderCli reports no token usage,
/// no tool timing and no skill invocations, so those stay empty and are declared in <see cref="Capabilities" />.
/// </summary>
internal sealed class QoderCliTelemetryExtractor() : BatchCTelemetryExtractorBase(QoderCliTelemetryExtractorFactory.Name, QoderCliTelemetryExtractorFactory.Declared)
{
    protected override bool IsStreamingIncrement(JsonElement content) => true;

    protected override string? ResolveRawToolName(JsonElement content, JsonElement update) => GetString(update, "name");
}

/// <summary>Creates <see cref="QoderCliTelemetryExtractor" /> instances.</summary>
public sealed class QoderCliTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    internal const string Name = "qodercli";

    internal static readonly TelemetryCompleteness Declared = new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
    {
        [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.ToolCalls] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EditedFiles] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.InformationVolume] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.Tokens] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.Turns] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EndStatus] = TelemetryCollectionState.Collected,
    });

    /// <inheritdoc />
    public override string ProviderName => Name;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => Declared;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new QoderCliTelemetryExtractor();
}
