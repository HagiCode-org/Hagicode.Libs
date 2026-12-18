using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Omp;
using static HagiCode.Libs.Providers.Tests.Telemetry.BatchCTelemetryTestSupport;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

public sealed class OmpTelemetryExtractorTests
{
    private static readonly OmpTelemetryExtractorFactory Factory = new();

    [Test]
    public void Declares_its_coverage_by_group()
    {
        Factory.ProviderName.ShouldBe("omp");
        Describe(Factory.Capabilities).ShouldBe(
            "StartupLoad=Partial,SkillInvocations=NotCollected,ToolCalls=Partial,EditedFiles=Collected,InformationVolume=Partial,Tokens=Partial,Turns=Partial,EndStatus=Collected");
    }

    [Test]
    public void Extracts_every_metric_the_stream_provides()
    {
        var extractor = Factory.Create();
        extractor.ProviderName.ShouldBe("omp");
        var run = Execute(extractor, Load("Omp", "tool-turn"));
        var delta = run.Merged;

        run.Rejected.ShouldBe(0);
        delta.Startup.ShouldBe(new TelemetryStartupFacts(AgentCli: "omp", Model: "mock-model"));
        delta.Tools.Select(static x => (x.Tool, x.Toolkit, x.CallCount, x.SuccessCount, x.FailureCount)).ToArray().ShouldBe(
        [
            ("bash", "", 1L, 1L, 0L),
            ("do_it", "srv", 1L, 1L, 0L),
            ("edit", "", 1L, 0L, 1L),
            ("write", "", 1L, 1L, 0L),
        ]);
        delta.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".tsx", EditedFileDomains.Frontend, 1)]);
        delta.Volume.ShouldBe(new TelemetryInformationVolume(2, 0, "SECRET-TEXTSECRET-FINAL".Length));
        delta.Models.ShouldBe([new TelemetryModelUsage("mock-model", 50, 17, 210, 3, 0.001225m)]);
        delta.Process.ShouldBe(new TelemetryProcessMetrics(TurnCount: 1));
        delta.EndStatus.ShouldBe(SessionTelemetryEndStatus.Completed);
        AssertDeclaredGroups(Factory.Capabilities, delta);
        AssertNoSensitiveText(run);
    }

    [Test]
    public void Aborted_and_failed_terminals_map_to_interrupted_and_failed()
    {
        var run = Execute(Factory.Create(), Load("Omp", "aborted-turn"));
        var statuses = run.Extractions.Select(static x => x.Delta.EndStatus).Where(static x => x is not null).ToArray();

        statuses.ShouldBe([SessionTelemetryEndStatus.Interrupted, SessionTelemetryEndStatus.Failed]);
        run.Merged.Process.ShouldBe(new TelemetryProcessMetrics(TurnCount: 2));
        run.Merged.Models.ShouldBeEmpty();
        AssertNoSensitiveText(run);
    }

    [Test]
    public void Malformed_events_are_rejected_and_never_throw()
    {
        AssertNeverThrowsOnMalformedEvents(Factory.Create());
    }
}
