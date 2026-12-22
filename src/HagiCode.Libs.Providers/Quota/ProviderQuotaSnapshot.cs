namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Classifies the outcome of one quota probe.
/// </summary>
public enum ProviderQuotaStatus
{
    /// <summary>The CLI reported the account's quota. <see cref="ProviderQuotaSnapshot.Windows" /> holds it.</summary>
    Available,

    /// <summary>The CLI is installed but no account is signed in.</summary>
    NotSignedIn,

    /// <summary>No executable for the provider was found.</summary>
    ExecutableNotFound,

    /// <summary>
    /// Somebody other than the CLI meters the account, so the CLI reports no quota: a team-managed plan, or a model endpoint
    /// that meters its own turns (Grok on a custom model endpoint).
    /// </summary>
    ManagedExternally,

    /// <summary>The CLI answered, but in a form this probe does not understand (an older or newer CLI).</summary>
    Unsupported,

    /// <summary>The CLI did not answer within the probe's time limit.</summary>
    TimedOut,

    /// <summary>The CLI failed. <see cref="ProviderQuotaSnapshot.Message" /> says how.</summary>
    Failed
}

/// <summary>
/// One limit of an account: a rolling window (five hours, a week) or a counted allowance (premium requests in a month).
/// </summary>
public sealed record ProviderQuotaWindow
{
    /// <summary>
    /// Gets the limit's identifier, unique within one snapshot, such as <c>five_hour</c>, <c>codex.secondary</c> or
    /// <c>premium_interactions</c>.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>Gets the CLI's own name for the limit, when it gives one.</summary>
    public string? Label { get; init; }

    /// <summary>Gets the group the limit belongs to, such as a model family, when the CLI groups its limits.</summary>
    public string? Group { get; init; }

    /// <summary>Gets the length of the rolling window, when the limit is one.</summary>
    public TimeSpan? WindowDuration { get; init; }

    /// <summary>Gets the share of the limit already used, from 0 to 100, when the CLI reports it.</summary>
    public double? UsedPercent { get; init; }

    /// <summary>Gets the share of the limit still available, from 0 to 100, derived from <see cref="UsedPercent" />.</summary>
    public double? RemainingPercent => UsedPercent is { } used ? Math.Clamp(100d - used, 0d, 100d) : null;

    /// <summary>Gets when the limit resets, when the CLI reports it.</summary>
    public DateTimeOffset? ResetsAt { get; init; }

    /// <summary>Gets the counted amount already used, for an allowance counted in requests.</summary>
    public long? Used { get; init; }

    /// <summary>Gets the counted allowance, for an allowance counted in requests.</summary>
    public long? Limit { get; init; }

    /// <summary>Gets a value indicating whether the limit is unlimited for this account.</summary>
    public bool IsUnlimited { get; init; }

    /// <summary>
    /// Gets a value indicating whether the limit currently applies, when the CLI says so. Claude Code marks limits of other
    /// surfaces (for example Cowork) as not active.
    /// </summary>
    public bool? IsActive { get; init; }
}

/// <summary>
/// The quota of one provider's signed-in account, read through the provider's own CLI.
/// </summary>
public sealed record ProviderQuotaSnapshot
{
    /// <summary>Gets the provider name, matching <see cref="ICliProvider.Name" /> (for example <c>claude-code</c>).</summary>
    public required string ProviderName { get; init; }

    /// <summary>Gets the outcome of the probe.</summary>
    public required ProviderQuotaStatus Status { get; init; }

    /// <summary>Gets the account's plan as the CLI names it, such as <c>plus</c> or <c>Plus</c>, when it reports one.</summary>
    public string? Plan { get; init; }

    /// <summary>Gets the account's limits. Empty unless <see cref="Status" /> is <see cref="ProviderQuotaStatus.Available" />.</summary>
    public IReadOnlyList<ProviderQuotaWindow> Windows { get; init; } = [];

    /// <summary>
    /// Gets further facts the CLI reports beside its limits, keyed by a dotted name (for example <c>credits.balance</c> or
    /// <c>payAsYouGo.mode</c>). Values are the CLI's own text.
    /// </summary>
    public IReadOnlyDictionary<string, string> Details { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets the command or call the probe used, such as <c>agy usage --json</c>.</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>Gets why the probe did not report a quota, or a note from the CLI.</summary>
    public string? Message { get; init; }

    /// <summary>Gets when the probe finished.</summary>
    public DateTimeOffset CapturedAtUtc { get; init; }

    /// <summary>Gets a value indicating whether the snapshot holds the account's quota.</summary>
    public bool IsAvailable => Status == ProviderQuotaStatus.Available;
}
