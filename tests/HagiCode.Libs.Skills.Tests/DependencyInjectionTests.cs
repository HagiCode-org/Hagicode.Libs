using HagiCode.Libs.Skills;
using HagiCode.Libs.Skills.Discovery;
using HagiCode.Libs.Skills.Global;
using HagiCode.Libs.Skills.OnlineApi;
using HagiCode.Libs.Skills.OnlineApi.Providers;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace HagiCode.Libs.Skills.Tests;

public sealed class DependencyInjectionTests
{
    [Test]
    [Category("CriticalRegression")]
    public async Task AddHagiCodeSkills_registers_default_online_api_services()
    {
        var services = new ServiceCollection();
        services.AddHagiCodeSkills();

        await using var serviceProvider = services.BuildServiceProvider();
        var client = serviceProvider.GetRequiredService<IOnlineApiClient>();
        var provider = serviceProvider.GetRequiredService<IOnlineApiEndpointProvider>();

        client.ShouldBeOfType<OnlineApiClient>();
        provider.ShouldBeOfType<VercelOnlineApiEndpointProvider>();
    }

    [Test]
    public void AddHagiCodeSkills_registers_the_skill_folder_scanner_as_a_singleton()
    {
        var services = new ServiceCollection();
        services.AddHagiCodeSkills();

        using var serviceProvider = services.BuildServiceProvider();
        var first = serviceProvider.GetRequiredService<ISkillFolderScanner>();
        var second = serviceProvider.GetRequiredService<ISkillFolderScanner>();

        first.ShouldBeOfType<SkillFolderScanner>();
        second.ShouldBeSameAs(first);
    }

    [Test]
    public void AddHagiCodeSkills_registers_the_global_skill_lister_as_a_singleton()
    {
        var services = new ServiceCollection();
        services.AddHagiCodeSkills();

        using var serviceProvider = services.BuildServiceProvider();
        var first = serviceProvider.GetRequiredService<IGlobalSkillLister>();
        var second = serviceProvider.GetRequiredService<IGlobalSkillLister>();

        first.ShouldBeOfType<GlobalSkillLister>();
        second.ShouldBeSameAs(first);
    }

    [Test]
    public void AddHagiCodeSkills_keeps_an_earlier_global_skill_lister_registration()
    {
        var services = new ServiceCollection();
        var custom = new Moq.Mock<IGlobalSkillLister>().Object;
        services.AddSingleton(custom);
        services.AddHagiCodeSkills();

        using var serviceProvider = services.BuildServiceProvider();

        serviceProvider.GetRequiredService<IGlobalSkillLister>().ShouldBeSameAs(custom);
    }

    [Test]
    public async Task AddHagiCodeSkills_allows_endpoint_provider_override()
    {
        var services = new ServiceCollection();
        services.AddHagiCodeSkills();
        services.AddSingleton<IOnlineApiEndpointProvider, CustomEndpointProvider>();

        await using var serviceProvider = services.BuildServiceProvider();
        var provider = serviceProvider.GetRequiredService<IOnlineApiEndpointProvider>();

        provider.ShouldBeOfType<CustomEndpointProvider>();
    }

    private sealed class CustomEndpointProvider : IOnlineApiEndpointProvider
    {
        public OnlineApiEndpointProfile GetSearchEndpoint() => new(OnlineApiOperation.Search, new Uri("https://custom.example/"), "search");

        public OnlineApiEndpointProfile GetAuditEndpoint() => new(OnlineApiOperation.Audit, new Uri("https://custom.example/"), "tele/audit");

        public OnlineApiEndpointProfile GetTelemetryEndpoint() => new(OnlineApiOperation.Telemetry, new Uri("https://custom.example/"), "telemetry");

        public OnlineApiEndpointProfile GetGitHubRepositoryEndpoint() => new(OnlineApiOperation.GitHubRepositoryMetadata, new Uri("https://custom.example/"), "repo");

        public OnlineApiEndpointProfile GetGitHubTreeEndpoint() => new(OnlineApiOperation.GitHubTreeMetadata, new Uri("https://custom.example/"), "tree");

        public IReadOnlyList<WellKnownDiscoveryEndpointCandidate> GetWellKnownDiscoveryEndpoints(Uri sourceUri) =>
            [new WellKnownDiscoveryEndpointCandidate(new Uri(sourceUri, ".well-known/skills/index.json"), sourceUri)];
    }
}
