using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Codebuddy;
using HagiCode.Libs.Providers.DeepAgents;
using HagiCode.Libs.Providers.Dsh;
using static HagiCode.Libs.Providers.Tests.Telemetry.BatchATelemetryFixtures;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

/// <summary>Codebuddy, DeepAgents and Dsh share the ACP tool-stream extraction; each is pinned by its own recorded fixture.</summary>
public sealed class AcpToolStreamTelemetryExtractorTests
{
    private static readonly string[] MessageTypes = ["assistant", "assistant.thought", "tool.call", "tool.update", "tool.completed", "tool.failed", "terminal.completed", "terminal.failed"];

    [TestCase("Codebuddy", "codebuddy", "shell", "edit", "create_issue")]
    [TestCase("Dsh", "dsh", "shell", "edit", "create_issue")]
    [TestCase("DeepAgents", "deepagents", "execute_command", "edit_file", "create_issue")]
    public void Extracts_every_metric_the_stream_provides(string folder, string providerName, string shellTool, string editTool, string mcpTool)
    {
        var extractor = Create(providerName);
        var run = Execute(extractor, Load(folder, "session.jsonl"));
        var m = run.Merged;

        extractor.ProviderName.ShouldBe(providerName);
        run.Rejected.ShouldBe(0);

        m.Tools.Count.ShouldBe(3);
        var shell = m.Tools.Single(x => x.Tool == shellTool);
        (shell.CallCount, shell.SuccessCount, shell.FailureCount).ShouldBe((1, 1, 0));
        shell.InputBytes.ShouldBeGreaterThan(0);
        shell.OutputBytes.ShouldBeGreaterThan(0);
        shell.TotalElapsedMs.ShouldBeNull();
        var edit = m.Tools.Single(x => x.Tool == editTool);
        (edit.CallCount, edit.SuccessCount, edit.FailureCount).ShouldBe((1, 1, 0));
        var mcp = m.Tools.Single(x => x.Tool == mcpTool);
        (mcp.Toolkit, mcp.CallCount, mcp.SuccessCount, mcp.FailureCount).ShouldBe(("github", 1, 0, 1));

        m.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".cs", EditedFileDomains.Backend, 1)]);
        m.Volume!.StreamingIncrementCount.ShouldBe(4);
        m.Volume.MessageCount.ShouldBe(9);
        m.Volume.TotalBytes.ShouldBeGreaterThan(0);
        m.Process!.TurnCount.ShouldBe(1);
        m.Process.ElapsedMs.ShouldBeNull();
        AssertNoSensitiveText(run);
    }

    [TestCase("Codebuddy", "codebuddy")]
    [TestCase("Dsh", "dsh")]
    [TestCase("DeepAgents", "deepagents")]
    public void Groups_declared_not_collected_stay_empty(string folder, string providerName)
    {
        var extractor = Create(providerName);
        var m = Execute(extractor, Load(folder, "session.jsonl")).Merged;

        extractor.Capabilities.Get(TelemetryMetricGroup.StartupLoad).ShouldBe(TelemetryCollectionState.NotCollected);
        extractor.Capabilities.Get(TelemetryMetricGroup.SkillInvocations).ShouldBe(TelemetryCollectionState.NotCollected);
        extractor.Capabilities.Get(TelemetryMetricGroup.Tokens).ShouldBe(TelemetryCollectionState.NotCollected);
        extractor.Capabilities.Get(TelemetryMetricGroup.EndStatus).ShouldBe(TelemetryCollectionState.NotCollected);
        m.Startup.ShouldBeNull();
        m.LoadedSkills.ShouldBeEmpty();
        m.SkillInvocations.ShouldBeEmpty();
        m.Models.ShouldBeEmpty();
        m.EndStatus.ShouldBeNull();
        AssertAllGroupsDeclared(extractor.Capabilities);
    }

    [TestCase("codebuddy")]
    [TestCase("dsh")]
    [TestCase("deepagents")]
    public void Replayed_tool_events_carry_the_same_event_key(string providerName)
    {
        var folder = providerName switch { "codebuddy" => "Codebuddy", "dsh" => "Dsh", _ => "DeepAgents" };
        var first = Execute(Create(providerName), Load(folder, "session.jsonl"));
        var second = Execute(Create(providerName), Load(folder, "session.jsonl"));

        first.Extractions.Select(static x => x.EventKey).ShouldBe(second.Extractions.Select(static x => x.EventKey));
        first.Extractions.Count(static x => x.EventKey is not null).ShouldBeGreaterThanOrEqualTo(6);
    }

    [TestCase("codebuddy")]
    [TestCase("dsh")]
    [TestCase("deepagents")]
    public void Malformed_events_are_rejected_and_never_throw(string providerName)
    {
        AssertMalformedEventsDoNotThrow(Create(providerName), MessageTypes);
    }

    [TestCase("codebuddy")]
    public void Factory_declares_the_extractor_capabilities(string providerName)
    {
        var factory = new CodebuddyTelemetryExtractorFactory();
        factory.ProviderName.ShouldBe(providerName);
        factory.Capabilities.States.ShouldBe(factory.Create().Capabilities.States);
        new DshTelemetryExtractorFactory().ProviderName.ShouldBe("dsh");
        new DeepAgentsTelemetryExtractorFactory().ProviderName.ShouldBe("deepagents");
    }

    private static ISessionTelemetryExtractor Create(string providerName) => providerName switch
    {
        "codebuddy" => new CodebuddyTelemetryExtractorFactory().Create(),
        "dsh" => new DshTelemetryExtractorFactory().Create(),
        _ => new DeepAgentsTelemetryExtractorFactory().Create(),
    };
}
