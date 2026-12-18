using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

/// <summary>Helpers shared by the Kiro, OpenCode, Omp, Pi and QoderCli telemetry extractor tests.</summary>
internal static class BatchCTelemetryTestSupport
{
    /// <summary>Text that appears in fixtures as message, command, output or path text and must never reach a delta.</summary>
    public static readonly string[] Sentinels = ["SECRET", "/home", "proj", "web/src", "echo ", "Foo"];

    public sealed record Run(SessionTelemetryDelta Merged, IReadOnlyList<TelemetryExtraction> Extractions, int Rejected);

    public static List<CliMessage> Load(string provider, string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Telemetry", provider, name + ".jsonl");
        var messages = new List<CliMessage>();
        foreach (var line in File.ReadLines(path).Where(static x => !string.IsNullOrWhiteSpace(x)))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            messages.Add(new CliMessage(root.GetProperty("type").GetString()!, root.GetProperty("content").Clone()));
        }

        return messages;
    }

    public static Run Execute(ISessionTelemetryExtractor extractor, IEnumerable<CliMessage> messages)
    {
        var extractions = new List<TelemetryExtraction>();
        var merged = SessionTelemetryDelta.Empty;
        var rejected = 0;
        foreach (var message in messages)
        {
            var extraction = extractor.Extract(message);
            extractions.Add(extraction);
            rejected += extraction.RejectedCount;
            merged = merged.Merge(extraction.Delta);
        }

        return new Run(merged, extractions, rejected);
    }

    public static void AssertNoSensitiveText(Run run)
    {
        var text = JsonSerializer.Serialize(run.Merged) + string.Join('|', run.Extractions.Select(static x => x.EventKey));
        foreach (var sentinel in Sentinels)
        {
            text.ShouldNotContain(sentinel, Case.Sensitive);
        }
    }

    /// <summary>Groups declared not collected must stay empty; every other declared group must carry data.</summary>
    public static void AssertDeclaredGroups(TelemetryCompleteness declared, SessionTelemetryDelta delta)
    {
        foreach (var group in Enum.GetValues<TelemetryMetricGroup>())
        {
            var state = declared.Get(group);
            state.ShouldNotBeNull();
            var hasData = HasData(group, delta);
            if (state == TelemetryCollectionState.NotCollected)
            {
                hasData.ShouldBeFalse($"{group} is declared not collected but was extracted");
            }
            else
            {
                hasData.ShouldBeTrue($"{group} is declared {state} but nothing was extracted");
            }
        }
    }

    private static bool HasData(TelemetryMetricGroup group, SessionTelemetryDelta delta) => group switch
    {
        TelemetryMetricGroup.StartupLoad => delta.Startup is not null,
        TelemetryMetricGroup.SkillInvocations => delta.SkillInvocations.Count > 0,
        TelemetryMetricGroup.ToolCalls => delta.Tools.Count > 0,
        TelemetryMetricGroup.EditedFiles => delta.EditedFiles.Count > 0,
        TelemetryMetricGroup.InformationVolume => delta.Volume is not null,
        TelemetryMetricGroup.Tokens => delta.Models.Count > 0,
        TelemetryMetricGroup.Turns => delta.Process is not null,
        TelemetryMetricGroup.EndStatus => delta.EndStatus is not null,
        _ => false,
    };

    public static void AssertNeverThrowsOnMalformedEvents(ISessionTelemetryExtractor extractor)
    {
        var text = JsonSerializer.SerializeToElement("not-an-object");
        var number = JsonSerializer.SerializeToElement(42);

        var tool = extractor.Extract(new CliMessage("tool.call", text));
        tool.RejectedCount.ShouldBe(1);
        tool.Delta.Completeness.Get(TelemetryMetricGroup.ToolCalls).ShouldBe(TelemetryCollectionState.Partial);

        var assistant = extractor.Extract(new CliMessage("assistant", default));
        assistant.RejectedCount.ShouldBe(1);
        assistant.Delta.Completeness.Get(TelemetryMetricGroup.InformationVolume).ShouldBe(TelemetryCollectionState.Partial);

        var terminal = extractor.Extract(new CliMessage("terminal.completed", number));
        terminal.RejectedCount.ShouldBe(1);
        terminal.Delta.Completeness.Get(TelemetryMetricGroup.Turns).ShouldBe(TelemetryCollectionState.Partial);

        extractor.Extract(null!).RejectedCount.ShouldBe(1);
        extractor.Extract(new CliMessage("session.notification", text)).RejectedCount.ShouldBe(0);
        extractor.Extract(new CliMessage("some.future.event", number)).RejectedCount.ShouldBe(0);
    }

    public static string Describe(TelemetryCompleteness c) =>
        string.Join(',', c.States.OrderBy(static x => x.Key).Select(static x => $"{x.Key}={x.Value}"));
}
