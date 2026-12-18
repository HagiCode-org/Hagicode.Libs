using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

/// <summary>
/// Shared checks for the ACP-based extractors of batch B. Fixtures are raw ACP frames replayed through the provider's own mapper,
/// so the extractor is pinned to what the provider really emits. Each derived fixture supplies the mapper and the expectations.
/// </summary>
public abstract class AcpBatchBTelemetryExtractorTestBase
{
    protected abstract string FixtureDirectory { get; }

    protected abstract string ExpectedProviderName { get; }

    protected abstract ISessionTelemetryExtractorFactory CreateFactory();

    protected abstract IReadOnlyList<CliMessage> Normalize(JsonElement notification);

    protected abstract CliMessage Terminal(JsonElement promptResult);

    /// <summary>The model name the fixture usage resolves to.</summary>
    protected virtual string ExpectedModel => "unknown";

    /// <summary>The cost the fixture reports, or <see langword="null" /> when the provider reports none.</summary>
    protected virtual decimal? ExpectedCost => null;

    protected virtual long ExpectedCacheReadTokens => 0;

    /// <summary>The cache write tokens the fixture reports, or <see langword="null" /> when the provider does not report them.</summary>
    protected virtual long? ExpectedCacheWriteTokens => null;

    /// <summary>Whether the provider's mapper passes thought chunks on (Hermes drops them, so they cannot be counted).</summary>
    protected virtual bool ThoughtsReachTheStream => true;

    protected virtual SessionTelemetryEndStatus? ExpectedEndStatusOfErrorStopReason => SessionTelemetryEndStatus.Failed;

    protected abstract IReadOnlyDictionary<TelemetryMetricGroup, TelemetryCollectionState> ExpectedCapabilities { get; }

    [Test]
    public void Factory_declares_every_group_as_documented()
    {
        var factory = CreateFactory();
        factory.ProviderName.ShouldBe(ExpectedProviderName);
        foreach (var group in Enum.GetValues<TelemetryMetricGroup>())
        {
            factory.Capabilities.Get(group).ShouldBe(ExpectedCapabilities[group], group.ToString());
        }
    }

