using HagiCode.Libs.Core.Telemetry;

namespace HagiCode.Libs.Providers.Telemetry;

/// <summary>
/// Finds the telemetry extractor factory of a provider by provider name or alias.
/// Factories are discovered by <see cref="ServiceCollectionExtensions.AddHagiCodeLibs" /> from every
/// <see cref="ISessionTelemetryExtractorFactory" /> in this assembly, so adding a provider folder adds its factory.
/// </summary>
public sealed class SessionTelemetryExtractorRegistry
{
    private readonly Dictionary<string, ISessionTelemetryExtractorFactory> _factories = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Creates the registry.</summary>
    /// <param name="factories">The factories.</param>
    public SessionTelemetryExtractorRegistry(IEnumerable<ISessionTelemetryExtractorFactory> factories)
    {
        ArgumentNullException.ThrowIfNull(factories);
        foreach (var factory in factories)
        {
            if (!_factories.TryAdd(factory.ProviderName, factory))
            {
                throw new InvalidOperationException($"A telemetry extractor for provider '{factory.ProviderName}' is already registered.");
            }
        }
    }

    /// <summary>Gets all registered factories.</summary>
    public IReadOnlyCollection<ISessionTelemetryExtractorFactory> Factories => _factories.Values;

    /// <summary>Gets the factory for a provider name, or <see langword="null" />.</summary>
    public ISessionTelemetryExtractorFactory? Find(string providerName) =>
        string.IsNullOrWhiteSpace(providerName) ? null : _factories.GetValueOrDefault(providerName);

    /// <summary>
    /// Resolves the factory for a provider, trying the canonical provider name first and then any registered alias of the provider
    /// in the provider registry.
    /// </summary>
    public ISessionTelemetryExtractorFactory? Find(string requestedName, ProviderRegistry providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var direct = Find(requestedName);
        if (direct is not null)
        {
            return direct;
        }

        var provider = string.IsNullOrWhiteSpace(requestedName) ? null : providers.GetProvider(requestedName);
        return provider is null ? null : Find(provider.Name);
    }

    /// <summary>
    /// Creates an extractor for a new session. Returns an extractor that declares everything not collected when the provider is unknown,
    /// so callers never need a null check and an unknown provider never fails a session.
    /// </summary>
    public ISessionTelemetryExtractor CreateExtractor(string providerName, ProviderRegistry? providers = null)
    {
        var factory = providers is null ? Find(providerName) : Find(providerName, providers);
        return factory?.Create() ?? new NotCollectedSessionTelemetryExtractor(providerName ?? string.Empty);
    }
}
