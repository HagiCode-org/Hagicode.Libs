using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Copilot;
using static HagiCode.Libs.Providers.Tests.Telemetry.BatchATelemetryFixtures;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

public sealed class CopilotTelemetryExtractorTests
{
    [Test]
    public void Extracts_every_metric_the_stream_provides()
    {
        var extractor = new CopilotTelemetryExtractorFactory().Create();
        var run = Execute(extractor, Load("Copilot", "session.jsonl"));
        var m = run.Merged;

        extractor.ProviderName.ShouldBe("copilot");
        run.Rejected.ShouldBe(0);

        m.LoadedSkills.ShouldBe([new TelemetryLoadedSkill("impeccable", "plugin"), new TelemetryLoadedSkill("openspec-apply", "project")]);
        m.SkillInvocations.ShouldBe([new TelemetrySkillInvocation("openspec-apply", string.Empty, 2)]);

        m.Tools.Count.ShouldBe(3);
        var bash = m.Tools.Single(x => x.Tool == "bash");
        (bash.CallCount, bash.SuccessCount, bash.FailureCount).ShouldBe((1, 1, 0));
        bash.InputBytes.ShouldBeGreaterThan(0);
        bash.OutputBytes.ShouldBe($"{Sentinel}-out".Length);
        bash.TotalElapsedMs.ShouldBeNull();
        var view = m.Tools.Single(x => x.Tool == "view");
        (view.CallCount, view.SuccessCount, view.FailureCount).ShouldBe((1, 0, 1));

        m.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".cs", EditedFileDomains.Backend, 1)]);
        m.Volume.ShouldBe(new TelemetryInformationVolume(1, 2, 2 * $"{Sentinel}-a".Length));
        m.Models.ShouldBe([new TelemetryModelUsage("gpt-5", 1300, 350, 800, null, null)]);
        m.Process!.TurnCount.ShouldBe(1);
        AssertNoSensitiveText(run);
    }

    [Test]
    public void Groups_declared_not_collected_stay_empty()
    {
        var extractor = new CopilotTelemetryExtractor();
        var m = Execute(extractor, Load("Copilot", "session.jsonl")).Merged;

        extractor.Capabilities.Get(TelemetryMetricGroup.EndStatus).ShouldBe(TelemetryCollectionState.NotCollected);
        extractor.Capabilities.Get(TelemetryMetricGroup.SkillInvocations).ShouldBe(TelemetryCollectionState.Collected);
        extractor.Capabilities.Get(TelemetryMetricGroup.StartupLoad).ShouldBe(TelemetryCollectionState.Partial);
        m.EndStatus.ShouldBeNull();
        // Only the model is known at startup (taken from the first usage event); Hero, scenario key and phase stay empty.
        m.Startup.ShouldBe(new TelemetryStartupFacts(Model: m.Models[0].Model));
        m.Models[0].EstimatedCostUsd.ShouldBeNull();
        m.Models[0].CacheWriteTokens.ShouldBeNull();
        m.Process!.ElapsedMs.ShouldBeNull();
        AssertAllGroupsDeclared(extractor.Capabilities);
    }

    [Test]
    public void Usage_events_carry_a_stable_key_so_a_replay_is_not_counted_twice()
    {
        var run = Execute(new CopilotTelemetryExtractor(), Load("Copilot", "session.jsonl"));
        var keys = run.Extractions.Select(static x => x.EventKey).Where(static x => x is not null).ToArray();
        keys.ShouldContain("copilot:usage:e5");
        keys.ShouldContain("copilot:usage:e6");
        keys.ShouldContain("copilot:tool:c1:completed");
        keys.Distinct().Count().ShouldBe(keys.Length);
    }

    [Test]
    public void Uninteresting_raw_events_and_unmatched_tool_completion_are_tolerated()
    {
        var extractor = new CopilotTelemetryExtractor();
        var raw = extractor.Extract(new CliMessage("event.raw", JsonSerializer.SerializeToElement(new { type = "event.raw", raw_event_type = "PromptCacheBreakEvent", text = "{}" })));
        raw.Delta.IsEmpty.ShouldBeTrue();
        var completion = extractor.Extract(new CliMessage("tool.completed", JsonSerializer.SerializeToElement(new { type = "tool.completed", tool_call_id = "x", text = "t", failed = false })));
        completion.RejectedCount.ShouldBe(0);
        completion.Delta.Tools.Sum(static x => x.CallCount).ShouldBe(1);
    }

    [Test]
    public void Malformed_events_are_rejected_and_never_throw()
    {
        var extractor = new CopilotTelemetryExtractor();
        AssertMalformedEventsDoNotThrow(extractor, "assistant", "tool.started", "tool.completed", "event.raw");

        var brokenJson = extractor.Extract(new CliMessage("event.raw", JsonSerializer.SerializeToElement(new { type = "event.raw", raw_event_type = "AssistantUsageEvent", text = "{not json" })));
        brokenJson.RejectedCount.ShouldBe(1);
        brokenJson.Delta.Completeness.Get(TelemetryMetricGroup.Tokens).ShouldBe(TelemetryCollectionState.Partial);
    }

    [Test]
    public void First_usage_model_becomes_the_startup_model_once()
    {
        var extractor = new CopilotTelemetryExtractor();
        CliMessage Usage(string id, string model) => new("event.raw", JsonSerializer.SerializeToElement(new
        {
            type = "event.raw",
            raw_event_type = "AssistantUsageEvent",
            text = JsonSerializer.Serialize(new { id, data = new { model, inputTokens = 10, outputTokens = 2 } }),
        }));

        var first = extractor.Extract(Usage("u1", "gpt-6.2-sol"));
        var second = extractor.Extract(Usage("u2", "claude-opus-5.5"));

        first.Delta.Startup.ShouldBe(new TelemetryStartupFacts(Model: "gpt-6.2-sol"));
        second.Delta.Startup.ShouldBeNull();
        second.Delta.Models.Single().Model.ShouldBe("claude-opus-5.5");
    }
}
