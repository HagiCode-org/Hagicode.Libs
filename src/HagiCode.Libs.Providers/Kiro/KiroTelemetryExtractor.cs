using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Kiro;

/// <summary>
/// Extracts session telemetry from the mapped Kiro ACP message stream. Kiro reports no token usage,
/// no tool timing and no skill invocations, so those stay empty and are declared in <see cref="Capabilities" />.
/// </summary>
internal sealed class KiroTelemetryExtractor() : BatchCTelemetryExtractorBase(KiroTelemetryExtractorFactory.Name, KiroTelemetryExtractorFactory.Declared)
{
    protected override bool IsStreamingIncrement(JsonElement content) => true;

    protected override string? ResolveRawToolName(JsonElement content, JsonElement update) => GetString(update, "name");
}

/// <summary>Creates <see cref="KiroTelemetryExtractor" /> instances.</summary>
public sealed class KiroTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    internal const string Name = "kiro-cli";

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
    public override ISessionTelemetryExtractor Create() => new KiroTelemetryExtractor();
}
