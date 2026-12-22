using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Providers.Copilot;
using Microsoft.Copilot;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Reads the Copilot CLI's quota entries.
/// </summary>
internal interface ICopilotQuotaReader
{
    Task<IReadOnlyList<CopilotQuotaEntry>> ReadAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> environment,
        string workingDirectory,
        CancellationToken cancellationToken);
}

/// <summary>
/// Reads Copilot's premium-request allowance through the Copilot SDK's <c>account.getQuota</c> call on a spawned CLI, signed
/// in as the CLI's logged-in user.
/// </summary>
internal sealed class CopilotQuotaProbe(
    CliExecutableResolver executableResolver,
    ICopilotQuotaReader quotaReader,
    IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null,
    TimeSpan? timeout = null,
    TimeProvider? timeProvider = null)
    : ProviderQuotaProbeBase(executableResolver, runtimeEnvironmentResolver, timeout, timeProvider)
{
    public const string Name = "copilot";

    private static readonly string[] Candidates = ["copilot"];

    private readonly ICopilotQuotaReader _quotaReader = quotaReader ?? throw new ArgumentNullException(nameof(quotaReader));

    public override string ProviderName => Name;

    protected override string ExecutableProviderKey => "Copilot";

    protected override IReadOnlyList<string> ExecutableCandidates => Candidates;

    protected override string Source => "copilot account.getQuota";

    protected override string? SelectExecutable(CliExecutableLookupResult lookup)
        => CopilotExecutablePathPolicy.SelectPreferredPath(lookup.AcceptedPaths) ?? lookup.ResolvedPath;

    protected override async Task<ProviderQuotaSnapshot> ProbeCoreAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken cancellationToken)
    {
        var entries = await _quotaReader.ReadAsync(executablePath, environment, WorkingDirectory, cancellationToken).ConfigureAwait(false);
        return CopilotQuotaParser.Parse(ProviderName, entries);
    }
}

#pragma warning disable MCPSDK001 // The account RPC types are experimental in the Copilot SDK.
/// <summary>
/// Spawns the Copilot CLI over stdio with the Copilot SDK and calls <c>account.getQuota</c>.
/// </summary>
internal sealed class CopilotSdkQuotaReader : ICopilotQuotaReader
{
    private const string OriginatorEnvironmentName = "COPILOT_INTERNAL_ORIGINATOR_OVERRIDE";
    private const string Originator = "hagicode_libs_csharp";

    public async Task<IReadOnlyList<CopilotQuotaEntry>> ReadAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> environment,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var overrides = new Dictionary<string, string?>(environment, StringComparer.Ordinal)
        {
            [OriginatorEnvironmentName] = Originator
        };
        var options = new CopilotClientOptions
        {
            Mode = CopilotClientMode.CodingAgent,
            Runtime = RuntimeConnection.ForSpawnedStdio(
                path: executablePath,
                args: [],
                environment: CopilotProcessEnvironment.Create(overrides),
                workingDirectory: workingDirectory),
            GitHub = new ClientGitHubOptions { UseLoggedInUser = true }
        };

        await using var client = new CopilotClient(options);
        await client.StartAsync(cancellationToken).ConfigureAwait(false);
        var quota = await client.Rpc.Account.GetQuotaAsync(cancellationToken).ConfigureAwait(false);
        return quota.QuotaSnapshots
            .Select(static pair => new CopilotQuotaEntry(
                pair.Key,
                pair.Value.EntitlementRequests,
                pair.Value.UsedRequests,
                pair.Value.RemainingPercentage,
                pair.Value.IsUnlimitedEntitlement,
                pair.Value.Overage,
                pair.Value.OverageAllowedWithExhaustedQuota,
                pair.Value.ResetDate))
            .ToList();
    }
}
#pragma warning restore MCPSDK001
