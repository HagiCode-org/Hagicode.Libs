using System.Text;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Pi;
using static HagiCode.Libs.Providers.Tests.Telemetry.BatchCTelemetryTestSupport;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

public sealed class PiTelemetryExtractorTests
{
    private static readonly PiTelemetryExtractorFactory Factory = new();

    [Test]
    public void Declares_its_coverage_by_group()
    {
        Factory.ProviderName.ShouldBe("pi");
        Describe(Factory.Capabilities).ShouldBe(
            "StartupLoad=Partial,SkillInvocations=NotCollected,ToolCalls=Partial,EditedFiles=Collected,InformationVolume=Partial,Tokens=Partial,Turns=Partial,EndStatus=Collected");
    }

    [Test]
    public void Extracts_every_metric_of_the_snapshot_format()
    {
        var run = Execute(Factory.Create(), Load("Pi", "snapshot-turn"));
        var delta = run.Merged;

        run.Rejected.ShouldBe(0);
        delta.Startup.ShouldBe(new TelemetryStartupFacts(AgentCli: "pi", Model: "mock-model"));
        delta.Tools.Select(static x => (x.Tool, x.Toolkit, x.CallCount, x.SuccessCount, x.FailureCount)).ToArray().ShouldBe(
        [
            ("bash", "", 1L, 1L, 0L),
            ("do_it", "srv", 1L, 1L, 0L),
            ("edit", "", 1L, 0L, 1L),
            ("write", "", 1L, 1L, 0L),
        ]);
        var bash = delta.Tools.Single(static x => x.Tool == "bash");
        bash.InputBytes.ShouldBe("{\"command\":\"echo SECRET-COMMAND\"}".Length);
        bash.OutputBytes.ShouldBe("{\"output\":\"SECRET-OUTPUT\"}".Length);
        bash.TotalElapsedMs.ShouldBeNull();
        delta.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".tsx", EditedFileDomains.Frontend, 1)]); // the failed edit is not counted
        delta.Volume.ShouldBe(new TelemetryInformationVolume(2, 0, Encoding.UTF8.GetByteCount("SECRET-THOUGHTSECRET-TEXTSECRET-FINAL")));
        // The thought and the answer of one model call carry the same usage object, and the terminal repeats the last one.
        delta.Models.ShouldBe([new TelemetryModelUsage("mock-model", 50, 17, 210, 3, 0.001225m)]);
        delta.Process.ShouldBe(new TelemetryProcessMetrics(TurnCount: 1));
        delta.EndStatus.ShouldBe(SessionTelemetryEndStatus.Completed);
        delta.SkillInvocations.ShouldBeEmpty();
        AssertDeclaredGroups(Factory.Capabilities, delta);
    }

    [Test]
    public void Incremental_format_counts_fragments_and_reads_usage_from_the_terminal_message()
    {
        var run = Execute(Factory.Create(), Load("Pi", "incremental-turn"));
        var delta = run.Merged;

        delta.Startup.ShouldBe(new TelemetryStartupFacts(AgentCli: "pi", Model: "mock-model"));
        delta.Volume.ShouldBe(new TelemetryInformationVolume(1, 3, Encoding.UTF8.GetByteCount("SECRET-THOUGHTSECRET-TEXT")));
        delta.Models.ShouldBe([new TelemetryModelUsage("mock-model", 20, 8, 100, 3, 0.0012m)]);
        run.Extractions.Where(static x => x.EventKey is not null).ShouldBeEmpty(); // fragments are not replayable
        AssertNoSensitiveText(run);
    }

    [Test]
    public void Gives_event_keys_to_complete_messages_and_tool_events()
    {
        var keys = Execute(Factory.Create(), Load("Pi", "snapshot-turn")).Extractions.Select(static x => x.EventKey).Where(static x => x is not null).ToArray();

        keys.ShouldContain("assistant:r1");
        keys.ShouldContain("tool.call:t1");
        keys.ShouldContain("tool.done:t1");
    }

    [Test]
    public void Output_holds_no_message_command_or_path_text()
    {
        AssertNoSensitiveText(Execute(Factory.Create(), Load("Pi", "snapshot-turn")));
    }

    [Test]
    public void Malformed_events_are_rejected_and_never_throw()
    {
        AssertNeverThrowsOnMalformedEvents(Factory.Create());
    }
}
