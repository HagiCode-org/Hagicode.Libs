using System.Text.Json;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Execution;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Reads Antigravity's quota with <c>agy usage --json</c>.
/// </summary>
internal sealed class AntigravityQuotaProbe(
    CliExecutableResolver executableResolver,
    ICliExecutionFacade executionFacade,
    IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null,
    TimeSpan? timeout = null,
    TimeProvider? timeProvider = null)
    : CliCommandQuotaProbe(executableResolver, executionFacade, runtimeEnvironmentResolver, timeout, timeProvider)
{
    public const string Name = "antigravity";

    private static readonly string[] Candidates = ["agy"];
    private static readonly string[] CommandArguments = ["usage", "--json"];

    public override string ProviderName => Name;

    protected override string ExecutableProviderKey => "Antigravity";

    protected override IReadOnlyList<string> ExecutableCandidates => Candidates;

    protected override string Source => "agy usage --json";

    protected override IReadOnlyList<string> Arguments => CommandArguments;

    protected override ProviderQuotaSnapshot Parse(CliExecutionResult result)
        => AntigravityQuotaParser.Parse(ProviderName, result.ExitCode, result.StandardOutput, result.StandardError);
}

/// <summary>
/// Reads Grok's quota with <c>grok usage --json</c>.
/// </summary>
internal sealed class GrokQuotaProbe(
    CliExecutableResolver executableResolver,
    ICliExecutionFacade executionFacade,
    IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null,
    TimeSpan? timeout = null,
    TimeProvider? timeProvider = null)
    : CliCommandQuotaProbe(executableResolver, executionFacade, runtimeEnvironmentResolver, timeout, timeProvider)
{
    public const string Name = "grok";

    private static readonly string[] Candidates = ["grok"];
    private static readonly string[] CommandArguments = ["usage", "--json"];

    public override string ProviderName => Name;

    protected override string ExecutableProviderKey => "Grok";

    protected override IReadOnlyList<string> ExecutableCandidates => Candidates;

    protected override string Source => "grok usage --json";

    protected override IReadOnlyList<string> Arguments => CommandArguments;

    protected override ProviderQuotaSnapshot Parse(CliExecutionResult result)
        => GrokQuotaParser.Parse(ProviderName, result.ExitCode, result.StandardOutput, result.StandardError);
}

/// <summary>
/// Reads Claude Code's plan limits with the local <c>/usage</c> command in print mode. The command makes no model call and
/// costs nothing; the session is not stored and no MCP server is started. <c>/usage</c> does not print the limit resets, so
/// when a <paramref name="usageReader" /> is given and the limits were read, the probe also asks the OAuth usage endpoint for
/// them; that read never changes the snapshot's status.
/// </summary>
internal sealed class ClaudeCodeQuotaProbe(
    CliExecutableResolver executableResolver,
    ICliExecutionFacade executionFacade,
    IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null,
    TimeSpan? timeout = null,
    TimeProvider? timeProvider = null,
    IClaudeCodeUsageReader? usageReader = null)
    : CliCommandQuotaProbe(executableResolver, executionFacade, runtimeEnvironmentResolver, timeout, timeProvider)
{
    public const string Name = "claude-code";

    /// <summary>The longest the limit-reset read may take; the limits from <c>/usage</c> are kept when it takes longer.</summary>
    public static readonly TimeSpan ResetCreditsTimeout = TimeSpan.FromSeconds(15);

    private static readonly string[] Candidates = ["claude", "claude-code"];

    // --bare is left out on purpose: it skips the OAuth sign-in that /usage reads.
    private static readonly string[] CommandArguments =
    [
        "-p",
        "--output-format", "stream-json",
        "--verbose",
        "--no-session-persistence",
        "--strict-mcp-config",
        "/usage"
    ];

    public override string ProviderName => Name;

    protected override string ExecutableProviderKey => "ClaudeCode";

    protected override IReadOnlyList<string> ExecutableCandidates => Candidates;

    protected override string Source => "claude -p --output-format stream-json /usage";

    protected override IReadOnlyList<string> Arguments => CommandArguments;

    protected override ProviderQuotaSnapshot Parse(CliExecutionResult result)
        => ClaudeCodeQuotaParser.Parse(ProviderName, result.ExitCode, result.StandardOutput, result.StandardError);

    protected override async Task<ProviderQuotaSnapshot> CompleteAsync(
        ProviderQuotaSnapshot snapshot,
        CliExecutionResult result,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken cancellationToken)
    {
        if (usageReader is null || !snapshot.IsAvailable)
        {
            return snapshot;
        }

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(ResetCreditsTimeout);
        try
        {
            var read = await usageReader
                .ReadAsync(environment, ClaudeCodeQuotaParser.ReadCliVersion(result.StandardOutput), timeoutSource.Token)
                .ConfigureAwait(false);
            return read.Body is { } body
                ? ClaudeCodeQuotaParser.WithResetCredits(snapshot, body)
                : ClaudeCodeQuotaParser.WithoutResetCredits(snapshot, read.SkipReason ?? "The usage endpoint was not asked.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ClaudeCodeQuotaParser.WithoutResetCredits(
                snapshot,
                $"The usage endpoint did not answer within {ResetCreditsTimeout.TotalSeconds:0} seconds.");
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or UnauthorizedAccessException)
        {
            return ClaudeCodeQuotaParser.WithoutResetCredits(snapshot, exception.Message);
        }
    }
}

/// <summary>
/// Reads the windows from a Claude Code <c>rate_limit_event</c> stream-json line, which Claude Code prints during real turns.
/// </summary>
public static class ClaudeCodeRateLimitEvents
{
    /// <summary>
    /// Reads one stream-json line.
    /// </summary>
    /// <param name="line">The line, as Claude Code printed it.</param>
    /// <param name="windows">The windows the event reports.</param>
    /// <returns><see langword="true" /> when the line is a <c>rate_limit_event</c>.</returns>
    public static bool TryParse(string? line, out IReadOnlyList<ProviderQuotaWindow> windows)
    {
        windows = [];
        if (!QuotaJson.TryParse(line, out var message) || message.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var parsed = ClaudeCodeQuotaParser.TryParseRateLimitEvent(message);
        if (parsed is null)
        {
            return false;
        }

        windows = parsed;
        return true;
    }
}
