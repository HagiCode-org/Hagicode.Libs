using System.Text;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Kiro;
using static HagiCode.Libs.Providers.Tests.Telemetry.BatchCTelemetryTestSupport;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

public sealed class KiroTelemetryExtractorTests
{
    private static readonly KiroTelemetryExtractorFactory Factory = new();

    [Test]
    public void Declares_its_coverage_by_group()
    {
        Factory.ProviderName.ShouldBe("kiro-cli");
        Describe(Factory.Capabilities).ShouldBe(
            "StartupLoad=Partial,SkillInvocations=NotCollected,ToolCalls=Partial,EditedFiles=Partial,InformationVolume=Partial,Tokens=NotCollected,Turns=Partial,EndStatus=Collected");
    }

    [Test]
    public void Extracts_what_the_stream_provides_and_leaves_the_rest_empty()
    {
        var run = Execute(Factory.Create(), Load("Kiro", "tool-turn"));
        var delta = run.Merged;

        run.Rejected.ShouldBe(0);
        delta.Startup.ShouldBe(new TelemetryStartupFacts(AgentCli: "kiro-cli"));
        delta.Tools.Select(static x => (x.Tool, x.CallCount, x.SuccessCount, x.FailureCount)).ToArray().ShouldBe(
        [
            ("edit", 2L, 1L, 1L),
            ("shell", 1L, 1L, 0L),
        ]);
        delta.Tools.ShouldAllBe(static x => x.TotalElapsedMs == null && x.MaxElapsedMs == null);
        delta.Tools.Single(static x => x.Tool == "shell").InputBytes.ShouldBe("{\"command\":\"SECRET-COMMAND\"}".Length);
        delta.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".md", EditedFileDomains.Docs, 1)]); // the failed edit is not counted
        delta.Volume.ShouldBe(new TelemetryInformationVolume(2, 3, Encoding.UTF8.GetByteCount("SECRET-THOUGHTSECRET-TEXTx")));
        delta.Process.ShouldBe(new TelemetryProcessMetrics(TurnCount: 2));
        delta.EndStatus.ShouldBe(SessionTelemetryEndStatus.Completed); // forward-only merge of completed and interrupted
        delta.Models.ShouldBeEmpty(); // the usage in the prompt result is not exposed by the mapped stream contract
        delta.SkillInvocations.ShouldBeEmpty();
        AssertDeclaredGroups(Factory.Capabilities, delta);
    }

    [Test]
    public void Cancelled_prompt_is_interrupted()
    {
        var run = Execute(Factory.Create(), Load("Kiro", "tool-turn"));

        run.Extractions[^1].Delta.EndStatus.ShouldBe(SessionTelemetryEndStatus.Interrupted);
        run.Extractions.First(static x => x.Delta.EndStatus is not null).Delta.EndStatus.ShouldBe(SessionTelemetryEndStatus.Completed);
    }

    [Test]
    public void Tool_name_never_comes_from_the_title()
    {
        var run = Execute(Factory.Create(), Load("Kiro", "tool-turn"));

        run.Merged.Tools.Select(static x => x.Tool).ShouldBe(["edit", "shell"]);
    }

    [Test]
    public void Output_holds_no_message_command_or_path_text()
    {
        AssertNoSensitiveText(Execute(Factory.Create(), Load("Kiro", "tool-turn")));
    }

    [Test]
    public void Malformed_events_are_rejected_and_never_throw()
    {
        AssertNeverThrowsOnMalformedEvents(Factory.Create());
    }
}
