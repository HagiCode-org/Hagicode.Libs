using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Execution;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Providers.ClaudeCode;
using HagiCode.Libs.Providers.Codebuddy;
using HagiCode.Libs.Providers.Copilot;
using HagiCode.Libs.Providers.Codex;
using HagiCode.Libs.Providers.DeepAgents;
using HagiCode.Libs.Providers.Antigravity;
using HagiCode.Libs.Providers.Dsh;
using HagiCode.Libs.Providers.Junie;
using HagiCode.Libs.Providers.Grok;
using HagiCode.Libs.Providers.Hermes;
using HagiCode.Libs.Providers.Kimi;
using HagiCode.Libs.Providers.Kiro;
using HagiCode.Libs.Providers.OpenCode;
using HagiCode.Libs.Providers.Omp;
using HagiCode.Libs.Providers.Pi;
using HagiCode.Libs.Providers.Qwen;
using HagiCode.Libs.Providers.Pooling;
using HagiCode.Libs.Providers.Quota;
using HagiCode.Libs.Providers.Telemetry;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.QoderCli;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace HagiCode.Libs.Providers;

/// <summary>
/// Registers HagiCode library services into a dependency injection container.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds the built-in HagiCode library services.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddHagiCodeLibs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<CliProcessOwnershipOptions>();
        services.AddSingleton<CliExecutableResolver>();
        services.AddSingleton<CliOwnedProcessRegistry>();
        // AGENT_MEM_MAX is the standalone default; a host registers its own limit provider with Replace.
        services.TryAddSingleton<ICliResourceLimitProvider, EnvironmentCliResourceLimitProvider>();
        services.TryAddSingleton(static _ => CgroupScopeCapabilityProbe.Default);
        services.AddSingleton<CliProcessManager>();
        services.AddSingleton<CliDiscoveryService>();
        services.AddSingleton<IShellCommandRunner, ProcessShellCommandRunner>();
        services.AddSingleton<IRuntimeEnvironmentResolver, RuntimeEnvironmentResolver>();
        services.AddSingleton<ICliExecutionPolicy, AllowAllCliExecutionPolicy>();
        services.AddSingleton<ICliExecutionFacade, CliExecutionFacade>();
        services.AddSingleton<ICopilotSdkGateway>(serviceProvider => new GitHubCopilotSdkGateway(
            serviceProvider.GetRequiredService<CliProcessManager>(),
            serviceProvider.GetService<ICliResourceLimitProvider>()));
        services.AddSingleton<ICliAcpSessionPool, CliAcpSessionPool>();
        services.AddSingleton<CliProviderPoolCoordinator>();
        services.AddSingleton(static _ =>
        {
            var registry = new CliProviderPoolConfigurationRegistry();
            registry.Register("hermes", new CliPoolSettings { MaxActiveSessions = 500, IdleTimeout = TimeSpan.FromHours(24) });
            return registry;
        });
        AddSessionTelemetryExtractors(services);
        services.AddSingleton<ClaudeCodeProvider>();
        services.AddSingleton<CodebuddyProvider>();
        services.AddSingleton(serviceProvider => new CopilotProvider(
            serviceProvider.GetRequiredService<CliExecutableResolver>(),
            serviceProvider.GetRequiredService<CliProcessManager>(),
            serviceProvider.GetRequiredService<ICopilotSdkGateway>(),
            serviceProvider.GetRequiredService<IRuntimeEnvironmentResolver>()));
        services.AddSingleton<CodexProvider>();
        services.AddSingleton<ICodexProvider>(serviceProvider => serviceProvider.GetRequiredService<CodexProvider>());
        services.AddSingleton<DeepAgentsProvider>();
        services.AddSingleton<AntigravityProvider>();
        services.AddSingleton<JunieProvider>();
        services.AddSingleton<HermesProvider>();
        services.AddSingleton<KimiProvider>();
        services.AddSingleton<GrokProvider>();
        services.AddSingleton<KiroProvider>();
        services.AddSingleton<OpenCodeProvider>();
        services.AddSingleton<PiProvider>();
        services.AddSingleton<OmpProvider>();
        services.AddSingleton<QoderCliProvider>();
        services.AddSingleton<DshProvider>();
        services.AddSingleton<QwenProvider>();
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<ClaudeCodeProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<CodebuddyProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<CopilotProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<ICodexProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<DeepAgentsProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<AntigravityProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<JunieProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<HermesProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<KimiProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<GrokProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<KiroProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<OpenCodeProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<PiProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<OmpProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<QoderCliProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<DshProvider>());
        services.AddSingleton<ICliProvider>(serviceProvider => serviceProvider.GetRequiredService<QwenProvider>());
        services.AddSingleton<ICliProvider<ClaudeCodeOptions>>(serviceProvider => serviceProvider.GetRequiredService<ClaudeCodeProvider>());
        services.AddSingleton<ICliProvider<CodebuddyOptions>>(serviceProvider => serviceProvider.GetRequiredService<CodebuddyProvider>());
        services.AddSingleton<ICliProvider<CopilotOptions>>(serviceProvider => serviceProvider.GetRequiredService<CopilotProvider>());
        services.AddSingleton<ICopilotModelCapabilityReader>(serviceProvider => serviceProvider.GetRequiredService<CopilotProvider>());
        services.AddSingleton<ICliProvider<DeepAgentsOptions>>(serviceProvider => serviceProvider.GetRequiredService<DeepAgentsProvider>());
        services.AddSingleton<ICliProvider<AntigravityOptions>>(serviceProvider => serviceProvider.GetRequiredService<AntigravityProvider>());
        services.AddSingleton<ICliProvider<JunieOptions>>(serviceProvider => serviceProvider.GetRequiredService<JunieProvider>());
        services.AddSingleton<ICliProvider<HermesOptions>>(serviceProvider => serviceProvider.GetRequiredService<HermesProvider>());
        services.AddSingleton<ICliProvider<KimiOptions>>(serviceProvider => serviceProvider.GetRequiredService<KimiProvider>());
        services.AddSingleton<ICliProvider<GrokOptions>>(serviceProvider => serviceProvider.GetRequiredService<GrokProvider>());
        services.AddSingleton<ICliProvider<KiroOptions>>(serviceProvider => serviceProvider.GetRequiredService<KiroProvider>());
        services.AddSingleton<ICliProvider<OpenCodeOptions>>(serviceProvider => serviceProvider.GetRequiredService<OpenCodeProvider>());
        services.AddSingleton<ICliProvider<PiOptions>>(serviceProvider => serviceProvider.GetRequiredService<PiProvider>());
        services.AddSingleton<ICliProvider<OmpOptions>>(serviceProvider => serviceProvider.GetRequiredService<OmpProvider>());
        services.AddSingleton<ICliProvider<QoderCliOptions>>(serviceProvider => serviceProvider.GetRequiredService<QoderCliProvider>());
        services.AddSingleton<ICliProvider<DshOptions>>(serviceProvider => serviceProvider.GetRequiredService<DshProvider>());
        services.AddSingleton<ICliProvider<QwenOptions>>(serviceProvider => serviceProvider.GetRequiredService<QwenProvider>());
        AddQuotaProbes(services);
        services.AddSingleton(static serviceProvider =>
        {
            var registry = new ProviderRegistry();
            foreach (var provider in serviceProvider.GetServices<ICliProvider>())
            {
                if (provider is AntigravityProvider)
                {
                    registry.Register(provider.Name, provider, ["antigravity-cli"]);
                    continue;
                }

                if (provider is JunieProvider)
                {
                    registry.Register(provider.Name, provider, ["junie-cli"]);
                    continue;
                }

                if (provider is HermesProvider)
                {
                    registry.Register(provider.Name, provider, ["hermes-cli"]);
                    continue;
                }

                if (provider is DshProvider)
                {
                    registry.Register(provider.Name, provider, ["dsh-cli"]);
                    continue;
                }

                if (provider is ClaudeCodeProvider)
                {
                    registry.Register(provider.Name, provider, ["claude", "claudecode", "anthropic-claude"]);
                    continue;
                }

                if (provider is CodebuddyProvider)
                {
                    registry.Register(provider.Name, provider, ["codebuddy-cli"]);
                    continue;
                }

                if (provider is CopilotProvider)
                {
                    registry.Register(provider.Name, provider, ["github-copilot", "githubcopilot"]);
                    continue;
                }

                if (provider is CodexProvider)
                {
                    registry.Register(provider.Name, provider, ["codex-cli", "openai-codex"]);
                    continue;
                }

                if (provider is QwenProvider)
                {
                    registry.Register(provider.Name, provider, ["qwen-code", "qwen-cli"]);
                    continue;
                }

                if (provider is KimiProvider)
                {
                    registry.Register(provider.Name, provider, ["kimi-cli"]);
                    continue;
                }

                if (provider is KiroProvider)
                {
                    registry.Register(provider.Name, provider);
                    continue;
                }

                if (provider is OpenCodeProvider)
                {
                    registry.Register(provider.Name, provider, ["open-code", "opencode-cli"]);
                    continue;
                }

                if (provider is PiProvider)
                {
                    registry.Register(provider.Name, provider, ["pi-cli"]);
                    continue;
                }

                if (provider is OmpProvider)
                {
                    registry.Register(provider.Name, provider, ["omp-cli"]);
                    continue;
                }

                registry.Register(provider.Name, provider);
            }

            return registry;
        });

        return services;
    }

    /// <summary>
    /// Registers one <see cref="ISessionTelemetryExtractorFactory" /> per factory type in this assembly (one per provider),
    /// and the registry that resolves them by provider name.
    /// </summary>
    private static void AddSessionTelemetryExtractors(IServiceCollection services)
    {
        var factoryTypes = typeof(ServiceCollectionExtensions).Assembly.GetTypes()
            .Where(static type => type is { IsClass: true, IsAbstract: false } && typeof(ISessionTelemetryExtractorFactory).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) is not null);
        foreach (var type in factoryTypes)
        {
            services.AddSingleton(typeof(ISessionTelemetryExtractorFactory), type);
        }

        services.AddSingleton<SessionTelemetryExtractorRegistry>();
    }

    private static void AddQuotaProbes(IServiceCollection services)
    {
        services.AddSingleton<IProviderQuotaProbe>(static serviceProvider => new ClaudeCodeQuotaProbe(
            serviceProvider.GetRequiredService<CliExecutableResolver>(),
            serviceProvider.GetRequiredService<ICliExecutionFacade>(),
            serviceProvider.GetRequiredService<IRuntimeEnvironmentResolver>(),
            usageReader: new ClaudeOAuthUsageReader()));
        services.AddSingleton<IProviderQuotaProbe>(static serviceProvider => new CodexQuotaProbe(
            serviceProvider.GetRequiredService<CliExecutableResolver>(),
            new CodexAppServerQuotaSessionFactory(
                serviceProvider.GetRequiredService<CliProcessManager>(),
                serviceProvider.GetService<ILoggerFactory>()?.CreateLogger<CodexQuotaProbe>()),
            serviceProvider.GetRequiredService<IRuntimeEnvironmentResolver>()));
        services.AddSingleton<IProviderQuotaProbe>(static serviceProvider => new CopilotQuotaProbe(
            serviceProvider.GetRequiredService<CliExecutableResolver>(),
            new CopilotSdkQuotaReader(),
            serviceProvider.GetRequiredService<IRuntimeEnvironmentResolver>()));
        services.AddSingleton<IProviderQuotaProbe>(static serviceProvider => new GrokQuotaProbe(
            serviceProvider.GetRequiredService<CliExecutableResolver>(),
            serviceProvider.GetRequiredService<ICliExecutionFacade>(),
            serviceProvider.GetRequiredService<IRuntimeEnvironmentResolver>()));
        services.AddSingleton<IProviderQuotaProbe>(static serviceProvider => new AntigravityQuotaProbe(
            serviceProvider.GetRequiredService<CliExecutableResolver>(),
            serviceProvider.GetRequiredService<ICliExecutionFacade>(),
            serviceProvider.GetRequiredService<IRuntimeEnvironmentResolver>()));
        services.AddSingleton<ProviderQuotaService>();
    }
}
