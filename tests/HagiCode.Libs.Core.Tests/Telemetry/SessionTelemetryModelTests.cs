using HagiCode.Libs.Core.Telemetry;

namespace HagiCode.Libs.Core.Tests.Telemetry;

public sealed class SessionTelemetryModelTests
{
    [Test]
    public void Delta_can_hold_every_metric_group()
    {
        var at = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var delta = new SessionTelemetryDelta
        {
            Startup = new TelemetryStartupFacts("hero-a", "claude-code", "sonnet", "", "apply"),
            LoadedSkills = [new TelemetryLoadedSkill("skill-a", "own", "kit-1")],
            SkillInvocations = [new TelemetrySkillInvocation("skill-a", "apply", 1, at, at)],
            Tools = [new TelemetryToolStat("Bash", "", 1, 1, 0, 10, 10, 5, 7)],
            EditedFiles = [new TelemetryEditedFileStat(".cs", EditedFileDomains.Backend, 1)],
            Models = [new TelemetryModelUsage("sonnet", 1, 2, null, null, 0.01m)],
            Volume = new TelemetryInformationVolume(1, 20, 300),
            Process = new TelemetryProcessMetrics(1, 1000, 0),
            EndStatus = SessionTelemetryEndStatus.Running,
            StartedAtUtc = at,
            LastEventAtUtc = at,
            Extensions = [new TelemetryExtension("kit-loading", "hits", 1)],
            Completeness = TelemetryCompleteness.ForAll(TelemetryCollectionState.Collected),
        };

        delta.IsEmpty.ShouldBeFalse();
        SessionTelemetryDelta.Empty.IsEmpty.ShouldBeTrue();
        var snapshot = SessionTelemetrySnapshot.CreateEmpty("s1").Apply(delta);
        snapshot.Versions.ShouldBe(SessionTelemetryVersions.Current);
        snapshot.StartedAtUtc.ShouldBe(at);
        snapshot.EndStatus.ShouldBe(SessionTelemetryEndStatus.Running);
        snapshot.Metrics.Completeness.States.Count.ShouldBe(Enum.GetValues<TelemetryMetricGroup>().Length);
    }

    [Test]
    public void Snapshot_keeps_the_versions_it_was_written_with()
    {
        var old = new SessionTelemetrySnapshot("s1", new SessionTelemetryVersions(0, "0.9"), SessionTelemetryDelta.Empty);
        old.Apply(new SessionTelemetryDelta { Volume = new TelemetryInformationVolume(1) }).Versions.ShouldBe(new SessionTelemetryVersions(0, "0.9"));
    }

    [Test]
    public void NoOp_collector_accepts_deltas_and_returns_an_empty_snapshot()
    {
        var collector = new NoOpSessionTelemetryCollector("s1");
        collector.Collect(new SessionTelemetryDelta { Volume = new TelemetryInformationVolume(5, 5, 5) });
        var snapshot = collector.GetSnapshot();
        snapshot.SessionId.ShouldBe("s1");
        snapshot.Metrics.IsEmpty.ShouldBeTrue();
        snapshot.EndStatus.ShouldBe(SessionTelemetryEndStatus.Running);
    }
}
