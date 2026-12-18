using System.Text;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;
using Microsoft.Extensions.DependencyInjection;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

/// <summary>
/// Keeps <c>docs/session-telemetry-capability-matrix.md</c> in sync with the extractor factories.
/// Set <c>TELEMETRY_MATRIX_WRITE=1</c> to regenerate the table.
/// </summary>
public sealed class SessionTelemetryCapabilityMatrixTests
{
    private const string Begin = "<!-- matrix:begin -->";
    private const string End = "<!-- matrix:end -->";

    [Test]
    public async Task Matrix_document_lists_every_registered_provider_and_metric_group_in_sync_with_the_extractors()
    {
        var services = new ServiceCollection();
        services.AddHagiCodeLibs();
        await using var serviceProvider = services.BuildServiceProvider();
        var providers = serviceProvider.GetRequiredService<ProviderRegistry>();
        var extractors = serviceProvider.GetRequiredService<SessionTelemetryExtractorRegistry>();

        var groups = Enum.GetValues<TelemetryMetricGroup>();
        var table = new StringBuilder();
        table.AppendLine("| Provider | " + string.Join(" | ", groups) + " |");
        table.AppendLine("| --- | " + string.Join(" | ", groups.Select(static _ => "---")) + " |");
        foreach (var provider in providers.GetAllProviders().OrderBy(static x => x.Name, StringComparer.Ordinal))
        {
            var factory = extractors.Find(provider.Name, providers);
            factory.ShouldNotBeNull($"{provider.Name} has no extractor");
            var cells = groups.Select(group => factory.Capabilities.Get(group) switch
            {
                TelemetryCollectionState.Collected => "C",
                TelemetryCollectionState.Partial => "P",
                TelemetryCollectionState.NotCollected => "N",
                _ => "?",
            });
            table.AppendLine($"| `{provider.Name}` | " + string.Join(" | ", cells) + " |");
        }

        var path = FindDocument();
        var content = File.ReadAllText(path);
        var begin = content.IndexOf(Begin, StringComparison.Ordinal);
        var end = content.IndexOf(End, StringComparison.Ordinal);
        begin.ShouldBeGreaterThanOrEqualTo(0);
        end.ShouldBeGreaterThan(begin);
        var current = content[(begin + Begin.Length)..end].Trim();
        var expected = table.ToString().Trim();

        if (Environment.GetEnvironmentVariable("TELEMETRY_MATRIX_WRITE") == "1")
        {
            File.WriteAllText(path, content[..(begin + Begin.Length)] + "\n" + expected + "\n" + content[end..]);
            return;
        }

        current.ReplaceLineEndings("\n").ShouldBe(expected.ReplaceLineEndings("\n"));
        expected.ShouldNotContain("?");
        expected.Split('\n').Length.ShouldBe(providers.GetAllProviders().Count + 2);
    }

    private static string FindDocument()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "docs", "session-telemetry-capability-matrix.md");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("docs/session-telemetry-capability-matrix.md not found above the test directory.");
    }
}
