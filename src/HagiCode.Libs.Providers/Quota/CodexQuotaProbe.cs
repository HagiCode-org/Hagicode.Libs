using System.Text.Json;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Providers.Codex.AppServer;
using HagiCode.Libs.Providers.Copilot;
using Microsoft.Extensions.Logging;

namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// One app-server connection the Codex probe reads from.
/// </summary>
internal interface ICodexQuotaSession : IAsyncDisposable
{
    Task<JsonElement> ReadAccountAsync(CancellationToken cancellationToken);

    Task<JsonElement> ReadRateLimitsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Opens app-server connections for the Codex probe.
/// </summary>
internal interface ICodexQuotaSessionFactory
{
    Task<ICodexQuotaSession> OpenAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> environment,
        string workingDirectory,
        CancellationToken cancellationToken);
}

/// <summary>
/// Reads Codex's plan rate limits through <c>codex app-server</c>: <c>account/read</c> first, then
/// <c>account/rateLimits/read</c>. The app-server reads the CLI's own sign-in and refreshes it the way the CLI does.
/// </summary>
internal sealed class CodexQuotaProbe(
    CliExecutableResolver executableResolver,
    ICodexQuotaSessionFactory sessionFactory,
    IRuntimeEnvironmentResolver? runtimeEnvironmentResolver = null,
    TimeSpan? timeout = null,
    TimeProvider? timeProvider = null)
    : ProviderQuotaProbeBase(executableResolver, runtimeEnvironmentResolver, timeout, timeProvider)
{
    public const string Name = "codex";

    private static readonly string[] Candidates = ["codex", "codex-cli"];

    private readonly ICodexQuotaSessionFactory _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));

    public override string ProviderName => Name;

    protected override string ExecutableProviderKey => "Codex";

    protected override IReadOnlyList<string> ExecutableCandidates => Candidates;

    protected override string Source => "codex app-server account/rateLimits/read";

    protected override async Task<ProviderQuotaSnapshot> ProbeCoreAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken cancellationToken)
    {
        await using var session = await _sessionFactory.OpenAsync(executablePath, environment, WorkingDirectory, cancellationToken).ConfigureAwait(false);
        var account = await session.ReadAccountAsync(cancellationToken).ConfigureAwait(false);
        if (CodexQuotaParser.CheckAccount(ProviderName, account) is { } final)
        {
            return final;
        }

        var rateLimits = await session.ReadRateLimitsAsync(cancellationToken).ConfigureAwait(false);
        return CodexQuotaParser.Parse(ProviderName, account, rateLimits);
    }
}

/// <summary>
/// Opens a real <c>codex app-server</c> process through <see cref="CodexAppServerSession" />.
/// </summary>
internal sealed class CodexAppServerQuotaSessionFactory(
    CliProcessManager? processManager = null,
    ILogger? logger = null) : ICodexQuotaSessionFactory
{
    public async Task<ICodexQuotaSession> OpenAsync(
        string executablePath,
        IReadOnlyDictionary<string, string?> environment,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        // The app-server process starts from an empty environment, so it gets the whole process environment with the
        // runtime overrides on top.
        var processEnvironment = CodexAppServerSession.BuildEnvironment(CopilotProcessEnvironment.Create(environment), baseUrl: null, apiKey: null);
        var session = await CodexAppServerSession.OpenAsync(
            executablePath,
            processEnvironment,
            workingDirectory,
            userInputHandler: null,
            questionTimeout: System.Threading.Timeout.InfiniteTimeSpan,
            logger,
            cancellationToken,
            resourceLimitProvider: null,
            processManager: processManager).ConfigureAwait(false);
        return new Session(session);
    }

    private sealed class Session(CodexAppServerSession session) : ICodexQuotaSession
    {
        public Task<JsonElement> ReadAccountAsync(CancellationToken cancellationToken) => session.ReadAccountAsync(cancellationToken);

        public Task<JsonElement> ReadRateLimitsAsync(CancellationToken cancellationToken) => session.ReadRateLimitsAsync(cancellationToken);

        public ValueTask DisposeAsync() => session.DisposeAsync();
    }
}
