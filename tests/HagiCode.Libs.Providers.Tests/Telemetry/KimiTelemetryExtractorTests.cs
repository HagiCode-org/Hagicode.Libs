using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Kimi;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

[TestFixture]
public sealed class KimiTelemetryExtractorTests : AcpBatchBTelemetryExtractorTestBase
{
    protected override string FixtureDirectory => "Kimi";

    protected override string ExpectedProviderName => "kimi";

    protected override long ExpectedCacheReadTokens => 300;

    protected override IReadOnlyDictionary<TelemetryMetricGroup, TelemetryCollectionState> ExpectedCapabilities { get; } =
        new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
        {
            [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.NotCollected,
            [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.NotCollected,
            [TelemetryMetricGroup.ToolCalls] = TelemetryCollectionState.Partial,
            [TelemetryMetricGroup.EditedFiles] = TelemetryCollectionState.Partial,
            [TelemetryMetricGroup.InformationVolume] = TelemetryCollectionState.Collected,
            [TelemetryMetricGroup.Tokens] = TelemetryCollectionState.Partial,
            [TelemetryMetricGroup.Turns] = TelemetryCollectionState.Partial,
            [TelemetryMetricGroup.EndStatus] = TelemetryCollectionState.Partial,
        };

    protected override ISessionTelemetryExtractorFactory CreateFactory() => new KimiTelemetryExtractorFactory();

    protected override ISessionTelemetryExtractor CreateExtractor(TimeProvider clock) => new KimiTelemetryExtractor(clock);

    protected override IReadOnlyList<CliMessage> Normalize(JsonElement parameters) =>
        KimiAcpMessageMapper.NormalizeNotification(new AcpNotification("session/update", parameters));

    protected override CliMessage Terminal(JsonElement promptResult) =>
        KimiAcpMessageMapper.CreateTerminalMessage("fixture-session-1", promptResult);
}