    [Test]
    public void Tool_turn_extracts_every_group_declared_collected_or_partial()
    {
        var (extractions, merged) = Replay("tool-turn.jsonl");

        // Information volume: two assistant messages (split by tool calls), four increments (one thought + three text chunks).
        merged.Volume.ShouldNotBeNull();
        merged.Volume!.MessageCount.ShouldBe(2);
        merged.Volume.StreamingIncrementCount.ShouldBe(ThoughtsReachTheStream ? 4 : 3);
        merged.Volume.TotalBytes.ShouldBe(
            (ThoughtsReachTheStream ? System.Text.Encoding.UTF8.GetByteCount("SENTINEL-TEXT thinking") : 0) + System.Text.Encoding.UTF8.GetByteCount("Hello SENTINEL-TEXT ")
            + System.Text.Encoding.UTF8.GetByteCount("world") + System.Text.Encoding.UTF8.GetByteCount("Done"));

        // Tool calls: counts, outcomes, measured timing, byte lengths, MCP toolkit.
        var shell = merged.Tools.Single(static x => x.Tool == "shell");
        shell.CallCount.ShouldBe(1);
        shell.SuccessCount.ShouldBe(1);
        shell.FailureCount.ShouldBe(0);
        shell.TotalElapsedMs.ShouldBe(100);
        shell.MaxElapsedMs.ShouldBe(100);
        shell.InputBytes.ShouldBeGreaterThan(0);
        shell.OutputBytes.ShouldBeGreaterThan(0);
        var edit = merged.Tools.Single(static x => x.Tool == "edit");
        (edit.CallCount, edit.SuccessCount).ShouldBe((1, 1));
        var mcp = merged.Tools.Single(static x => x.Tool == "mcp__docs__search");
        mcp.Toolkit.ShouldBe("docs");
        (mcp.CallCount, mcp.SuccessCount, mcp.FailureCount).ShouldBe((1, 0, 1));

        // Edited files: the same path in locations and diff counts once, classified, path discarded.
        merged.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".cs", EditedFileDomains.Backend, 1)]);

        // Tokens: only what the stream reports. A field the provider does not report stays empty, not zero.
        var model = merged.Models.Single();
        model.Model.ShouldBe(ExpectedModel);
        model.InputTokens.ShouldBe(1000);
        model.OutputTokens.ShouldBe(50);
        model.CacheReadTokens.ShouldBe(ExpectedCacheReadTokens == 0 ? null : ExpectedCacheReadTokens);
        model.CacheWriteTokens.ShouldBe(ExpectedCacheWriteTokens);
        model.EstimatedCostUsd.ShouldBe(ExpectedCost);

        // Turns and end status.
        merged.Process.ShouldBe(new TelemetryProcessMetrics(TurnCount: 1));
        merged.EndStatus.ShouldBeNull();

        // Event keys make replay after resume dedupable.
        extractions.Select(static x => x.EventKey).ShouldContain("tool:t1:start");
        extractions.Select(static x => x.EventKey).ShouldContain("tool:t1:end");
    }

    [Test]
    public void Groups_declared_not_collected_stay_empty()
    {
        var (_, merged) = Replay("tool-turn.jsonl");

        merged.Startup.ShouldBeNull();
        merged.LoadedSkills.ShouldBeEmpty();
        merged.SkillInvocations.ShouldBeEmpty();
        merged.Extensions.ShouldBeEmpty();
        merged.Completeness.States.ShouldBeEmpty();
    }

    [Test]
    public void Failed_turn_without_usage_leaves_tokens_empty_and_marks_the_end_status()
    {
        var (_, merged) = Replay("failed-turn-no-usage.jsonl");

        merged.Models.ShouldBeEmpty();
        merged.Process.ShouldBe(new TelemetryProcessMetrics(TurnCount: 1));
        merged.EndStatus.ShouldBe(ExpectedEndStatusOfErrorStopReason);
        merged.Volume!.MessageCount.ShouldBe(1);
    }

    [Test]
    public void Output_holds_no_message_command_or_path_text()
    {
        var (extractions, _) = Replay("tool-turn.jsonl");

        var json = JsonSerializer.Serialize(extractions.Select(static x => new { x.Delta, x.EventKey }), new JsonSerializerOptions { WriteIndented = false });
        foreach (var forbidden in new[] { "sentinel", "rm -rf", "Hello", "thinking", "Project", "secret", "/home" })
        {
            json.Contains(forbidden, StringComparison.OrdinalIgnoreCase).ShouldBeFalse($"output leaked '{forbidden}'");
        }
    }

    [Test]
    public void Malformed_events_are_rejected_without_throwing_and_mark_collected_groups_partial()
    {
        var extractor = CreateFactory().Create();
        using var number = JsonDocument.Parse("42");
        var malformed = new[]
        {
            new CliMessage("tool.call", number.RootElement.Clone()),
            new CliMessage("tool.update", default),
            new CliMessage("terminal.completed", default),
            new CliMessage("assistant", number.RootElement.Clone()),
        };

        foreach (var message in malformed)
        {
            var result = Should.NotThrow(() => extractor.Extract(message));
            result.RejectedCount.ShouldBe(1);
            result.Delta.Completeness.Get(TelemetryMetricGroup.ToolCalls).ShouldBe(TelemetryCollectionState.Partial);
            result.Delta.Completeness.Get(TelemetryMetricGroup.StartupLoad).ShouldBeNull();
            result.Delta.Completeness.Get(TelemetryMetricGroup.SkillInvocations).ShouldBeNull();
        }

        Should.NotThrow(() => extractor.Extract(null!)).RejectedCount.ShouldBe(1);
        extractor.Extract(new CliMessage("session.started", JsonDocument.Parse("{}").RootElement.Clone())).RejectedCount.ShouldBe(0);
    }

    private (List<TelemetryExtraction> Extractions, SessionTelemetryDelta Merged) Replay(string fixture)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Telemetry", FixtureDirectory, fixture);
        var clock = new SteppingTimeProvider(TimeSpan.FromMilliseconds(100));
        var extractor = CreateExtractor(clock);
        var extractions = new List<TelemetryExtraction>();
        foreach (var line in File.ReadLines(path).Where(static x => x.Length > 0))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement.Clone();
            if (root.TryGetProperty("fixtureHeader", out _))
            {
                continue;
            }

            var messages = root.TryGetProperty("promptResult", out var promptResult)
                ? [Terminal(promptResult.Clone())]
                : Normalize(root.GetProperty("params").Clone());
            foreach (var message in messages)
            {
                extractions.Add(extractor.Extract(message));
            }
        }

        var merged = extractions.Aggregate(SessionTelemetryDelta.Empty, static (acc, x) => acc.Merge(x.Delta));
        return (extractions, merged);
    }

    /// <summary>Creates the extractor with a stepping clock so tool timing is deterministic.</summary>
    protected abstract ISessionTelemetryExtractor CreateExtractor(TimeProvider clock);

    /// <summary>A clock that advances by a fixed step on every read.</summary>
    private sealed class SteppingTimeProvider(TimeSpan step) : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            var current = _now;
            _now += step;
            return current;
        }
    }
}
