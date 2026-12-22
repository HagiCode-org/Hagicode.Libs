using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Execution;
using HagiCode.Libs.Providers.Codex.AppServer;
using HagiCode.Libs.Providers.Quota;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests.Quota;

/// <summary>
/// Drives the quota probes against fake CLIs: executable lookup, the command they run, time limits, cancellation and how
/// failures are reported.
/// </summary>
public sealed class QuotaProbeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Missing_executable_is_reported_without_running_anything()
    {
        var facade = new RecordingFacade(Success("{}"));
        var probe = new GrokQuotaProbe(new FixedResolver(null), facade, timeProvider: new FixedTime(Now));

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.ExecutableNotFound);
        snapshot.ProviderName.ShouldBe("grok");
        snapshot.Source.ShouldBe("grok usage --json");
        snapshot.CapturedAtUtc.ShouldBe(Now);
        facade.LastRequest.ShouldBeNull();
    }

    [Test]
    public async Task Command_probe_runs_the_cli_with_its_arguments_in_the_temp_directory()
    {
        var resolver = new FixedResolver("/opt/agy");
        var facade = new RecordingFacade(Success("""{"status":"SUCCESS","command":{"data":{"groups":[{"name":"g","buckets":[{"id":"b","window":"5h","remaining_fraction":0.25}]}]}}}"""));
        var probe = new AntigravityQuotaProbe(resolver, facade, new FixedEnvironment(), timeProvider: new FixedTime(Now));

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        snapshot.Windows.ShouldHaveSingleItem().UsedPercent.ShouldBe(75);
        snapshot.CapturedAtUtc.ShouldBe(Now);
        resolver.LastProviderKey.ShouldBe("Antigravity");
        resolver.LastEnvironment.ShouldNotBeNull()["PATH"].ShouldBe("/fake/bin");
        var request = facade.LastRequest.ShouldNotBeNull();
        request.ExecutablePath.ShouldBe("/opt/agy");
        request.Arguments.ShouldBe(["usage", "--json"]);
        request.WorkingDirectory.ShouldBe(Path.GetTempPath());
        request.ApplyResourceLimits.ShouldBeFalse();
        request.Timeout.ShouldBe(ProviderQuotaProbeBase.DefaultTimeout);
    }

    [Test]
    public async Task Claude_probe_runs_usage_without_a_model_call_or_mcp_servers()
    {
        var facade = new RecordingFacade(Success("""{"type":"result","is_error":false,"result":""}"""));
        var probe = new ClaudeCodeQuotaProbe(new FixedResolver("/usr/bin/claude"), facade);

        await probe.ProbeAsync();

        var arguments = facade.LastRequest.ShouldNotBeNull().Arguments;
        arguments.ShouldContain("-p");
        arguments.ShouldContain("--no-session-persistence");
        arguments.ShouldContain("--strict-mcp-config");
        arguments.ShouldNotContain("--bare");
        arguments[^1].ShouldBe("/usage");
    }

    [Test]
    public async Task Facade_time_out_is_reported_as_timed_out()
    {
        var facade = new RecordingFacade(new CliExecutionResult
        {
            Status = CliExecutionStatus.TimedOut,
            CommandPreview = "grok usage --json",
            TimedOut = true
        });
        var probe = new GrokQuotaProbe(new FixedResolver("/usr/bin/grok"), facade, timeout: TimeSpan.FromSeconds(5));

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.TimedOut);
        snapshot.Message.ShouldBe("grok usage --json did not answer within 5 seconds.");
    }

    [Test]
    public async Task Probe_that_outlives_its_time_limit_is_timed_out()
    {
        var reader = new CopilotReader(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return [];
        });
        var probe = new CopilotQuotaProbe(new FixedResolver("/usr/bin/copilot"), reader, timeout: TimeSpan.FromMilliseconds(50));

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.TimedOut);
    }

    [Test]
    public async Task Caller_cancellation_is_thrown()
    {
        using var cancellation = new CancellationTokenSource();
        var reader = new CopilotReader(async (_, cancellationToken) =>
        {
            await cancellation.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
            return [];
        });
        var probe = new CopilotQuotaProbe(new FixedResolver("/usr/bin/copilot"), reader);

        await Should.ThrowAsync<OperationCanceledException>(() => probe.ProbeAsync(cancellation.Token));
    }

    [Test]
    public async Task Copilot_authentication_failure_is_not_signed_in()
    {
        var reader = new CopilotReader((_, _) => throw new InvalidOperationException("Session error: no authentication info available"));
        var probe = new CopilotQuotaProbe(new FixedResolver("/usr/bin/copilot"), reader);

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.NotSignedIn);
        snapshot.Source.ShouldBe("copilot account.getQuota");
    }

    [Test]
    public async Task Copilot_probe_passes_the_resolved_cli_and_environment_to_the_reader()
    {
        var reader = new CopilotReader((_, _) => Task.FromResult<IReadOnlyList<CopilotQuotaEntry>>(
            [new CopilotQuotaEntry("premium_interactions", 300, 30, 90, false, 0, true, null)]));
        var probe = new CopilotQuotaProbe(new FixedResolver("/usr/bin/copilot"), reader, new FixedEnvironment());

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        reader.LastExecutablePath.ShouldBe("/usr/bin/copilot");
        reader.LastEnvironment.ShouldNotBeNull()["PATH"].ShouldBe("/fake/bin");
    }

    [Test]
    public async Task Codex_without_an_account_stops_before_reading_rate_limits()
    {
        var session = new CodexSession("""{"account":null}""", "{}");
        var probe = new CodexQuotaProbe(new FixedResolver("/usr/bin/codex"), new CodexSessions(session));

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.NotSignedIn);
        session.RateLimitReads.ShouldBe(0);
        session.Disposed.ShouldBeTrue();
    }

    [Test]
    public async Task Codex_reads_rate_limits_and_closes_the_app_server()
    {
        var session = new CodexSession(
            """{"account":{"type":"chatgpt","planType":"pro"}}""",
            """{"rateLimits":{"limitId":"codex","primary":{"usedPercent":40,"windowDurationMins":300,"resetsAt":1797993920}}}""");
        var probe = new CodexQuotaProbe(new FixedResolver("/usr/bin/codex"), new CodexSessions(session));

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        snapshot.Plan.ShouldBe("pro");
        snapshot.Windows.ShouldHaveSingleItem().UsedPercent.ShouldBe(40);
        session.Disposed.ShouldBeTrue();
    }

    [Test]
    public async Task Codex_error_reply_is_a_failure_with_its_message()
    {
        var session = new CodexSession("""{"account":{"type":"chatgpt"}}""", null);
        var probe = new CodexQuotaProbe(new FixedResolver("/usr/bin/codex"), new CodexSessions(session));

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Failed);
        snapshot.Message.ShouldBe("rate limits unavailable");
        session.Disposed.ShouldBeTrue();
    }

    [Test]
    public async Task Codex_app_server_client_sends_the_account_requests()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = new CodexAppServerScriptedServer();
        await using var client = new CodexAppServerClient(server.ClientReader, server.ClientWriter, null, Timeout.InfiniteTimeSpan);
        client.Start();

        var account = client.ReadAccountAsync(cts.Token);
        var accountRequest = await server.AnswerAsync("account/read", new JsonObject { ["account"] = null }, cts.Token);
        (await account).GetProperty("account").ValueKind.ShouldBe(JsonValueKind.Null);
        accountRequest["params"]!["refreshToken"]!.GetValue<bool>().ShouldBeFalse();

        var rateLimits = client.ReadRateLimitsAsync(cts.Token);
        var rateLimitsRequest = await server.AnswerAsync("account/rateLimits/read", new JsonObject { ["rateLimits"] = new JsonObject() }, cts.Token);
        (await rateLimits).TryGetProperty("rateLimits", out _).ShouldBeTrue();
        rateLimitsRequest["params"].ShouldBeNull();
    }

    [Test]
    public async Task Service_probes_every_provider_and_finds_one_by_name()
    {
        var service = new ProviderQuotaService(
        [
            new StubProbe("codex", ProviderQuotaStatus.Available),
            new StubProbe("grok", ProviderQuotaStatus.NotSignedIn)
        ]);

        var all = await service.ProbeAllAsync();
        var grok = await service.ProbeAsync("GROK").ShouldNotBeNull();

        all.Select(static snapshot => snapshot.ProviderName).ShouldBe(["codex", "grok"]);
        grok.Status.ShouldBe(ProviderQuotaStatus.NotSignedIn);
        service.ProbeAsync("kimi").ShouldBeNull();
    }

    [Test]
    public async Task AddHagiCodeLibs_registers_a_probe_for_each_quota_provider()
    {
        await using var services = new ServiceCollection().AddHagiCodeLibs().BuildServiceProvider();

        var service = services.GetRequiredService<ProviderQuotaService>();

        service.ProviderNames.ShouldBe(["claude-code", "codex", "copilot", "grok", "antigravity"]);
        var providerNames = services.GetServices<ICliProvider>().Select(static provider => provider.Name).ToHashSet();
        service.ProviderNames.ShouldAllBe(name => providerNames.Contains(name));
    }

    private static CliExecutionResult Success(string standardOutput) => new()
    {
        Status = CliExecutionStatus.Success,
        ExitCode = 0,
        CommandPreview = "cli",
        StandardOutput = standardOutput
    };

    private sealed class FixedResolver(string? path) : CliExecutableResolver
    {
        public string? LastProviderKey { get; private set; }

        public IReadOnlyDictionary<string, string?>? LastEnvironment { get; private set; }

        public override CliExecutableLookupResult ResolveProviderExecutable(
            string providerName,
            IEnumerable<string> executableNames,
            IReadOnlyDictionary<string, string?>? environmentVariables = null)
        {
            LastProviderKey = providerName;
            LastEnvironment = environmentVariables;
            return path is null
                ? new CliExecutableLookupResult(null, CliExecutableNotFoundReason.NotInstalled, [])
                : new CliExecutableLookupResult(path, null, []) { AcceptedPaths = [path] };
        }
    }

    private sealed class FixedEnvironment : IRuntimeEnvironmentResolver
    {
        public Task<IReadOnlyDictionary<string, string?>> ResolveAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?> { ["PATH"] = "/fake/bin" });
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingFacade(CliExecutionResult result) : ICliExecutionFacade
    {
        public CliExecutionRequest? LastRequest { get; private set; }

        public Task<CliExecutionResult> ExecuteAsync(CliExecutionRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(result);
        }

        public async IAsyncEnumerable<CliExecutionEvent> ExecuteStreamingAsync(
            CliExecutionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            await Task.Yield();
            yield break;
        }
    }

    private sealed class CopilotReader(
        Func<string, CancellationToken, Task<IReadOnlyList<CopilotQuotaEntry>>> read) : ICopilotQuotaReader
    {
        public string? LastExecutablePath { get; private set; }

        public IReadOnlyDictionary<string, string?>? LastEnvironment { get; private set; }

        public Task<IReadOnlyList<CopilotQuotaEntry>> ReadAsync(
            string executablePath,
            IReadOnlyDictionary<string, string?> environment,
            string workingDirectory,
            CancellationToken cancellationToken)
        {
            LastExecutablePath = executablePath;
            LastEnvironment = environment;
            return read(executablePath, cancellationToken);
        }
    }

    private sealed class CodexSessions(CodexSession session) : ICodexQuotaSessionFactory
    {
        public Task<ICodexQuotaSession> OpenAsync(
            string executablePath,
            IReadOnlyDictionary<string, string?> environment,
            string workingDirectory,
            CancellationToken cancellationToken)
            => Task.FromResult<ICodexQuotaSession>(session);
    }

    private sealed class CodexSession(string account, string? rateLimits) : ICodexQuotaSession
    {
        public int RateLimitReads { get; private set; }

        public bool Disposed { get; private set; }

        public Task<JsonElement> ReadAccountAsync(CancellationToken cancellationToken) => Task.FromResult(Parse(account));

        public Task<JsonElement> ReadRateLimitsAsync(CancellationToken cancellationToken)
        {
            RateLimitReads++;
            return rateLimits is null
                ? Task.FromException<JsonElement>(new InvalidOperationException("rate limits unavailable"))
                : Task.FromResult(Parse(rateLimits));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        private static JsonElement Parse(string text)
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
    }

    private sealed class StubProbe(string name, ProviderQuotaStatus status) : IProviderQuotaProbe
    {
        public string ProviderName => name;

        public Task<ProviderQuotaSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ProviderQuotaSnapshot { ProviderName = name, Status = status });
    }
}
