using System.Net;
using System.Runtime.CompilerServices;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Execution;
using HagiCode.Libs.Providers.Quota;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests.Quota;

/// <summary>
/// Covers Claude Code's limit resets: reading the <c>cedar_ember</c> block, the OAuth usage request, and how the Claude probe
/// keeps its <c>/usage</c> limits when the resets cannot be read.
/// </summary>
public sealed class ClaudeCodeResetCreditsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private const string UsageOutput =
        """
        {"type":"system","subtype":"init","apiKeySource":"none","claude_code_version":"2.1.354"}
        {"type":"assistant","usage_report":{"session":{},"rate_limits":{"limits":[{"kind":"session","group":"session","percent":44,"resets_at":"2026-12-23T01:50:00+00:00","is_active":true}]}}}
        {"type":"result","subtype":"success","is_error":false,"local_command":"usage","result":"Current session: 44% used"}
        """;

    private const string UsageBody =
        """
        {"five_hour":{"utilization":44.0},"cedar_ember":{"eligible":true,"ineligible_reason":null,"at_limit":false,"exhausted":[],
         "grants":[{"id":"full-reset-2612","label":"One full limit reset (December 2026)","resets_total":1,"resets_left":1,
           "starts_at":"2026-12-21T19:00:00+00:00","ends_at":"2026-12-25T07:59:00+00:00",
           "clears":["five_hour","seven_day","seven_day_cowork"],"paused":false,"usable_now":true,"use_requires_limit":false,
           "type":"full","unavailable_reason":null}],
         "next_grant_id":"full-reset-2612","weekly_resets_at":"2026-12-28T01:00:00+00:00","cooldown_until":null}}
        """;

    [Test]
    public void Cedar_ember_grants_become_reset_credit_details()
    {
        var snapshot = ClaudeCodeQuotaParser.WithResetCredits(Available(), UsageBody);

        var details = snapshot.Details;
        details["existing"].ShouldBe("kept");
        details["resetCredits.status"].ShouldBe("ok");
        details["resetCredits.source"].ShouldBe("GET /api/oauth/usage?cedar_ember=1");
        details["resetCredits.availableCount"].ShouldBe("1");
        details["resetCredits.eligible"].ShouldBe("true");
        details["resetCredits.atLimit"].ShouldBe("false");
        details["resetCredits.nextGrantId"].ShouldBe("full-reset-2612");
        details["resetCredits.weeklyResetsAt"].ShouldBe("2026-12-28T01:00:00.0000000+00:00");
        details.ShouldNotContainKey("resetCredits.cooldownUntil");
        details.ShouldNotContainKey("resetCredits.ineligibleReason");
        details["resetCredits.0.id"].ShouldBe("full-reset-2612");
        details["resetCredits.0.title"].ShouldBe("One full limit reset (December 2026)");
        details["resetCredits.0.resetType"].ShouldBe("full");
        details["resetCredits.0.status"].ShouldBe("available");
        details["resetCredits.0.resetsTotal"].ShouldBe("1");
        details["resetCredits.0.resetsLeft"].ShouldBe("1");
        details["resetCredits.0.usableNow"].ShouldBe("true");
        details["resetCredits.0.startsAt"].ShouldBe("2026-12-21T19:00:00.0000000+00:00");
        details["resetCredits.0.expiresAt"].ShouldBe("2026-12-25T07:59:00.0000000+00:00");
        details["resetCredits.0.clears"].ShouldBe("five_hour,seven_day,seven_day_cowork");
        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
    }

    [TestCase("""{"paused":true,"resets_left":1,"usable_now":false}""", "paused", "1")]
    [TestCase("""{"paused":false,"resets_left":0,"usable_now":false}""", "used", "0")]
    [TestCase("""{"paused":false,"resets_left":2,"usable_now":false}""", "unavailable", "2")]
    public void Grant_status_follows_its_flags(string grant, string expectedStatus, string expectedCount)
    {
        var snapshot = ClaudeCodeQuotaParser.WithResetCredits(Available(), $$$"""{"cedar_ember":{"eligible":true,"grants":[{{{grant}}}]}}""");

        snapshot.Details["resetCredits.0.status"].ShouldBe(expectedStatus);
        snapshot.Details["resetCredits.availableCount"].ShouldBe(expectedCount);
    }

    [Test]
    public void Account_without_a_reset_block_has_none()
    {
        var snapshot = ClaudeCodeQuotaParser.WithResetCredits(Available(), """{"five_hour":null,"cedar_ember":null}""");

        snapshot.Details["resetCredits.status"].ShouldBe("none");
        snapshot.Details["resetCredits.availableCount"].ShouldBe("0");
    }

    [Test]
    public void Body_that_is_not_json_is_unavailable()
    {
        var snapshot = ClaudeCodeQuotaParser.WithResetCredits(Available(), "<html>");

        snapshot.Details["resetCredits.status"].ShouldBe("unavailable");
        snapshot.Details["resetCredits.message"].ShouldBe("The usage endpoint answered with no JSON object.");
        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
    }

    [Test]
    public void Cli_version_comes_from_the_init_line()
    {
        ClaudeCodeQuotaParser.ReadCliVersion(UsageOutput).ShouldBe("2.1.354");
        ClaudeCodeQuotaParser.ReadCliVersion("""{"type":"result"}""").ShouldBeNull();
    }

    [Test]
    public async Task Probe_adds_the_resets_and_passes_the_cli_version_and_environment()
    {
        var reader = new FakeUsageReader((_, _) => Task.FromResult(new ClaudeCodeUsageRead(UsageBody, null)));
        var probe = new ClaudeCodeQuotaProbe(
            new FixedResolver("/usr/bin/claude"), new FixedFacade(UsageOutput), new FixedEnvironment(), usageReader: reader);

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        snapshot.Windows.ShouldHaveSingleItem().UsedPercent.ShouldBe(44);
        snapshot.Details["resetCredits.availableCount"].ShouldBe("1");
        reader.LastVersion.ShouldBe("2.1.354");
        reader.LastEnvironment.ShouldNotBeNull()["PATH"].ShouldBe("/fake/bin");
    }

    [Test]
    public async Task Probe_keeps_its_limits_when_the_read_is_skipped_or_fails()
    {
        var skipped = new ClaudeCodeQuotaProbe(
            new FixedResolver("/usr/bin/claude"),
            new FixedFacade(UsageOutput),
            usageReader: new FakeUsageReader((_, _) => Task.FromResult(ClaudeCodeUsageRead.Skipped("token expired"))));
        var failing = new ClaudeCodeQuotaProbe(
            new FixedResolver("/usr/bin/claude"),
            new FixedFacade(UsageOutput),
            usageReader: new FakeUsageReader((_, _) => throw new HttpRequestException("network down")));

        var skippedSnapshot = await skipped.ProbeAsync();
        var failedSnapshot = await failing.ProbeAsync();

        skippedSnapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        skippedSnapshot.Details["resetCredits.status"].ShouldBe("unavailable");
        skippedSnapshot.Details["resetCredits.message"].ShouldBe("token expired");
        failedSnapshot.Status.ShouldBe(ProviderQuotaStatus.Available);
        failedSnapshot.Details["resetCredits.message"].ShouldBe("network down");
    }

    [Test]
    public async Task Probe_does_not_read_resets_when_the_limits_were_not_read()
    {
        var reader = new FakeUsageReader((_, _) => Task.FromResult(new ClaudeCodeUsageRead(UsageBody, null)));
        var probe = new ClaudeCodeQuotaProbe(
            new FixedResolver("/usr/bin/claude"),
            new FixedFacade("""{"type":"result","is_error":true,"result":"Not logged in · Please run /login"}""", exitCode: 1),
            usageReader: reader);

        var snapshot = await probe.ProbeAsync();

        snapshot.Status.ShouldBe(ProviderQuotaStatus.NotSignedIn);
        reader.Calls.ShouldBe(0);
        snapshot.Details.ShouldNotContainKey("resetCredits.status");
    }

    [Test]
    public async Task Reader_sends_the_cli_headers_with_the_stored_token()
    {
        using var home = new TemporaryHome();
        home.WriteCredentials("sk-ant-oat-test", Now.AddHours(2));
        var handler = new RecordingHandler(HttpStatusCode.OK, UsageBody);
        var reader = new ClaudeOAuthUsageReader(new HttpClient(handler), new FixedTime(Now), "https://usage.test/", isMacOS: static () => false);

        var read = await reader.ReadAsync(home.Environment, "2.1.400", CancellationToken.None);

        read.Body.ShouldBe(UsageBody);
        read.SkipReason.ShouldBeNull();
        var request = handler.LastRequest.ShouldNotBeNull();
        request.Method.ShouldBe(HttpMethod.Get);
        request.RequestUri.ShouldBe(new Uri("https://usage.test/api/oauth/usage?cedar_ember=1&skip_spend=1"));
        request.Headers.Authorization.ShouldNotBeNull().Parameter.ShouldBe("sk-ant-oat-test");
        request.Headers.GetValues("anthropic-beta").ShouldBe(["oauth-2025-04-20"]);
        string.Join(' ', request.Headers.GetValues("User-Agent")).ShouldBe("claude-cli/2.1.400 (external, cli)");
    }

    [Test]
    public async Task Reader_uses_the_claude_config_directory()
    {
        using var home = new TemporaryHome();
        var configDirectory = Path.Combine(home.Path, "custom-config");
        home.WriteCredentials("token-in-config-dir", Now.AddHours(2), configDirectory);
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var reader = new ClaudeOAuthUsageReader(new HttpClient(handler), new FixedTime(Now), "https://usage.test", isMacOS: static () => false);
        var environment = new Dictionary<string, string?>(home.Environment) { ["CLAUDE_CONFIG_DIR"] = configDirectory };

        await reader.ReadAsync(environment, null, CancellationToken.None);

        handler.LastRequest.ShouldNotBeNull().Headers.Authorization.ShouldNotBeNull().Parameter.ShouldBe("token-in-config-dir");
    }

    [Test]
    public async Task Reader_skips_an_expired_token_without_sending_anything()
    {
        using var home = new TemporaryHome();
        home.WriteCredentials("expired", Now.AddSeconds(30));
        var handler = new RecordingHandler(HttpStatusCode.OK, UsageBody);
        var reader = new ClaudeOAuthUsageReader(new HttpClient(handler), new FixedTime(Now), "https://usage.test", isMacOS: static () => false);

        var read = await reader.ReadAsync(home.Environment, null, CancellationToken.None);

        read.Body.ShouldBeNull();
        read.SkipReason.ShouldNotBeNull().ShouldContain("expired");
        handler.LastRequest.ShouldBeNull();
    }

    [Test]
    public async Task Reader_skips_when_there_is_no_credentials_file_or_the_endpoint_refuses()
    {
        using var home = new TemporaryHome();
        var handler = new RecordingHandler(HttpStatusCode.Unauthorized, "{}");
        var reader = new ClaudeOAuthUsageReader(new HttpClient(handler), new FixedTime(Now), "https://usage.test", isMacOS: static () => false);

        var missing = await reader.ReadAsync(home.Environment, null, CancellationToken.None);
        home.WriteCredentials("valid", Now.AddHours(1));
        var refused = await reader.ReadAsync(home.Environment, null, CancellationToken.None);

        missing.SkipReason.ShouldNotBeNull().ShouldContain("no credentials file");
        refused.Body.ShouldBeNull();
        refused.SkipReason.ShouldNotBeNull().ShouldStartWith("The usage endpoint answered 401");
    }

    [Test]
    public async Task Reader_on_macos_uses_the_keychain_item_before_the_file()
    {
        using var home = new TemporaryHome();
        home.WriteCredentials("token-in-file", Now.AddHours(2));
        var keychain = new FakeKeychain(Credentials("token-in-keychain", Now.AddHours(2)));
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var reader = new ClaudeOAuthUsageReader(new HttpClient(handler), new FixedTime(Now), "https://usage.test", keychain, static () => true);

        await reader.ReadAsync(home.Environment, null, CancellationToken.None);

        keychain.LastService.ShouldBe("Claude Code-credentials");
        handler.LastRequest.ShouldNotBeNull().Headers.Authorization.ShouldNotBeNull().Parameter.ShouldBe("token-in-keychain");
    }

    [Test]
    public async Task Reader_on_macos_falls_back_to_the_file_and_names_the_keychain_item_when_both_are_missing()
    {
        using var home = new TemporaryHome();
        var keychain = new FakeKeychain(null);
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var reader = new ClaudeOAuthUsageReader(new HttpClient(handler), new FixedTime(Now), "https://usage.test", keychain, static () => true);

        var missing = await reader.ReadAsync(home.Environment, null, CancellationToken.None);
        home.WriteCredentials("token-in-file", Now.AddHours(2));
        await reader.ReadAsync(home.Environment, null, CancellationToken.None);

        missing.SkipReason.ShouldBe("Claude Code keeps no sign-in in the Keychain item Claude Code-credentials or in a credentials file.");
        handler.LastRequest.ShouldNotBeNull().Headers.Authorization.ShouldNotBeNull().Parameter.ShouldBe("token-in-file");
    }

    [Test]
    public async Task Reader_on_macos_skips_an_expired_keychain_token()
    {
        using var home = new TemporaryHome();
        var keychain = new FakeKeychain(Credentials("expired", Now.AddSeconds(10)));
        var handler = new RecordingHandler(HttpStatusCode.OK, "{}");
        var reader = new ClaudeOAuthUsageReader(new HttpClient(handler), new FixedTime(Now), "https://usage.test", keychain, static () => true);

        var read = await reader.ReadAsync(home.Environment, null, CancellationToken.None);

        read.SkipReason.ShouldNotBeNull().ShouldContain("expired");
        handler.LastRequest.ShouldBeNull();
    }

    [Test]
    public async Task Reader_off_macos_never_asks_the_keychain()
    {
        using var home = new TemporaryHome();
        var keychain = new FakeKeychain(Credentials("token-in-keychain", Now.AddHours(2)));
        var reader = new ClaudeOAuthUsageReader(
            new HttpClient(new RecordingHandler(HttpStatusCode.OK, "{}")), new FixedTime(Now), "https://usage.test", keychain, static () => false);

        await reader.ReadAsync(home.Environment, null, CancellationToken.None);

        keychain.LastService.ShouldBeNull();
    }

    [TestCase(null, "Claude Code-credentials")]
    [TestCase("/Users/someone/.claude-work", "Claude Code-credentials-")]
    public void Keychain_service_name_carries_the_config_directory_hash(string? configDirectory, string expectedPrefix)
    {
        var environment = new Dictionary<string, string?> { ["HOME"] = "/Users/someone" };
        if (configDirectory is not null)
        {
            environment["CLAUDE_CONFIG_DIR"] = configDirectory;
        }

        var service = ClaudeOAuthUsageReader.KeychainServiceName(environment);

        service.ShouldStartWith(expectedPrefix);
        if (configDirectory is not null)
        {
            var expectedHash = Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(configDirectory)))[..8];
            service.ShouldBe($"Claude Code-credentials-{expectedHash}");
        }
    }

    private static string Credentials(string accessToken, DateTimeOffset expiresAt)
        => $$$"""{"claudeAiOauth":{"accessToken":"{{{accessToken}}}","refreshToken":"unused","expiresAt":{{{expiresAt.ToUnixTimeMilliseconds()}}}}}""";

    private sealed class FakeKeychain(string? password) : IClaudeKeychainReader
    {
        public string? LastService { get; private set; }

        public Task<string?> ReadPasswordAsync(string service, CancellationToken cancellationToken)
        {
            LastService = service;
            return Task.FromResult(password);
        }
    }

    private static ProviderQuotaSnapshot Available() => new()
    {
        ProviderName = "claude-code",
        Status = ProviderQuotaStatus.Available,
        Details = new Dictionary<string, string> { ["existing"] = "kept" }
    };

    private sealed class TemporaryHome : IDisposable
    {
        public TemporaryHome()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hagicode-claude-home-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            Environment = new Dictionary<string, string?> { ["HOME"] = Path, ["PATH"] = "/fake/bin" };
        }

        public string Path { get; }

        public IReadOnlyDictionary<string, string?> Environment { get; }

        public void WriteCredentials(string accessToken, DateTimeOffset expiresAt, string? directory = null)
        {
            directory ??= System.IO.Path.Combine(Path, ".claude");
            Directory.CreateDirectory(directory);
            File.WriteAllText(
                System.IO.Path.Combine(directory, ".credentials.json"),
                Credentials(accessToken, expiresAt));
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    private sealed class RecordingHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private sealed class FakeUsageReader(
        Func<IReadOnlyDictionary<string, string?>, CancellationToken, Task<ClaudeCodeUsageRead>> read) : IClaudeCodeUsageReader
    {
        public int Calls { get; private set; }

        public string? LastVersion { get; private set; }

        public IReadOnlyDictionary<string, string?>? LastEnvironment { get; private set; }

        public Task<ClaudeCodeUsageRead> ReadAsync(
            IReadOnlyDictionary<string, string?> environment,
            string? cliVersion,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastVersion = cliVersion;
            LastEnvironment = environment;
            return read(environment, cancellationToken);
        }
    }

    private sealed class FixedResolver(string path) : CliExecutableResolver
    {
        public override CliExecutableLookupResult ResolveProviderExecutable(
            string providerName,
            IEnumerable<string> executableNames,
            IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => new(path, null, []) { AcceptedPaths = [path] };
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

    private sealed class FixedFacade(string standardOutput, int exitCode = 0) : ICliExecutionFacade
    {
        public Task<CliExecutionResult> ExecuteAsync(CliExecutionRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new CliExecutionResult
            {
                Status = CliExecutionStatus.Success,
                ExitCode = exitCode,
                CommandPreview = "claude",
                StandardOutput = standardOutput
            });

        public async IAsyncEnumerable<CliExecutionEvent> ExecuteStreamingAsync(
            CliExecutionRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield break;
        }
    }
}
