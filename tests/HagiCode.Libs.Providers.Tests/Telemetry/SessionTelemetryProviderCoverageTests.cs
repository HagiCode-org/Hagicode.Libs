using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;
using Microsoft.Extensions.DependencyInjection;

namespace HagiCode.Libs.Providers.Tests.Telemetry;

/// <summary>
/// Fails when a provider registered in <see cref="ProviderRegistry" /> has no telemetry extractor,
/// so a new Agent CLI cannot be added without declaring its telemetry support.
/// </summary>
public sealed class SessionTelemetryProviderCoverageTests
{
    [Test]
    [Category("CriticalRegression")]
    public async Task Every_registered_provider_has_a_telemetry_extractor()
    {
        var services = new ServiceCollection();
        services.AddHagiCodeLibs();
        await using var serviceProvider = services.BuildServiceProvider();
        var providers = serviceProvider.GetRequiredService<ProviderRegistry>();
        var extractors = serviceProvider.GetRequiredService<SessionTelemetryExtractorRegistry>();

        providers.GetAllProviders().Count.ShouldBeGreaterThanOrEqualTo(16);
        FindProvidersWithoutExtractor(providers, extractors).ShouldBeEmpty();
    }

    [Test]
    public async Task Every_extractor_declares_all_metric_groups_and_creates_a_matching_instance()
    {
        var services = new ServiceCollection();
        services.AddHagiCodeLibs();
        await using var serviceProvider = services.BuildServiceProvider();
        var extractors = serviceProvider.GetRequiredService<SessionTelemetryExtractorRegistry>();

        foreach (var factory in extractors.Factories)
        {
            foreach (var group in Enum.GetValues<TelemetryMetricGroup>())
            {
                factory.Capabilities.Get(group).ShouldNotBeNull($"{factory.ProviderName} does not declare {group}");
            }

            var extractor = factory.Create();
            extractor.ProviderName.ShouldBe(factory.ProviderName);
            extractor.Capabilities.States.ShouldBe(factory.Capabilities.States);
        }
    }

    [Test]
    public async Task Coverage_check_fails_when_a_provider_is_left_without_an_extractor()
    {
        var services = new ServiceCollection();
        services.AddHagiCodeLibs();
        await using var serviceProvider = services.BuildServiceProvider();
        var providers = serviceProvider.GetRequiredService<ProviderRegistry>();
        var all = serviceProvider.GetRequiredService<SessionTelemetryExtractorRegistry>();

        var incomplete = new SessionTelemetryExtractorRegistry(all.Factories.Where(static x => !string.Equals(x.ProviderName, "codex", StringComparison.OrdinalIgnoreCase)));

        FindProvidersWithoutExtractor(providers, incomplete).ShouldNotBeEmpty();
    }

    [Test]
    public async Task Unknown_provider_gets_a_not_collected_extractor_instead_of_failing()
    {
        var services = new ServiceCollection();
        services.AddHagiCodeLibs();
        await using var serviceProvider = services.BuildServiceProvider();
        var extractors = serviceProvider.GetRequiredService<SessionTelemetryExtractorRegistry>();

        var extractor = extractors.CreateExtractor("not-a-provider");

        extractor.Capabilities.Get(TelemetryMetricGroup.Tokens).ShouldBe(TelemetryCollectionState.NotCollected);
    }

    private static List<string> FindProvidersWithoutExtractor(ProviderRegistry providers, SessionTelemetryExtractorRegistry extractors) =>
        providers.GetAllProviders()
            .Select(static provider => provider.Name)
            .Where(name => extractors.Find(name, providers) is null)
            .ToList();
}
