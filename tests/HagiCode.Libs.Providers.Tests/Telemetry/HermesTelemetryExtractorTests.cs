using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Hermes;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

[TestFixture]
public sealed class HermesTelemetryExtractorTests : AcpBatchBTelemetryExtractorTestBase
{
    protected override string FixtureDirectory => "Hermes";

    protected override string ExpectedProviderName => "hermes";

    protected override bool ThoughtsReachTheStream => false;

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

    protected override ISessionTelemetryExtractorFactory CreateFactory() => new HermesTelemetryExtractorFactory();

    protected override ISessionTelemetryExtractor CreateExtractor(TimeProvider clock) => new HermesTelemetryExtractor(clock);

    protected override IReadOnlyList<CliMessage> Normalize(JsonElement parameters) =>
        HermesAcpMessageMapper.NormalizeNotification(new AcpNotification("session/update", parameters));

    protected override CliMessage Terminal(JsonElement promptResult) =>
        HermesAcpMessageMapper.CreateTerminalMessage("fixture-session-1", promptResult);
}
