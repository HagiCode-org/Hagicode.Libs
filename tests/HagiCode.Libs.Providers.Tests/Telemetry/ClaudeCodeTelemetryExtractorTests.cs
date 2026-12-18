using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.ClaudeCode;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

public sealed class ClaudeCodeTelemetryExtractorTests
{
    private const string Sentinel = "SECRET-SENTINEL-TEXT";

    private static IEnumerable<CliMessage> Load(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Telemetry", "ClaudeCode", name);
        foreach (var line in File.ReadLines(path).Where(static x => !string.IsNullOrWhiteSpace(x)))
        {
            var content = JsonDocument.Parse(line).RootElement.Clone();
            var type = content.GetProperty("type").GetString()!;
            var message = new CliMessage(type, content);
            if (CliMessage.TryReadPayloadTimestamp(content, out var at))
            {
                message = message with { EventTimestamp = at };
            }

            yield return message;
        }
    }

    private static (List<TelemetryExtraction> Extractions, SessionTelemetryDelta Total) Run(string fixture)
    {
        var extractor = new ClaudeCodeTelemetryExtractorFactory().Create();
        var extractions = Load(fixture).Select(extractor.Extract).ToList();
        var total = extractions.Aggregate(SessionTelemetryDelta.Empty, static (x, y) => x.Merge(y.Delta));
        return (extractions, total);
    }

    [Test]
    public void Factory_matches_the_provider_name_and_declares_every_group()
    {
        var factory = new ClaudeCodeTelemetryExtractorFactory();
        factory.ProviderName.ShouldBe(new ClaudeCodeProvider(new HagiCode.Libs.Core.Discovery.CliExecutableResolver(), new HagiCode.Libs.Core.Process.CliProcessManager()).Name);
        foreach (var group in Enum.GetValues<TelemetryMetricGroup>())
        {
            factory.Capabilities.Get(group).ShouldBe(TelemetryCollectionState.Collected);
        }
    }

