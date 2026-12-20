using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Grok;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

[TestFixture]
public sealed class GrokTelemetryExtractorTests : AcpBatchBTelemetryExtractorTestBase
{
    protected override string FixtureDirectory => "Grok";

    protected override string ExpectedProviderName => "grok";

    protected override string ExpectedModel => "grok/grok-4.7@500k";
    protected override decimal? ExpectedCost => 0.0025m;
    protected override long ExpectedCacheReadTokens => 300;
    protected override SessionTelemetryEndStatus? ExpectedEndStatusOfErrorStopReason => null;

    protected override IReadOnlyDictionary<TelemetryMetricGroup, TelemetryCollectionState> ExpectedCapabilities { get; } =
        new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
        {
            [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.NotCollected,
            [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.NotCollected,
            [TelemetryMetricGroup.ToolCalls] = TelemetryCollectionState.Collected,
            [TelemetryMetricGroup.EditedFiles] = TelemetryCollectionState.Partial,
            [TelemetryMetricGroup.InformationVolume] = TelemetryCollectionState.Collected,
            [TelemetryMetricGroup.Tokens] = TelemetryCollectionState.Partial,
            [TelemetryMetricGroup.Turns] = TelemetryCollectionState.Partial,
            [TelemetryMetricGroup.EndStatus] = TelemetryCollectionState.Partial,
        };

    protected override ISessionTelemetryExtractorFactory CreateFactory() => new GrokTelemetryExtractorFactory();

    protected override ISessionTelemetryExtractor CreateExtractor(TimeProvider clock) => new GrokTelemetryExtractor(clock);

    protected override IReadOnlyList<CliMessage> Normalize(JsonElement parameters) =>
        GrokAcpMessageMapper.NormalizeNotification(new AcpNotification("session/update", parameters));

    protected override CliMessage Terminal(JsonElement promptResult) =>
        GrokAcpMessageMapper.CreateTerminalMessage("fixture-session-1", promptResult, permissionRejected: false);

    [Test]
    public void Model_in_result_meta_names_the_tokens_when_the_usage_object_does_not()
    {
        using var document = JsonDocument.Parse("""{"usage":{"inputTokens":10,"outputTokens":5},"_meta":{"modelId":"grok/grok-4.7@500k"}}""");
        var message = new CliMessage("terminal.completed", JsonSerializer.SerializeToElement(new { type = "terminal.completed", result = document.RootElement }));

        var model = CreateExtractor(TimeProvider.System).Extract(message).Delta.Models.Single();

        model.Model.ShouldBe("grok/grok-4.7@500k");
        model.InputTokens.ShouldBe(10);
        model.OutputTokens.ShouldBe(5);
    }
}
