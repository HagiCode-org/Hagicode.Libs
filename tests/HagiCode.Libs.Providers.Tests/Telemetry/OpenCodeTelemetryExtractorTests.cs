using System.Text;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.OpenCode;
using static HagiCode.Libs.Providers.Tests.Telemetry.BatchCTelemetryTestSupport;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

public sealed class OpenCodeTelemetryExtractorTests
{
    private static readonly OpenCodeTelemetryExtractorFactory Factory = new();

    [Test]
    public void Declares_its_coverage_by_group()
    {
        Factory.ProviderName.ShouldBe("opencode");
        Describe(Factory.Capabilities).ShouldBe(
            "StartupLoad=Partial,SkillInvocations=Partial,ToolCalls=Partial,EditedFiles=Partial,InformationVolume=Partial,Tokens=Partial,Turns=Partial,EndStatus=Collected");
    }

    [Test]
    public void Extracts_every_metric_the_stream_provides()
    {
        var run = Execute(Factory.Create(), Load("OpenCode", "tool-turn"));
        var delta = run.Merged;

        run.Rejected.ShouldBe(0);
        delta.Startup.ShouldBe(new TelemetryStartupFacts(AgentCli: "opencode"));
        delta.Tools.Select(static x => (x.Tool, x.Toolkit, x.CallCount, x.SuccessCount, x.FailureCount)).ToArray().ShouldBe(
        [
            ("edit", "", 1L, 1L, 0L),
            ("github_create_issue", "github", 1L, 1L, 0L),
            ("shell", "", 2L, 1L, 1L),
            ("skill", "", 1L, 1L, 0L),
        ]);
        var shell = delta.Tools.Single(static x => x.Tool == "shell");
        shell.InputBytes.ShouldBe("{\"command\":\"echo SECRET-COMMAND\",\"cwd\":\"/home/SECRET-USER\"}".Length + "{\"command\":\"false\"}".Length);
        shell.OutputBytes.ShouldBe("{\"output\":\"SECRET-OUTPUT\"}".Length + "{\"error\":\"SECRET-ERROR\"}".Length);
        shell.TotalElapsedMs.ShouldBeNull();
        shell.MaxElapsedMs.ShouldBeNull();
        delta.SkillInvocations.ShouldBe([new TelemetrySkillInvocation("my-skill", "", 1)]);
        delta.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".cs", EditedFileDomains.Backend, 1)]);
        delta.Volume.ShouldBe(new TelemetryInformationVolume(1, 3, Encoding.UTF8.GetByteCount("SECRET-THOUGHTSECRET-TEXT oneSECRET-TEXT two")));
        delta.Models.ShouldBe([new TelemetryModelUsage("unknown", 100, 20, 50, null, null)]);
        delta.Process.ShouldBe(new TelemetryProcessMetrics(TurnCount: 1));
        delta.EndStatus.ShouldBe(SessionTelemetryEndStatus.Completed);
        AssertDeclaredGroups(Factory.Capabilities, delta);
    }

    [Test]
    public void Counts_a_skill_named_by_id_in_a_later_update()
    {
        var run = Execute(Factory.Create(), Load("OpenCode", "skill-by-id"));

        run.Merged.SkillInvocations.ShouldBe([new TelemetrySkillInvocation("my-skill", "", 1)]);
    }

    [Test]
    public void Cancelled_prompt_is_interrupted_and_zero_usage_is_reported_as_zero()
    {
        var run = Execute(Factory.Create(), Load("OpenCode", "cancelled-turn"));

        run.Merged.EndStatus.ShouldBe(SessionTelemetryEndStatus.Interrupted);
        run.Merged.Models.ShouldBe([new TelemetryModelUsage("unknown", 0, 0, 0, null, null)]);
    }

    [Test]
    public void Gives_event_keys_to_replayable_tool_events_only()
    {
        var run = Execute(Factory.Create(), Load("OpenCode", "tool-turn"));
        var keys = run.Extractions.Select(static x => x.EventKey).Where(static x => x is not null).ToArray();

        keys.ShouldContain("tool.call:c1");
        keys.ShouldContain("tool.done:c1");
        keys.Distinct().Count().ShouldBe(keys.Length);
    }

    [Test]
    public void A_replayed_tool_event_does_not_count_twice()
    {
        var extractor = Factory.Create();
        var messages = Load("OpenCode", "tool-turn");

        var first = Execute(extractor, messages);
        var replay = Execute(extractor, messages.Where(static x => x.Type.StartsWith("tool.", StringComparison.Ordinal)));

        replay.Merged.Tools.ShouldBeEmpty();
        replay.Merged.EditedFiles.ShouldBeEmpty();
        replay.Merged.SkillInvocations.ShouldBeEmpty();
        first.Merged.Tools.Sum(static x => x.CallCount).ShouldBe(5);
    }

    [Test]
    public void Output_holds_no_message_command_or_path_text()
    {
        AssertNoSensitiveText(Execute(Factory.Create(), Load("OpenCode", "tool-turn")));
    }

    [Test]
    public void Malformed_events_are_rejected_and_never_throw()
    {
        AssertNeverThrowsOnMalformedEvents(Factory.Create());
    }
}