    [Test]
    public void Startup_load_comes_from_the_init_message()
    {
        var (_, total) = Run("session.jsonl");

        total.Startup.ShouldNotBeNull();
        total.Startup!.Model.ShouldBe("claude-sonnet-5");
        total.Startup.AgentCli.ShouldBe("claude-code");
        total.LoadedSkills.Select(static x => x.Name).ShouldBe(["hagi:brainstorming", "local-skill", "openspec-apply"]);
        total.StartedAtUtc.ShouldBe(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        total.LastEventAtUtc.ShouldBe(new DateTimeOffset(2026, 12, 1, 10, 0, 10, TimeSpan.Zero));
    }

    [Test]
    public void Skill_invocations_are_counted_by_skill_name()
    {
        var (_, total) = Run("session.jsonl");

        total.SkillInvocations.Count.ShouldBe(1);
        total.SkillInvocations[0].Name.ShouldBe("openspec-apply");
        total.SkillInvocations[0].Count.ShouldBe(1);
        total.LoadedSkills.Any(static x => x.Name == "openspec-apply").ShouldBeTrue();
    }

    [Test]
    public void Tools_are_aggregated_with_outcome_timing_volume_and_toolkit()
    {
        var (_, total) = Run("session.jsonl");

        var bash = total.Tools.Single(static x => x.Tool == "Bash");
        bash.CallCount.ShouldBe(1);
        bash.SuccessCount.ShouldBe(1);
        bash.FailureCount.ShouldBe(0);
        bash.TotalElapsedMs.ShouldBe(1000);
        bash.InputBytes.ShouldBeGreaterThan(0);
        bash.OutputBytes.ShouldBe(System.Text.Encoding.UTF8.GetByteCount($"{Sentinel} output line"));

        var write = total.Tools.Single(static x => x.Tool == "Write");
        write.FailureCount.ShouldBe(1);
        write.SuccessCount.ShouldBe(0);

        var mcp = total.Tools.Single(static x => x.Tool == "mcp__shadcn__search_items");
        mcp.Toolkit.ShouldBe("shadcn");
        mcp.SuccessCount.ShouldBe(1);
        total.Tools.Sum(static x => x.CallCount).ShouldBe(5);
    }

    [Test]
    public void Only_successful_edits_are_bucketed_and_paths_are_dropped()
    {
        var (_, total) = Run("session.jsonl");

        total.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".cs", "backend", 1)]);
    }

    [Test]
    public void Information_volume_counts_messages_apart_from_streaming_increments()
    {
        var (_, total) = Run("session.jsonl");

        total.Volume.ShouldNotBeNull();
        total.Volume!.StreamingIncrementCount.ShouldBe(2);
        // Four assistant messages (msg_2 arrives in two events but counts once), three tool-result user messages
        // (the replayed prompt is ignored) and the result message.
        total.Volume.MessageCount.ShouldBe(4 + 3 + 1);
        total.Volume.TotalBytes.ShouldBeGreaterThan(0);
    }

    [Test]
    public void Tokens_are_per_model_without_double_counting_split_messages()
    {
        var (_, total) = Run("session.jsonl");

        var sonnet = total.Models.Single(static x => x.Model == "claude-sonnet-5");
        // msg_1 100/10, msg_2 first event 120/20 then 120/30 counts once as 120/30, msg_3 130/15.
        sonnet.InputTokens.ShouldBe(100 + 120 + 130);
        sonnet.OutputTokens.ShouldBe(10 + 30 + 15);
        sonnet.CacheReadTokens.ShouldBe(50 + 60);
        sonnet.CacheWriteTokens.ShouldBe(5);
        sonnet.EstimatedCostUsd.ShouldBe(0.4m);

        var opus = total.Models.Single(static x => x.Model == "claude-opus-5");
        opus.InputTokens.ShouldBe(7);
        opus.OutputTokens.ShouldBe(3);
        opus.CacheWriteTokens.ShouldBe(0);
        opus.EstimatedCostUsd.ShouldBe(0.1m);
    }

    [Test]
    public void Result_gives_turns_elapsed_and_end_status()
    {
        var (_, total) = Run("session.jsonl");

        total.Process.ShouldBe(new TelemetryProcessMetrics(4, 10000, null));
        total.EndStatus.ShouldBe(SessionTelemetryEndStatus.Completed);
    }

    [Test]
    public void Error_result_is_a_failed_session()
    {
        var extractor = new ClaudeCodeTelemetryExtractor();
        var content = JsonDocument.Parse("""{"type":"result","subtype":"error_during_execution","is_error":true,"total_cost_usd":0.2}""").RootElement.Clone();

        var delta = extractor.Extract(new CliMessage("result", content)).Delta;

        delta.EndStatus.ShouldBe(SessionTelemetryEndStatus.Failed);
        delta.Models.Single().Model.ShouldBe("unknown");
    }

    [Test]
    public void Event_keys_let_the_host_dedupe_replayed_events()
    {
        var (extractions, _) = Run("session.jsonl");

        extractions.Count(static x => x.EventKey is not null).ShouldBeGreaterThan(5);
        extractions.Where(static x => x.EventKey is not null).Select(static x => x.EventKey).ShouldBeUnique();
    }

    [Test]
    public void Output_carries_no_message_command_or_path_text()
    {
        var (extractions, total) = Run("session.jsonl");

        var dump = string.Join('\n', extractions.Select(static x => Dump(x.Delta) + x.EventKey)) + Dump(total);

        dump.ShouldNotContain(Sentinel);
        dump.ShouldNotContain("alice");
        dump.ShouldNotContain("passwords");
        dump.ShouldNotContain("Foo.cs");
        dump.ShouldNotContain("common.yaml");
        dump.ShouldNotContain("button");
    }

    [Test]
    public void Malformed_and_unknown_events_are_rejected_without_throwing()
    {
        var (extractions, total) = Run("malformed.jsonl");

        extractions.Count.ShouldBe(6);
        extractions[0].RejectedCount.ShouldBe(1);
        extractions[1].RejectedCount.ShouldBe(1);
        extractions[2].RejectedCount.ShouldBe(1);
        extractions[4].RejectedCount.ShouldBe(0); // unknown event kinds are ignored, not rejected
        extractions[4].Delta.IsEmpty.ShouldBeTrue();
        extractions.Sum(static x => x.RejectedCount).ShouldBeGreaterThanOrEqualTo(3);
        total.Completeness.Get(TelemetryMetricGroup.ToolCalls).ShouldBe(TelemetryCollectionState.Partial);
        total.Completeness.Get(TelemetryMetricGroup.InformationVolume).ShouldBe(TelemetryCollectionState.Partial);
    }

    [Test]
    public void Non_object_content_does_not_throw()
    {
        var extractor = new ClaudeCodeTelemetryExtractor();
        var content = JsonDocument.Parse("[1,2,3]").RootElement.Clone();

        var result = extractor.Extract(new CliMessage("assistant", content));

        result.RejectedCount.ShouldBe(1);
    }

    private static string Dump(SessionTelemetryDelta d) => string.Join('|',
        d.Startup, string.Join(',', d.LoadedSkills), string.Join(',', d.SkillInvocations), string.Join(',', d.Tools),
        string.Join(',', d.EditedFiles), string.Join(',', d.Models), d.Volume, d.Process, d.EndStatus,
        string.Join(',', d.Extensions));
}
