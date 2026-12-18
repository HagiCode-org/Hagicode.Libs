using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

/// <summary>Loads recorded message fixtures and runs them through an extractor (Codex, Copilot, Codebuddy, DeepAgents, Dsh tests).</summary>
internal static class BatchATelemetryFixtures
{
    public const string Sentinel = "SECRET-SENTINEL";

    /// <summary>The merged result of running a message list through an extractor.</summary>
    public sealed record Run(SessionTelemetryDelta Merged, IReadOnlyList<TelemetryExtraction> Extractions)
    {
        public int Rejected => Extractions.Sum(static x => x.RejectedCount);

        /// <summary>Serializes every extraction, so privacy assertions see everything the extractor produced.</summary>
        public string Serialized => string.Join('\n', Extractions.Select(static x => JsonSerializer.Serialize(x)));
    }

    public static IReadOnlyList<CliMessage> Load(string provider, string file)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Telemetry", provider, file);
        return File.ReadAllLines(path)
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .Select(static line =>
            {
                using var document = JsonDocument.Parse(line);
                var content = document.RootElement.Clone();
                return new CliMessage(content.GetProperty("type").GetString()!, content);
            })
            .ToArray();
    }

    public static Run Execute(ISessionTelemetryExtractor extractor, IEnumerable<CliMessage> messages)
    {
        var extractions = messages.Select(extractor.Extract).ToArray();
        var merged = extractions.Aggregate(SessionTelemetryDelta.Empty, static (acc, x) => acc.Merge(x.Delta));
        return new Run(merged, extractions);
    }

    public static void AssertNoSensitiveText(Run run)
    {
        var text = run.Serialized;
        text.ShouldNotContain(Sentinel);
        text.ShouldNotContain("alice");
        text.ShouldNotContain("/home/");
        text.ShouldNotContain("rm -rf");
    }

    public static void AssertAllGroupsDeclared(TelemetryCompleteness capabilities)
    {
        foreach (var group in Enum.GetValues<TelemetryMetricGroup>())
        {
            capabilities.Get(group).ShouldNotBeNull($"{group} is not declared");
        }
    }

    public static void AssertMalformedEventsDoNotThrow(ISessionTelemetryExtractor extractor, params string[] types)
    {
        foreach (var type in types)
        {
            var scalar = extractor.Extract(new CliMessage(type, JsonSerializer.SerializeToElement("not an object")));
            scalar.RejectedCount.ShouldBe(1);
            scalar.Delta.Completeness.States.Values.ShouldAllBe(static x => x == TelemetryCollectionState.Partial);

            var undefined = extractor.Extract(new CliMessage(type, default));
            undefined.RejectedCount.ShouldBe(1);
        }
    }
}
