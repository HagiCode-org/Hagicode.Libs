using System.Text.Json.Nodes;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Codex;
using ManagedCode.CodexSharpSDK.Models;
using static HagiCode.Libs.Providers.Tests.Telemetry.BatchATelemetryFixtures;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

public sealed class CodexTelemetryExtractorTests
{
    [Test]
    public void Extracts_every_metric_the_exec_stream_provides()
    {
        var extractor = new CodexTelemetryExtractorFactory().Create();
        var run = Execute(extractor, Load("Codex", "exec-turn.jsonl"));
        var m = run.Merged;

        extractor.ProviderName.ShouldBe("codex");
        run.Rejected.ShouldBe(0);
        m.Process!.TurnCount.ShouldBe(1);

        var command = m.Tools.Single(x => x.Tool == "command_execution");
        (command.CallCount, command.SuccessCount, command.FailureCount).ShouldBe((2, 1, 1));
        command.InputBytes.ShouldBe("cat SECRET-SENTINEL-cmd".Length + "false".Length);
        command.OutputBytes.ShouldBe("SECRET-SENTINEL-out".Length);
        command.TotalElapsedMs.ShouldBeNull();
        var file = m.Tools.Single(x => x.Tool == "file_change");
        (file.CallCount, file.SuccessCount, file.FailureCount).ShouldBe((1, 1, 0));
        var mcp = m.Tools.Single(x => x.Tool == "search");
        (mcp.Toolkit, mcp.CallCount, mcp.SuccessCount).ShouldBe(("docs", 1, 1));
        mcp.InputBytes.ShouldBeGreaterThan(0);
        mcp.OutputBytes.ShouldBeGreaterThan(0);

        m.EditedFiles.ShouldBe(
        [
            new TelemetryEditedFileStat(".cs", EditedFileDomains.Backend, 1),
            new TelemetryEditedFileStat(".ts", EditedFileDomains.Test, 1),
        ]);
        m.Volume.ShouldBe(new TelemetryInformationVolume(1, 1, "SECRET-SENTINEL-answer".Length));
        m.Models.ShouldBe([new TelemetryModelUsage("unknown", 100, 25, 40, null, null)]);
        AssertNoSensitiveText(run);
    }

    [Test]
    public void Typed_thread_events_give_the_same_tool_and_token_facts()
    {
        var extractor = new CodexTelemetryExtractor();
        var extractions = new[]
        {
            extractor.Extract(new TurnStartedEvent()),
            extractor.Extract(new ItemStartedEvent(new CommandExecutionItem("i1", $"cat {Sentinel}", string.Empty, null, CommandExecutionStatus.InProgress))),
            extractor.Extract(new ItemCompletedEvent(new CommandExecutionItem("i1", $"cat {Sentinel}", $"{Sentinel}-out", 0, CommandExecutionStatus.Completed))),
            extractor.Extract(new ItemCompletedEvent(new CommandExecutionItem("i2", "false", string.Empty, 2, CommandExecutionStatus.Completed))),
            extractor.Extract(new ItemCompletedEvent(new FileChangeItem("i3", [new FileUpdateChange($"/home/alice/{Sentinel}/Program.cs", PatchChangeKind.Update)], PatchApplyStatus.Completed))),
            extractor.Extract(new ItemCompletedEvent(new McpToolCallItem("i4", "docs", "search", JsonNode.Parse("{\"q\":\"x\"}"), new McpToolCallResult([JsonNode.Parse("{\"text\":\"y\"}")!], null), null, McpToolCallStatus.Completed))),
            extractor.Extract(new ItemCompletedEvent(new AgentMessageItem("i5", $"{Sentinel}-answer"))),
            extractor.Extract(new TurnCompletedEvent(new Usage(10, 4, 6), $"{Sentinel}-result")),
        };
        var run = new Run(extractions.Aggregate(SessionTelemetryDelta.Empty, static (acc, x) => acc.Merge(x.Delta)), extractions);

        var command = run.Merged.Tools.Single(x => x.Tool == "command_execution");
        (command.CallCount, command.SuccessCount, command.FailureCount).ShouldBe((2, 1, 1));
        run.Merged.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".cs", EditedFileDomains.Backend, 1)]);
        run.Merged.Models.ShouldBe([new TelemetryModelUsage("unknown", 10, 6, 4, null, null)]);
        run.Merged.Volume!.MessageCount.ShouldBe(1);
        run.Merged.Process!.TurnCount.ShouldBe(1);
        AssertNoSensitiveText(run);
    }

    [Test]
    public void Groups_declared_not_collected_stay_empty()
    {
        var extractor = new CodexTelemetryExtractor();
        var m = Execute(extractor, Load("Codex", "exec-turn.jsonl")).Merged;

        extractor.Capabilities.Get(TelemetryMetricGroup.StartupLoad).ShouldBe(TelemetryCollectionState.NotCollected);
        extractor.Capabilities.Get(TelemetryMetricGroup.SkillInvocations).ShouldBe(TelemetryCollectionState.NotCollected);
        extractor.Capabilities.Get(TelemetryMetricGroup.EndStatus).ShouldBe(TelemetryCollectionState.NotCollected);
        extractor.Capabilities.Get(TelemetryMetricGroup.Tokens).ShouldBe(TelemetryCollectionState.Partial);
        m.Startup.ShouldBeNull();
        m.LoadedSkills.ShouldBeEmpty();
        m.SkillInvocations.ShouldBeEmpty();
        m.EndStatus.ShouldBeNull();
        m.Models[0].CacheWriteTokens.ShouldBeNull();
        m.Models[0].EstimatedCostUsd.ShouldBeNull();
        AssertAllGroupsDeclared(extractor.Capabilities);
    }

    [Test]
    public void Replayed_items_carry_stable_event_keys()
    {
        var first = Execute(new CodexTelemetryExtractor(), Load("Codex", "exec-turn.jsonl"));
        var second = Execute(new CodexTelemetryExtractor(), Load("Codex", "exec-turn.jsonl"));
        first.Extractions.Select(static x => x.EventKey).ShouldBe(second.Extractions.Select(static x => x.EventKey));
        first.Extractions.Select(static x => x.EventKey).ShouldContain("codex:i1:completed");
    }

    [Test]
    public void Malformed_events_are_rejected_and_never_throw()
    {
        AssertMalformedEventsDoNotThrow(new CodexTelemetryExtractor(), "item.completed", "turn.completed", "item.started");
        var missingItem = new CodexTelemetryExtractor().Extract(new HagiCode.Libs.Core.Transport.CliMessage("item.completed", System.Text.Json.JsonSerializer.SerializeToElement(new { type = "item.completed" })));
        missingItem.RejectedCount.ShouldBe(1);
    }
}
