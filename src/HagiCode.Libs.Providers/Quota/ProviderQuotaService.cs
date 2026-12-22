namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Reads the quota of every provider that has a quota probe: Claude Code, Codex, Copilot, Grok and Antigravity. Each probe runs
/// the provider's own CLI, so it reads the account the CLI is signed in to.
/// </summary>
public sealed class ProviderQuotaService
{
    private readonly IReadOnlyList<IProviderQuotaProbe> _probes;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProviderQuotaService" /> class.
    /// </summary>
    /// <param name="probes">The probes, one per provider.</param>
    public ProviderQuotaService(IEnumerable<IProviderQuotaProbe> probes)
    {
        ArgumentNullException.ThrowIfNull(probes);
        _probes = probes
            .GroupBy(static probe => probe.ProviderName, StringComparer.OrdinalIgnoreCase)
            .Select(static group => group.Last())
            .ToList();
    }

    /// <summary>Gets the names of the providers that have a probe.</summary>
    public IReadOnlyList<string> ProviderNames => _probes.Select(static probe => probe.ProviderName).ToList();

    /// <summary>
    /// Reads one provider's quota.
    /// </summary>
    /// <param name="providerName">The provider name, such as <c>codex</c>; case is ignored.</param>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <returns>The snapshot, or <see langword="null" /> when the provider has no probe.</returns>
    public Task<ProviderQuotaSnapshot>? ProbeAsync(string providerName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
        var probe = _probes.FirstOrDefault(probe => string.Equals(probe.ProviderName, providerName, StringComparison.OrdinalIgnoreCase));
        return probe?.ProbeAsync(cancellationToken);
    }

    /// <summary>
    /// Reads every provider's quota at once. A provider whose CLI is missing reports
    /// <see cref="ProviderQuotaStatus.ExecutableNotFound" />.
    /// </summary>
    /// <param name="cancellationToken">Cancels the probes.</param>
    /// <returns>The snapshots, in the order of <see cref="ProviderNames" />.</returns>
    public async Task<IReadOnlyList<ProviderQuotaSnapshot>> ProbeAllAsync(CancellationToken cancellationToken = default)
        => await Task.WhenAll(_probes.Select(probe => probe.ProbeAsync(cancellationToken))).ConfigureAwait(false);
}
