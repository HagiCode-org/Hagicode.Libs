using HagiCode.Libs.Core.Telemetry;

namespace HagiCode.Libs.Core.Tests.Telemetry;

public sealed class SessionTelemetryMergeTests
{
    private static readonly DateTimeOffset T1 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset T2 = T1.AddMinutes(5);

    [Test]
    public void Counters_bytes_and_tokens_add()
    {
        var a = new SessionTelemetryDelta
        {
            Volume = new TelemetryInformationVolume(1, 10, 100),
            Process = new TelemetryProcessMetrics(1, 500, 1),
            Tools = [new TelemetryToolStat("Bash", "", 2, 1, 1, 30, 20, 10, 40)],
            EditedFiles = [new TelemetryEditedFileStat(".cs", "backend", 2)],
            Models = [new TelemetryModelUsage("m", 10, 20, 1, null, 0.5m)],
            SkillInvocations = [new TelemetrySkillInvocation("s", "apply", 1, T2, T2)],
        };
        var b = new SessionTelemetryDelta
        {
            Volume = new TelemetryInformationVolume(2, 5, 50),
            Process = new TelemetryProcessMetrics(2, 100, null),
            Tools = [new TelemetryToolStat("Bash", "", 3, 3, 0, 10, 50, 1, 2)],
            EditedFiles = [new TelemetryEditedFileStat(".cs", "backend", 1)],
            Models = [new TelemetryModelUsage("m", 1, 2, 3, null, 0.25m)],
            SkillInvocations = [new TelemetrySkillInvocation("s", "apply", 2, T1, T1)],
        };

        var merged = a.Merge(b);

        merged.Volume.ShouldBe(new TelemetryInformationVolume(3, 15, 150));
        merged.Process.ShouldBe(new TelemetryProcessMetrics(3, 600, 1));
        merged.Tools.ShouldBe([new TelemetryToolStat("Bash", "", 5, 4, 1, 40, 50, 11, 42)]);
        merged.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".cs", "backend", 3)]);
        merged.Models.ShouldBe([new TelemetryModelUsage("m", 11, 22, 4, null, 0.75m)]);
        merged.SkillInvocations.ShouldBe([new TelemetrySkillInvocation("s", "apply", 3, T1, T2)]);
    }

    [Test]
    public void Empty_token_field_stays_empty_and_is_not_zero()
    {
        var merged = new SessionTelemetryDelta { Models = [new TelemetryModelUsage("m", 1)] }
            .Merge(new SessionTelemetryDelta { Models = [new TelemetryModelUsage("m", 2)] });

        merged.Models[0].InputTokens.ShouldBe(3);
        merged.Models[0].CacheWriteTokens.ShouldBeNull();
        merged.Models[0].OutputTokens.ShouldBeNull();
    }

    [Test]
    public void Tool_timing_is_empty_when_neither_side_reports_it()
    {
        var merged = new SessionTelemetryDelta { Tools = [new TelemetryToolStat("t", "", 1, 1, 0)] }
            .Merge(new SessionTelemetryDelta { Tools = [new TelemetryToolStat("t", "", 1, 1, 0)] });
        merged.Tools[0].TotalElapsedMs.ShouldBeNull();
        merged.Tools[0].MaxElapsedMs.ShouldBeNull();
    }

    [Test]
    public void Loaded_skills_are_insert_or_ignore()
    {
        var skill = new TelemetryLoadedSkill("s", "own", "k");
        var merged = new SessionTelemetryDelta { LoadedSkills = [skill] }
            .Merge(new SessionTelemetryDelta { LoadedSkills = [skill, new TelemetryLoadedSkill("s", "global")] });
        merged.LoadedSkills.Count.ShouldBe(2);
    }

    [Test]
    public void Timestamps_take_min_and_max()
    {
        var merged = new SessionTelemetryDelta { StartedAtUtc = T2, LastEventAtUtc = T1 }
            .Merge(new SessionTelemetryDelta { StartedAtUtc = T1, LastEventAtUtc = T2 });
        merged.StartedAtUtc.ShouldBe(T1);
        merged.LastEventAtUtc.ShouldBe(T2);
    }

    [TestCase(SessionTelemetryEndStatus.Running, SessionTelemetryEndStatus.Interrupted, SessionTelemetryEndStatus.Interrupted)]
    [TestCase(SessionTelemetryEndStatus.Interrupted, SessionTelemetryEndStatus.Running, SessionTelemetryEndStatus.Interrupted)]
    [TestCase(SessionTelemetryEndStatus.Interrupted, SessionTelemetryEndStatus.Completed, SessionTelemetryEndStatus.Completed)]
    [TestCase(SessionTelemetryEndStatus.Failed, SessionTelemetryEndStatus.Running, SessionTelemetryEndStatus.Failed)]
    public void End_status_only_moves_forward(SessionTelemetryEndStatus a, SessionTelemetryEndStatus b, SessionTelemetryEndStatus expected)
    {
        new SessionTelemetryDelta { EndStatus = a }.Merge(new SessionTelemetryDelta { EndStatus = b }).EndStatus.ShouldBe(expected);
        new SessionTelemetryDelta { EndStatus = b }.Merge(new SessionTelemetryDelta { EndStatus = a }).EndStatus.ShouldBe(expected);
    }

    [Test]
    public void Extension_counters_add_and_namespaces_do_not_collide()
    {
        var merged = new SessionTelemetryDelta { Extensions = [new TelemetryExtension("a", "hits", 1), new TelemetryExtension("b", "hits", 10)] }
            .Merge(new SessionTelemetryDelta { Extensions = [new TelemetryExtension("a", "hits", 2), new TelemetryExtension("a", "mode", Label: "x")] });
        merged.Extensions.ShouldContain(new TelemetryExtension("a", "hits", 3));
        merged.Extensions.ShouldContain(new TelemetryExtension("b", "hits", 10));
        merged.Extensions.ShouldContain(new TelemetryExtension("a", "mode", Label: "x"));
        merged.Extensions.Count.ShouldBe(3);
    }

    [Test]
    public void Completeness_merges_to_partial_when_sides_disagree()
    {
        var merged = new SessionTelemetryDelta { Completeness = TelemetryCompleteness.For(TelemetryMetricGroup.Tokens, TelemetryCollectionState.Collected) }
            .Merge(new SessionTelemetryDelta { Completeness = TelemetryCompleteness.For(TelemetryMetricGroup.Tokens, TelemetryCollectionState.NotCollected) })
            .Merge(new SessionTelemetryDelta { Completeness = TelemetryCompleteness.For(TelemetryMetricGroup.Turns, TelemetryCollectionState.Collected) });
        merged.Completeness.Get(TelemetryMetricGroup.Tokens).ShouldBe(TelemetryCollectionState.Partial);
        merged.Completeness.Get(TelemetryMetricGroup.Turns).ShouldBe(TelemetryCollectionState.Collected);
        merged.Completeness.Get(TelemetryMetricGroup.EditedFiles).ShouldBeNull();
    }

    [Test]
    public void Merge_is_order_independent()
    {
        var deltas = new[]
        {
            new SessionTelemetryDelta
            {
                Startup = new TelemetryStartupFacts("hero", "cli", null, "", "apply"),
                Tools = [new TelemetryToolStat("a", "mcp", 1, 1, 0, 5, 5, 1, 1)],
                Models = [new TelemetryModelUsage("m", 1, null)],
                EndStatus = SessionTelemetryEndStatus.Interrupted,
                Extensions = [new TelemetryExtension("n", "k", 1)],
            },
            new SessionTelemetryDelta
            {
                Startup = new TelemetryStartupFacts(null, null, "model", null, null),
                Tools = [new TelemetryToolStat("a", "mcp", 2, 1, 1, null, null, 3, 3), new TelemetryToolStat("b", "", 1, 1, 0)],
                Models = [new TelemetryModelUsage("m", 2, 5), new TelemetryModelUsage("n", 1)],
                EndStatus = SessionTelemetryEndStatus.Completed,
            },
            new SessionTelemetryDelta
            {
                EditedFiles = [new TelemetryEditedFileStat(".md", "docs", 1)],
                Volume = new TelemetryInformationVolume(1, 2, 3),
                Extensions = [new TelemetryExtension("n", "k", 4), new TelemetryExtension("n", "l", Label: "z")],
            },
        };

        var expected = deltas.Aggregate(SessionTelemetryDelta.Empty, static (x, y) => x.Merge(y));
        foreach (var permutation in Permutations(deltas))
        {
            var actual = permutation.Aggregate(SessionTelemetryDelta.Empty, static (x, y) => x.Merge(y));
            Describe(actual).ShouldBe(Describe(expected));
        }

        // Grouping must not matter either.
        Describe(deltas[0].Merge(deltas[1].Merge(deltas[2]))).ShouldBe(Describe(expected));
    }

    private static string Describe(SessionTelemetryDelta d) => string.Join('|',
        d.Startup, string.Join(',', d.LoadedSkills), string.Join(',', d.SkillInvocations), string.Join(',', d.Tools),
        string.Join(',', d.EditedFiles), string.Join(',', d.Models), d.Volume, d.Process, d.EndStatus, d.StartedAtUtc,
        d.LastEventAtUtc, string.Join(',', d.Extensions),
        string.Join(',', d.Completeness.States.OrderBy(static x => x.Key).Select(static x => $"{x.Key}={x.Value}")));

    private static IEnumerable<T[]> Permutations<T>(T[] items)
    {
        if (items.Length <= 1)
        {
            yield return items;
            yield break;
        }

        for (var i = 0; i < items.Length; i++)
        {
            var rest = items.Where((_, index) => index != i).ToArray();
            foreach (var tail in Permutations(rest))
            {
                yield return [items[i], .. tail];
            }
        }
    }
}
