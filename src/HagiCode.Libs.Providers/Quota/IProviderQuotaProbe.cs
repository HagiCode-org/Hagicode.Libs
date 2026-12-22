namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Reads the quota of a provider's signed-in account through the provider's own CLI. A probe never reads credential files
/// and never refreshes a token itself: the CLI does both, so the CLI's sign-in stays intact.
/// </summary>
public interface IProviderQuotaProbe
{
    /// <summary>Gets the provider name, matching <see cref="ICliProvider.Name" />.</summary>
    string ProviderName { get; }

    /// <summary>
    /// Reads the account's quota. Failures are reported in the snapshot's <see cref="ProviderQuotaSnapshot.Status" />,
    /// not thrown; only caller cancellation is thrown.
    /// </summary>
    /// <param name="cancellationToken">Cancels the probe.</param>
    /// <returns>The snapshot.</returns>
    Task<ProviderQuotaSnapshot> ProbeAsync(CancellationToken cancellationToken = default);
}
