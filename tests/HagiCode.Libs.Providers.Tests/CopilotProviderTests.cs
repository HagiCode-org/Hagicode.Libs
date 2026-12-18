using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Collections.Concurrent;
using Microsoft.Copilot;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Copilot;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

// Some discovery tests temporarily change the parent process environment.
[NonParallelizable]
public sealed class CopilotProviderTests
{
    private const string RealCliTestsEnvironmentVariable = "HAGICODE_REAL_CLI_TESTS";
    private const string RealCopilotSessionTestsEnvironmentVariable = "HAGICODE_REAL_CLI_COPILOT_SESSION_TESTS";
    [Test]
    public void BuildCliArgs_keeps_every_plugin_dir_and_does_not_swallow_the_next_flag()
    {
        var result = CopilotCliCompatibility.BuildCliArgs(new CopilotOptions
        {
            NoAskUser = false,
            AdditionalArgs = ["--plugin-dir", "/plugins/a", "--plugin-dir=/plugins/b", "--plugin-dir", "--log-level", "debug"]
        });

        result.CliArgs.ShouldBe(["--plugin-dir", "/plugins/a", "--plugin-dir", "/plugins/b", "--log-level", "debug"]);
        result.Diagnostics.ShouldHaveSingleItem();
        result.Diagnostics[0].ShouldContain("missing its required value");
    }

    private static readonly string[] CopilotExecutableCandidates = ["copilot"];
    private static readonly TimeSpan RealCopilotRequestTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan RealCopilotStartupTimeout = TimeSpan.FromSeconds(20);

    [Test]
    public void BuildSdkRequest_includes_typed_runtime_fields_and_filtered_args()
    {
        var provider = CreateProvider();
        var request = provider.BuildSdkRequest(
            new CopilotOptions
            {
                ExecutablePath = "/custom/copilot",
                Model = "claude-sonnet-4.5",
                WorkingDirectory = "/tmp/project",
                SessionId = "copilot-session-123",
                Timeout = TimeSpan.FromMinutes(3),
                IdleTimeout = TimeSpan.FromSeconds(45),
                StartupTimeout = TimeSpan.FromSeconds(15),
                AuthSource = CopilotAuthSource.GitHubToken,
                GitHubToken = "ghu_test",
                Permissions = new CopilotPermissionOptions
                {
                    AllowAllTools = true,
                    AllowedPaths = ["/tmp/project"],
                    AllowedTools = ["grep"],
                    DeniedTools = ["rm"],
                    DeniedUrls = ["example.com"]
                },
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["CUSTOM_FLAG"] = "1"
                },
                AdditionalArgs = ["--config-dir", "/tmp/copilot", "--headless"]
            },
            "hello",
            "/custom/copilot",
            new Dictionary<string, string?>
            {
                ["PATH"] = "/tmp/bin"
            });

        request.CliPath.ShouldBe("/custom/copilot");
        request.Model.ShouldBe("claude-sonnet-4.5");
        request.WorkingDirectory.ShouldBe("/tmp/project");
        request.SessionId.ShouldBe("copilot-session-123");
        request.Timeout.ShouldBe(TimeSpan.FromMinutes(3));
        request.IdleTimeout.ShouldBe(TimeSpan.FromSeconds(45));
        request.StartupTimeout.ShouldBe(TimeSpan.FromSeconds(15));
        request.GitHubToken.ShouldBe("ghu_test");
        request.UseLoggedInUser.ShouldBeFalse();
        request.CliArgs.ShouldBe(
        [
            "--allow-all-tools",
            "--no-ask-user",
            "--add-dir",
            "/tmp/project",
            "--available-tools",
            "grep",
            "--deny-tool",
            "rm",
            "--deny-url",
            "example.com",
            "--config-dir",
            "/tmp/copilot"
        ]);
        request.EnvironmentVariables["CUSTOM_FLAG"].ShouldBe("1");
        request.EnvironmentVariables["COPILOT_INTERNAL_ORIGINATOR_OVERRIDE"].ShouldBe("hagicode_libs_csharp");
    }

    [Test]
    public void BuildSdkRequest_preserves_fusion_tier_intent()
    {
        var provider = CreateProvider();

        var request = provider.BuildSdkRequest(
            new CopilotOptions
            {
                Model = "fusion",
                FusionTier = CopilotFusionTier.High
            },
            "hello",
            "/custom/copilot",
            new Dictionary<string, string?>());

        request.Model.ShouldBe("fusion");
        request.FusionTier.ShouldBe(CopilotFusionTier.High);
    }

    [Test]
    [TestCase(0)]
    [TestCase(42)]
    public void BuildSdkRequest_rejects_undefined_fusion_tier_values(int value)
    {
        var provider = CreateProvider();

        var exception = Should.Throw<InvalidOperationException>(() =>
            provider.BuildSdkRequest(
                new CopilotOptions { FusionTier = (CopilotFusionTier)value },
                "hello",
                "/custom/copilot",
                new Dictionary<string, string?>()));

        exception.Message.ShouldContain("FusionTier");
    }

    [Test]
    public void Fusion_compatibility_distinguishes_supported_unsupported_and_unknown_outcomes()
    {
        static CopilotFusionCompatibilityResult Evaluate(
            string? cliVersion,
            bool? cliSupportsTier,
            string? sdkVersion,
            bool sdkHasTypedTierApi,
            bool gatewayMapsTier,
            CopilotFusionTier? tier,
            CopilotFusionOperation operation = CopilotFusionOperation.Create,
            bool officialDefaultVerified = true,
            bool resetSupported = true)
        {
            return CopilotFusionCompatibility.Evaluate(
                "/resolved/copilot",
                cliVersion,
                cliSupportsTier,
                sdkVersion,
                sdkHasTypedTierApi,
                gatewayMapsTier,
                "fusion",
                tier,
                operation,
                officialDefaultVerified,
                resetSupported);
        }

        Evaluate("copilot 2.0.0", true, "1.0.0-beta.11", true, true, CopilotFusionTier.Standard)
            .Status.ShouldBe(CopilotFusionCompatibilityStatus.Supported);
        Evaluate("copilot 1.0.10", false, "1.0.0-beta.11", true, true, CopilotFusionTier.High)
            .Status.ShouldBe(CopilotFusionCompatibilityStatus.Unsupported);
        Evaluate("copilot 2.0.0", true, "1.0.0-beta.10", false, false, CopilotFusionTier.Max)
            .Status.ShouldBe(CopilotFusionCompatibilityStatus.Unsupported);
        Evaluate(null, null, "1.0.0-beta.11", true, true, CopilotFusionTier.Max)
            .Status.ShouldBe(CopilotFusionCompatibilityStatus.Unknown);
        Evaluate("copilot 2.0.0", true, "1.0.0-beta.11", true, true, null, officialDefaultVerified: false)
            .Status.ShouldBe(CopilotFusionCompatibilityStatus.Unknown);
        Evaluate("copilot 2.0.0", true, "1.0.0-beta.11", true, true, CopilotFusionTier.High, CopilotFusionOperation.Reset, resetSupported: false)
            .Status.ShouldBe(CopilotFusionCompatibilityStatus.Unsupported);
    }

    [Test]
    public async Task ExecuteAsync_forwards_supported_fusion_using_the_resolved_executable()
    {
        var processManager = new StubCliProcessManager
        {
            ExecuteResults = new Queue<ProcessResult>(
            [
                new ProcessResult(0, "copilot 99.0.0", string.Empty),
                new ProcessResult(0, "Usage: copilot [options] --fusion-tier <standard|high|max>", string.Empty)
            ])
        };
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(
            gateway,
            new Dictionary<string, string?> { ["PATH"] = "/unrelated/bin" },
            processManager);

        await ReadExecutionMessagesAsync(
            provider,
            new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion", FusionTier = CopilotFusionTier.High },
            "test prompt");

        CopilotFusionCompatibility.HasTypedFusionTierApi.ShouldBeTrue();
        processManager.ExecutedContexts.Select(static context => context.ExecutablePath).ShouldBe(
            ["/resolved/copilot", "/resolved/copilot"]);
        processManager.ExecutedContexts[0].EnvironmentVariables!["PATH"]!.ShouldBe("/unrelated/bin");
        processManager.ExecutedContexts[1].Arguments.ShouldBe(["--help"]);
        gateway.SendPromptInvocationCount.ShouldBe(1);
    }

    [Test]
    public async Task CheckFusionCompatibility_accepts_a_supported_fusion_tier_and_starts_no_session()
    {
        var processManager = new StubCliProcessManager
        {
            ExecuteResults = new Queue<ProcessResult>(
            [
                new ProcessResult(0, "copilot 99.0.0", string.Empty),
                new ProcessResult(0, "Usage: copilot [options] --fusion-tier <standard|high|max>", string.Empty)
            ])
        };
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(
            gateway,
            new Dictionary<string, string?> { ["PATH"] = "/unrelated/bin" },
            processManager);

        var result = await provider.CheckFusionCompatibilityAsync(
            new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion", FusionTier = CopilotFusionTier.High });

        result.Status.ShouldBe(CopilotFusionPreflightStatus.Supported);
        result.Message.ShouldBeNull();
        processManager.ExecutedContexts.Select(static context => context.ExecutablePath).ShouldBe(
            ["/resolved/copilot", "/resolved/copilot"]);
        gateway.CreatedRuntimeCount.ShouldBe(0);
        gateway.SendPromptInvocationCount.ShouldBe(0);
        gateway.SendPromptCallCount.ShouldBe(0);
    }

    [Test]
    public async Task CheckFusionCompatibility_leaves_a_single_model_request_unprobed_and_supported()
    {
        var processManager = new StubCliProcessManager();
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        var result = await provider.CheckFusionCompatibilityAsync(
            new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "gpt-5-mini" });

        result.Status.ShouldBe(CopilotFusionPreflightStatus.Supported);
        result.Message.ShouldBeNull();
        processManager.ExecutedContexts.ShouldBeEmpty();
        gateway.CreatedRuntimeCount.ShouldBe(0);
    }

    [Test]
    public async Task ExecuteAsync_blocks_unspecified_fusion_tier_when_cli_capability_is_unknown()
    {
        var processManager = new StubCliProcessManager
        {
            ExecuteResults = new Queue<ProcessResult>(
            [
                new ProcessResult(0, "copilot 1.0.105", string.Empty),
                new ProcessResult(0, "Copilot CLI help without Fusion tier support.", string.Empty)
            ])
        };
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await ReadExecutionMessagesAsync(
                provider,
                new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion" },
                "do not send this prompt");
        });

        var errorMessage = exception?.Message ?? throw new InvalidOperationException("Expected a Fusion compatibility failure.");
        errorMessage.ShouldContain("could not be determined");
        errorMessage.ShouldContain("requested tier='unspecified'");
        errorMessage.ShouldContain("effective tier='unknown'");
        gateway.CreatedRuntimeCount.ShouldBe(0);
        gateway.SendPromptInvocationCount.ShouldBe(0);
    }

    [Test]
    public async Task ExecuteAsync_blocks_explicit_fusion_tier_reset_before_session_operations()
    {
        var processManager = new StubCliProcessManager
        {
            ExecuteResults = new Queue<ProcessResult>(
            [
                new ProcessResult(0, "copilot 1.0.105", string.Empty),
                new ProcessResult(0, "Copilot CLI help without Fusion tier support.", string.Empty)
            ])
        };
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await ReadExecutionMessagesAsync(
                provider,
                new CopilotOptions
                {
                    ExecutablePath = "/resolved/copilot",
                    Model = "fusion",
                    FusionTierIsExplicitlyUnset = true
                },
                "do not send this prompt");
        });

        var errorMessage = exception?.Message ?? throw new InvalidOperationException("Expected a Fusion compatibility failure.");
        errorMessage.ShouldContain("native reset to the official Fusion default is unsupported or unverified");
        errorMessage.ShouldContain("requested tier='unspecified'");
        gateway.CreatedRuntimeCount.ShouldBe(0);
        gateway.SendPromptInvocationCount.ShouldBe(0);
        gateway.SendPromptCallCount.ShouldBe(0);
    }

    [Test]
    public async Task ExecuteAsync_blocks_fusion_restore_before_gateway_session_operations()
    {
        var processManager = new StubCliProcessManager
        {
            ExecuteResults = new Queue<ProcessResult>(
            [
                new ProcessResult(0, "copilot 1.0.105", string.Empty),
                new ProcessResult(0, "Copilot CLI help without Fusion tier support.", string.Empty),
                new ProcessResult(1, string.Empty, "error: unknown option '--fusion-tier'")
            ])
        };
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await ReadExecutionMessagesAsync(
                provider,
                new CopilotOptions
                {
                    ExecutablePath = "/resolved/copilot",
                    Model = "fusion",
                    FusionTier = CopilotFusionTier.Max,
                    SessionId = "existing-session"
                },
                "do not send this prompt");
        });

        (exception?.Message ?? throw new InvalidOperationException("Expected a Fusion compatibility failure."))
            .ShouldContain("does not support the '--fusion-tier' option");
        gateway.CreatedRuntimeCount.ShouldBe(0);
        gateway.SendPromptInvocationCount.ShouldBe(0);
        gateway.SendPromptCallCount.ShouldBe(0);
    }

    [Test]
    public async Task ExecuteAsync_rejects_concrete_fusion_tier_with_single_model_before_any_probe_or_session()
    {
        var processManager = new KeyedCliProcessManager(_ => throw new InvalidOperationException("No probe is expected."));
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ReadExecutionMessagesAsync(
                provider,
                new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "gpt-5", FusionTier = CopilotFusionTier.High },
                "do not send this prompt"));

        exception.Message.ShouldContain("requires Model 'fusion'");
        processManager.ExecutedContexts.ShouldBeEmpty();
        gateway.CreatedRuntimeCount.ShouldBe(0);
        gateway.SendPromptInvocationCount.ShouldBe(0);
    }

    [Test]
    public async Task ExecuteAsync_rejects_undefined_fusion_tier_before_any_probe_or_session()
    {
        var processManager = new KeyedCliProcessManager(_ => throw new InvalidOperationException("No probe is expected."));
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ReadExecutionMessagesAsync(
                provider,
                new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion", FusionTier = (CopilotFusionTier)42 },
                "do not send this prompt"));

        exception.Message.ShouldContain("FusionTier must be Standard, High, or Max");
        processManager.ExecutedContexts.ShouldBeEmpty();
        gateway.CreatedRuntimeCount.ShouldBe(0);
    }

    [Test]
    public async Task ExecuteAsync_evaluates_only_the_resolved_executable_not_an_unrelated_path_copilot()
    {
        var processManager = new KeyedCliProcessManager(context =>
            (context.ExecutablePath, string.Join(' ', context.Arguments)) switch
            {
                ("/resolved/copilot", "--help") => new ProcessResult(0, "Usage: copilot --model <model> --auto-tier <preference>", string.Empty),
                ("/resolved/copilot", "--fusion-tier __hagicode_invalid_tier__") => new ProcessResult(1, string.Empty, "error: unknown option '--fusion-tier'"),
                ("/resolved/copilot", _) => new ProcessResult(0, "copilot 1.0.105", string.Empty),
                ("/unrelated/bin/copilot", "--help") => new ProcessResult(0, "Usage: copilot --fusion-tier <standard|high|max>", string.Empty),
                ("/unrelated/bin/copilot", _) => new ProcessResult(0, "copilot 2.0.0", string.Empty),
                _ => new ProcessResult(1, string.Empty, "unexpected executable")
            });
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(
            gateway,
            new Dictionary<string, string?> { ["PATH"] = "/unrelated/bin" },
            processManager);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ReadExecutionMessagesAsync(
                provider,
                new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion", FusionTier = CopilotFusionTier.Standard },
                "do not send this prompt"));

        exception.Message.ShouldContain("copilot 1.0.105");
        exception.Message.ShouldContain("does not support the '--fusion-tier' option");
        exception.Message.ShouldNotContain("copilot 2.0.0");
        processManager.ExecutedContexts.Select(static context => context.ExecutablePath).Distinct().ShouldBe(["/resolved/copilot"]);
        gateway.CreatedRuntimeCount.ShouldBe(0);
        gateway.SendPromptInvocationCount.ShouldBe(0);
    }

    [TestCase(null)]
    [TestCase(CopilotFusionTier.Max)]
    public async Task ExecuteAsync_hidden_fusion_flag_is_verified_without_starting_a_cli_session(CopilotFusionTier? tier)
    {
        var processManager = new KeyedCliProcessManager(context =>
            string.Join(' ', context.Arguments) switch
            {
                "--help" => new ProcessResult(0, "Usage: copilot --auto-tier <preference>", string.Empty),
                "--fusion-tier __hagicode_invalid_tier__" => new ProcessResult(1, string.Empty,
                    "error: invalid value '__hagicode_invalid_tier__' for '--fusion-tier <tier>'\n  [possible values: standard, high, max]"),
                _ => new ProcessResult(0, "copilot 1.0.112", string.Empty)
            });
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        await ReadExecutionMessagesAsync(
            provider,
            new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion", FusionTier = tier },
            "test prompt");

        processManager.ExecutedContexts.ShouldContain(context =>
            context.Arguments.SequenceEqual(new[] { "--fusion-tier", "__hagicode_invalid_tier__" }));
        gateway.SendPromptInvocationCount.ShouldBe(1);
    }

    [Test]
    public async Task ExecuteAsync_older_cli_without_fusion_tier_option_is_reported_with_its_version()
    {
        var processManager = new KeyedCliProcessManager(context =>
            string.Join(' ', context.Arguments) switch
            {
                "--help" => new ProcessResult(0, "Usage: copilot --auto-tier <preference>", string.Empty),
                "--fusion-tier __hagicode_invalid_tier__" => new ProcessResult(1, string.Empty, "error: unknown option '--fusion-tier'"),
                _ => new ProcessResult(0, "copilot 1.0.10", string.Empty)
            });
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ReadExecutionMessagesAsync(
                provider,
                new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion", FusionTier = CopilotFusionTier.High },
                "do not send this prompt"));

        exception.Message.ShouldContain("CLI version: copilot 1.0.10");
        exception.Message.ShouldContain("does not support the '--fusion-tier' option");
        gateway.CreatedRuntimeCount.ShouldBe(0);
        gateway.SendPromptInvocationCount.ShouldBe(0);
    }

    [Test]
    public async Task ExecuteAsync_failed_cli_probes_leave_fusion_capability_unknown_and_block_execution()
    {
        var processManager = new KeyedCliProcessManager(_ => new ProcessResult(1, string.Empty, "probe failed"));
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await ReadExecutionMessagesAsync(
                provider,
                new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion", FusionTier = CopilotFusionTier.Standard },
                "do not send this prompt"));

        exception.Message.ShouldContain("CLI version: unknown");
        exception.Message.ShouldContain("could not be determined from its help or parser output");
        processManager.ExecutedContexts.Select(static context => context.ExecutablePath).Distinct().ShouldBe(["/resolved/copilot"]);
        gateway.CreatedRuntimeCount.ShouldBe(0);
        gateway.SendPromptInvocationCount.ShouldBe(0);
    }

    [Test]
    public async Task Concurrent_fusion_executions_with_different_tiers_reject_independently()
    {
        var processManager = new KeyedCliProcessManager(context =>
            string.Join(' ', context.Arguments) == "--help"
                ? new ProcessResult(0, "Usage: copilot --auto-tier <preference>", string.Empty)
                : new ProcessResult(0, "copilot 1.0.105", string.Empty));
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>(), processManager);

        var messages = await Task.WhenAll(new[] { CopilotFusionTier.Standard, CopilotFusionTier.High, CopilotFusionTier.Max }.Select(
            async tier =>
            {
                var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
                    await ReadExecutionMessagesAsync(
                        provider,
                        new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion", FusionTier = tier },
                        "do not send this prompt"));
                return exception.Message;
            }));

        messages.Length.ShouldBe(3);
        messages.Count(static message => message.Contains("requested tier='standard'")).ShouldBe(1);
        messages.Count(static message => message.Contains("requested tier='high'")).ShouldBe(1);
        messages.Count(static message => message.Contains("requested tier='max'")).ShouldBe(1);
        gateway.CreatedRuntimeCount.ShouldBe(0);
        gateway.SendPromptInvocationCount.ShouldBe(0);
    }

    [Test]
    public async Task Concurrent_single_model_executions_each_send_exactly_one_prompt_without_fusion_configuration()
    {
        var gateway = new StubCopilotSdkGateway([]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>());

        await Task.WhenAll(
            ReadExecutionMessagesAsync(provider, new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "gpt-5" }, "first prompt"),
            ReadExecutionMessagesAsync(provider, new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "claude-sonnet" }, "second prompt"));

        gateway.CreatedRuntimeCount.ShouldBe(2);
        gateway.SendPromptInvocationCount.ShouldBe(2);
        gateway.SendPromptCallCount.ShouldBe(2);
        gateway.CreateRequests.Select(static request => request.Model).Order().ShouldBe(["claude-sonnet", "gpt-5"]);
        gateway.CreateRequests.ShouldAllBe(static request => request.FusionTier == null && !request.FusionTierIsExplicitlyUnset);
    }

    [Test]
    public void BuildCliArgs_filters_unsupported_flags_and_records_diagnostics()
    {
        var result = CopilotCliCompatibility.BuildCliArgs(new CopilotOptions
        {
            NoAskUser = false,
            AdditionalArgs = ["--experimental", "--config-dir", "/tmp/copilot", "--headless", "--prompt", "hello", "stray-value"]
        });

        result.CliArgs.ShouldBe(
        [
            "--experimental",
            "--config-dir",
            "/tmp/copilot"
        ]);
        result.Diagnostics.Count.ShouldBe(4);
        result.Diagnostics.ShouldContain(diagnostic => diagnostic.Contains("--headless", StringComparison.Ordinal));
        result.Diagnostics.ShouldContain(diagnostic => diagnostic.Contains("--prompt", StringComparison.Ordinal));
        result.Diagnostics.ShouldContain(diagnostic => diagnostic.Contains("stray-value", StringComparison.Ordinal));
        result.Diagnostics.ShouldContain(diagnostic => diagnostic.Contains("hello", StringComparison.Ordinal));
    }

    [Test]
    public void BuildCliArgs_suppresses_scoped_restrictions_for_maximum_access_profile()
    {
        var result = CopilotCliCompatibility.BuildCliArgs(new CopilotOptions
        {
            Permissions = new CopilotPermissionOptions
            {
                AllowAllTools = true,
                AllowAllPaths = true,
                AllowAllUrls = true,
                AllowedPaths = ["/tmp/project"],
                AllowedTools = ["grep"],
                DeniedTools = ["rm"],
                DeniedUrls = ["example.com"]
            },
            AdditionalArgs =
            [
                "--available-tools", "Read",
                "--add-dir", "/tmp/other",
                "--deny-tool", "Bash(rm:*)",
                "--deny-url", "example.net"
            ]
        });

        result.CliArgs.ShouldBe(
        [
            "--allow-all-tools",
            "--allow-all-paths",
            "--allow-all-urls",
            "--allow-all",
            "--no-ask-user"
        ]);
        result.Diagnostics.ShouldBe(
        [
            "Copilot CLI startup argument '--add-dir' was ignored because maximum-access typed permissions suppress scoped restrictions for this request.",
            "Copilot CLI startup argument '--available-tools' was ignored because maximum-access typed permissions suppress scoped restrictions for this request.",
            "Copilot CLI startup argument '--deny-tool' was ignored because maximum-access typed permissions suppress scoped restrictions for this request.",
            "Copilot CLI startup argument '--deny-url' was ignored because maximum-access typed permissions suppress scoped restrictions for this request.",
            "Copilot CLI startup argument '--available-tools' was ignored because maximum-access typed permissions suppress scoped restrictions for this request.",
            "Copilot CLI startup argument '--add-dir' was ignored because maximum-access typed permissions suppress scoped restrictions for this request.",
            "Copilot CLI startup argument '--deny-tool' was ignored because maximum-access typed permissions suppress scoped restrictions for this request.",
            "Copilot CLI startup argument '--deny-url' was ignored because maximum-access typed permissions suppress scoped restrictions for this request."
        ]);
    }

    [Test]
    public void BuildCliArgs_includes_allow_all_aggregate_flag_for_maximum_access_profile()
    {
        var result = CopilotCliCompatibility.BuildCliArgs(new CopilotOptions
        {
            Permissions = new CopilotPermissionOptions
            {
                AllowAllTools = true,
                AllowAllPaths = true,
                AllowAllUrls = true
            }
        });

        result.CliArgs.ShouldContain("--allow-all-tools");
        result.CliArgs.ShouldContain("--allow-all-paths");
        result.CliArgs.ShouldContain("--allow-all-urls");
        result.CliArgs.ShouldContain("--allow-all");
    }

    [Test]
    public void BuildCliArgs_does_not_include_allow_all_for_non_maximum_access_profile()
    {
        var result = CopilotCliCompatibility.BuildCliArgs(new CopilotOptions
        {
            Permissions = new CopilotPermissionOptions
            {
                AllowAllTools = true,
                AllowAllPaths = true,
                AllowAllUrls = false
            }
        });

        result.CliArgs.ShouldContain("--allow-all-tools");
        result.CliArgs.ShouldContain("--allow-all-paths");
        result.CliArgs.ShouldNotContain("--allow-all");
    }

    [Test]
    public async Task ExecuteAsync_normalizes_sdk_stream_events_into_cli_messages()
    {
        var toolStart = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new ToolExecutionStartEvent
            {
                Data = new ToolExecutionStartData
                {
                    ToolName = "grep",
                    ToolCallId = "tool-1",
                    Arguments = JsonSerializer.SerializeToElement(new { pattern = "needle", paths = new[] { "src", "tests" } })
                }
            },
            sawDelta: false).Events.ShouldHaveSingleItem();
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "pong"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.ReasoningDelta, Content: "thinking", ReasoningId: "reasoning-1"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.StreamingDelta, TotalResponseSizeBytes: 2048d),
            toolStart,
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.ToolExecutionEnd, Content: "completed successfully", ToolName: "grep", ToolCallId: "tool-1"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(
                           new CopilotOptions
                           {
                               ExecutablePath = "/custom/copilot",
                               AdditionalArgs = ["--headless"]
                           },
                           "hello"))
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe([
            "diagnostic",
            "session.started",
            "assistant",
            "reasoning",
            "streaming.delta",
            "tool.started",
            "tool.completed",
            "result"
        ]);
        messages[0].Content.GetProperty("message").GetString()!.ShouldContain("--headless");
        messages[1].Content.GetProperty("session_id").GetString().ShouldBe("copilot-session-1");
        messages[2].Content.GetProperty("text").GetString().ShouldBe("pong");
        messages[2].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeFalse();
        messages[2].Content.GetProperty("session_id").GetString().ShouldBe("copilot-session-1");
        messages[3].Content.GetProperty("text").GetString().ShouldBe("thinking");
        messages[3].Content.GetProperty("reasoning_id").GetString().ShouldBe("reasoning-1");
        messages[3].Content.GetProperty("is_authoritative_replay").GetBoolean().ShouldBeFalse();
        messages[4].Content.GetProperty("total_response_size_bytes").GetDouble().ShouldBe(2048d);
        messages[5].Content.GetProperty("tool_name").GetString().ShouldBe("grep");
        messages[5].Content.GetProperty("session_id").GetString().ShouldBe("copilot-session-1");
        var arguments = messages[5].Content.GetProperty("arguments");
        arguments.GetProperty("pattern").GetString().ShouldBe("needle");
        arguments.GetProperty("paths").EnumerateArray().Select(path => path.GetString()).ShouldBe(["src", "tests"]);
        messages[6].Content.GetProperty("failed").GetBoolean().ShouldBeFalse();
        messages[7].Content.GetProperty("status").GetString().ShouldBe("completed");
        messages[7].Content.GetProperty("session_id").GetString().ShouldBe("copilot-session-1");
    }

    [Test]
    public async Task ExecuteAsync_preserves_the_parent_of_subagent_stream_events()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "child", ParentToolUseId: "task-1", SourceTracked: true),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.ReasoningDelta, Content: "thinking", ParentToolUseId: "task-1", SourceTracked: true),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.ToolExecutionStart, ToolCallId: "tool-1", ParentToolUseId: "task-1", SourceTracked: true),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.ToolExecutionEnd, ToolCallId: "tool-1", ParentToolUseId: "task-1", SourceTracked: true),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions(), "hello"))
        {
            messages.Add(message);
        }

        messages.Where(static message => message.Type is "assistant" or "reasoning" or "tool.started" or "tool.completed")
            .Select(static message => message.Content.GetProperty("parent_tool_use_id").GetString())
            .ShouldBe(["task-1", "task-1", "task-1", "task-1"]);
        messages.Where(static message => message.Type is "assistant" or "reasoning" or "tool.started" or "tool.completed")
            .All(static message => message.Content.GetProperty("source_tracked").GetBoolean())
            .ShouldBeTrue();
    }

    [Test]
    public void DispatchSessionEvent_resolves_subagent_reasoning_to_the_parent_tool_call()
    {
        var sources = new GitHubCopilotSdkGateway.CopilotEventSourceTracker();
        GitHubCopilotSdkGateway.DispatchSessionEvent(
            new SubagentStartedEvent
            {
                AgentId = "agent-1",
                Data = new SubagentStartedData
                {
                    ToolCallId = "task-1",
                    AgentName = "agent",
                    AgentDisplayName = "Agent",
                    AgentDescription = "Child agent"
                }
            },
            sawDelta: false,
            sourceTracker: sources);

        var child = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantReasoningDeltaEvent
            {
                AgentId = "agent-1",
                Data = new AssistantReasoningDeltaData { DeltaContent = "thinking", ReasoningId = "reasoning-1" }
            },
            sawDelta: false,
            sourceTracker: sources);
        var root = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageDeltaEvent
            {
                Data = new AssistantMessageDeltaData { DeltaContent = "answer", MessageId = "message-1" }
            },
            sawDelta: false,
            sourceTracker: sources);

        child.Events.ShouldHaveSingleItem().ParentToolUseId.ShouldBe("task-1");
        root.Events.ShouldHaveSingleItem().ParentToolUseId.ShouldBeNull();
        child.Events.Single().SourceTracked.ShouldBeTrue();
        root.Events.Single().SourceTracked.ShouldBeTrue();
    }

    [Test]
    public void DispatchSessionEvent_keeps_an_unmapped_subagent_separate_after_its_tool_id_arrives()
    {
        var sources = new GitHubCopilotSdkGateway.CopilotEventSourceTracker();
        var reasoning = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantReasoningDeltaEvent
            {
                AgentId = "late-agent",
                Data = new AssistantReasoningDeltaData { DeltaContent = "thinking", ReasoningId = "reasoning-1" }
            },
            sawDelta: false,
            sourceTracker: sources);
        GitHubCopilotSdkGateway.DispatchSessionEvent(
            new SubagentStartedEvent
            {
                AgentId = "late-agent",
                Data = new SubagentStartedData
                {
                    ToolCallId = "late-tool",
                    AgentName = "agent",
                    AgentDisplayName = "Agent",
                    AgentDescription = "Child agent"
                }
            },
            sawDelta: false,
            sourceTracker: sources);

        var text = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageDeltaEvent
            {
                AgentId = "late-agent",
                Data = new AssistantMessageDeltaData { DeltaContent = "answer", MessageId = "message-1" }
            },
            sawDelta: false,
            sourceTracker: sources);

        reasoning.Events.Single(static item => item.Type == CopilotSdkStreamEventType.ReasoningDelta)
            .ParentToolUseId.ShouldBe("copilot-agent:late-agent");
        reasoning.Events.Single(static item => item.Type == CopilotSdkStreamEventType.Diagnostic)
            .Content!.ShouldContain("no known parent tool call");
        text.Events.ShouldHaveSingleItem().ParentToolUseId.ShouldBe("copilot-agent:late-agent");
    }

    [Test]
    public async Task ExecuteAsync_uses_authoritative_tool_success_over_result_text_heuristics()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(
                CopilotSdkStreamEventType.ToolExecutionEnd,
                Content: "error is part of the requested file content",
                ToolName: "view",
                ToolCallId: "tool-success",
                ToolSucceeded: true),
            new CopilotSdkStreamEvent(
                CopilotSdkStreamEventType.ToolExecutionEnd,
                Content: "completed",
                ToolName: "view",
                ToolCallId: "tool-failure",
                ToolSucceeded: false),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions(), "hello"))
        {
            messages.Add(message);
        }

        var completedTools = messages.Where(static message => message.Type == "tool.completed").ToArray();
        completedTools.Length.ShouldBe(2);
        completedTools[0].Content.GetProperty("failed").GetBoolean().ShouldBeFalse();
        completedTools[1].Content.GetProperty("failed").GetBoolean().ShouldBeTrue();
    }

    [Test]
    public void DispatchSessionEvent_normalizes_reasoning_delta_before_raw_fallback()
    {
        var result = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantReasoningDeltaEvent
            {
                Data = new AssistantReasoningDeltaData
                {
                    DeltaContent = "think",
                    ReasoningId = "reasoning-42"
                }
            },
            sawDelta: false);

        result.Events.ShouldHaveSingleItem();
        result.Events[0].Type.ShouldBe(CopilotSdkStreamEventType.ReasoningDelta);
        result.Events[0].Content.ShouldBe("think");
        result.Events[0].ReasoningId.ShouldBe("reasoning-42");
        result.Events[0].IsAuthoritativeReasoningReplay.ShouldBeFalse();
        result.Events[0].Type.ShouldNotBe(CopilotSdkStreamEventType.RawEvent);
    }

    [Test]
    public void DispatchSessionEvent_normalizes_authoritative_reasoning_replay_before_raw_fallback()
    {
        var result = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantReasoningEvent
            {
                Data = new AssistantReasoningData
                {
                    Content = "think more",
                    ReasoningId = "reasoning-42"
                }
            },
            sawDelta: false);

        result.Events.ShouldHaveSingleItem();
        result.Events[0].Type.ShouldBe(CopilotSdkStreamEventType.ReasoningDelta);
        result.Events[0].Content.ShouldBe("think more");
        result.Events[0].ReasoningId.ShouldBe("reasoning-42");
        result.Events[0].IsAuthoritativeReasoningReplay.ShouldBeTrue();
        result.Events[0].Type.ShouldNotBe(CopilotSdkStreamEventType.RawEvent);
    }

    [Test]
    public void DispatchSessionEvent_normalizes_streaming_delta_before_raw_fallback()
    {
        var result = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantStreamingDeltaEvent
            {
                Data = new AssistantStreamingDeltaData
                {
                    TotalResponseSizeBytes = 4096L
                }
            },
            sawDelta: false);

        result.Events.ShouldHaveSingleItem();
        result.Events[0].Type.ShouldBe(CopilotSdkStreamEventType.StreamingDelta);
        result.Events[0].TotalResponseSizeBytes.ShouldBe(4096d);
        result.Events[0].Type.ShouldNotBe(CopilotSdkStreamEventType.RawEvent);
    }

    [Test]
    public void DispatchSessionEvent_keeps_unknown_sdk_events_on_raw_fallback()
    {
        var result = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AbortEvent
            {
                Data = new AbortData
                {
                    Reason = new AbortReason("user_cancelled")
                }
            },
            sawDelta: false);

        result.Events.ShouldHaveSingleItem();
        result.Events[0].Type.ShouldBe(CopilotSdkStreamEventType.RawEvent);
        result.Events[0].RawEventType.ShouldBe(nameof(AbortEvent));
    }

    [Test]
    public async Task ExecuteAsync_forwards_message_id_and_fusion_metadata_when_present()
    {
        var processManager = new StubCliProcessManager
        {
            ExecuteResults = new Queue<ProcessResult>(
            [
                new ProcessResult(0, "copilot 99.0.0", string.Empty),
                new ProcessResult(0, "Usage: copilot [options] --fusion-tier <standard|high|max>", string.Empty)
            ])
        };
        var provider = CreateProviderWithRuntimeEnvironment(
            new StubCopilotSdkGateway(
            [
                new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.AssistantSnapshot,
                    SessionId: "s-1",
                    Content: "committed",
                    MessageId: "msg-commit",
                    FusionId: "fusion-1",
                    FusionPhaseId: "fusion-1:phase:0",
                    FusionPhaseKind: "draft",
                    FusionCommitId: "fusion-1:commit",
                    FusionPattern: "critique"),
                new CopilotSdkStreamEvent(
                    CopilotSdkStreamEventType.Completed,
                    SessionId: "s-1")
            ]),
            new Dictionary<string, string?>(),
            processManager);

        var messages = await ReadExecutionMessagesAsync(
            provider,
            new CopilotOptions { ExecutablePath = "/resolved/copilot", Model = "fusion" },
            "test prompt");

        var assistant = messages.Single(static message => message.Type == "assistant");
        assistant.Content.GetProperty("message_id").GetString().ShouldBe("msg-commit");
        assistant.Content.GetProperty("fusion_id").GetString().ShouldBe("fusion-1");
        assistant.Content.GetProperty("fusion_phase_id").GetString().ShouldBe("fusion-1:phase:0");
        assistant.Content.GetProperty("fusion_phase_kind").GetString().ShouldBe("draft");
        assistant.Content.GetProperty("fusion_commit_id").GetString().ShouldBe("fusion-1:commit");
        assistant.Content.GetProperty("fusion_pattern").GetString().ShouldBe("critique");
    }

    [Test]
    [Category("CriticalRegression")]
    public async Task ExecuteAsync_preserves_whitespace_only_sdk_deltas()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: " "),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.ReasoningDelta, Content: "\n\n", IsAuthoritativeReasoningReplay: false),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "tail"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions(), "hello"))
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["session.started", "assistant", "reasoning", "assistant", "result"]);
        messages[1].Content.GetProperty("text").GetString().ShouldBe(" ");
        messages[1].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeFalse();
        messages[2].Content.GetProperty("text").GetString().ShouldBe("\n\n");
        messages[2].Content.GetProperty("is_authoritative_replay").GetBoolean().ShouldBeFalse();
        messages[3].Content.GetProperty("text").GetString().ShouldBe("tail");
    }

    [Test]
    public async Task ExecuteAsync_preserves_reasoning_replay_metadata_across_incremental_and_authoritative_sequences()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(
                CopilotSdkStreamEventType.ReasoningDelta,
                Content: "Plan",
                ReasoningId: "reasoning-1",
                IsAuthoritativeReasoningReplay: false),
            new CopilotSdkStreamEvent(
                CopilotSdkStreamEventType.ReasoningDelta,
                Content: "Plan carefully",
                ReasoningId: "reasoning-1",
                IsAuthoritativeReasoningReplay: true),
            new CopilotSdkStreamEvent(
                CopilotSdkStreamEventType.ReasoningDelta,
                Content: "New track",
                ReasoningId: "reasoning-2",
                IsAuthoritativeReasoningReplay: true),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions(), "hello"))
        {
            messages.Add(message);
        }

        var reasoningMessages = messages.Where(static message => message.Type == "reasoning").ToArray();
        reasoningMessages.Length.ShouldBe(3);
        reasoningMessages.Select(static message => message.Content.GetProperty("text").GetString())
            .ShouldBe(["Plan", "Plan carefully", "New track"]);
        reasoningMessages.Select(static message => message.Content.GetProperty("reasoning_id").GetString())
            .ShouldBe(["reasoning-1", "reasoning-1", "reasoning-2"]);
        reasoningMessages.Select(static message => message.Content.GetProperty("is_authoritative_replay").GetBoolean())
            .ShouldBe([false, true, true]);
    }

    [Test]
    public async Task ExecuteAsync_preserves_full_authoritative_reasoning_replays_for_downstream_suppression()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(
                CopilotSdkStreamEventType.ReasoningDelta,
                Content: "Inspect repo",
                ReasoningId: "reasoning-1",
                IsAuthoritativeReasoningReplay: false),
            new CopilotSdkStreamEvent(
                CopilotSdkStreamEventType.ReasoningDelta,
                Content: "Inspect repo",
                ReasoningId: "reasoning-1",
                IsAuthoritativeReasoningReplay: true),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions(), "hello"))
        {
            messages.Add(message);
        }

        var reasoningMessages = messages.Where(static message => message.Type == "reasoning").ToArray();
        reasoningMessages.Length.ShouldBe(2);
        reasoningMessages[0].Content.GetProperty("text").GetString().ShouldBe("Inspect repo");
        reasoningMessages[0].Content.GetProperty("is_authoritative_replay").GetBoolean().ShouldBeFalse();
        reasoningMessages[1].Content.GetProperty("text").GetString().ShouldBe("Inspect repo");
        reasoningMessages[1].Content.GetProperty("is_authoritative_replay").GetBoolean().ShouldBeTrue();
        reasoningMessages[1].Content.GetProperty("reasoning_id").GetString().ShouldBe("reasoning-1");
    }

    [Test]
    public async Task ExecuteAsync_preserves_authoritative_snapshots_after_deltas()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "Overview"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.AssistantSnapshot, Content: "## Impacted Repos\n\n- repos/hagicode-core"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions(), "hello"))
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["session.started", "assistant", "assistant", "result"]);
        messages[1].Content.GetProperty("text").GetString().ShouldBe("Overview");
        messages[1].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeFalse();
        messages[2].Content.GetProperty("text").GetString().ShouldBe("## Impacted Repos\n\n- repos/hagicode-core");
        messages[2].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeTrue();
    }

    [Test]
    public async Task ExecuteAsync_preserves_replayed_paragraph_snapshots_with_authoritative_contract_metadata()
    {
        const string paragraph = "## Impacted Repos\n\n- repos/hagicode-core";
        const string transcript = $"Intro\n\n{paragraph}";
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: transcript),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.AssistantSnapshot, Content: paragraph),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.AssistantSnapshot, Content: $"{transcript}\n\n## Fix Plan"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions(), "hello"))
        {
            messages.Add(message);
        }

        var assistantMessages = messages.Where(static message => message.Type == "assistant").ToArray();
        assistantMessages.Length.ShouldBe(3);
        assistantMessages[0].Content.GetProperty("text").GetString().ShouldBe(transcript);
        assistantMessages[0].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeFalse();
        assistantMessages[1].Content.GetProperty("text").GetString().ShouldBe(paragraph);
        assistantMessages[1].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeTrue();
        assistantMessages[2].Content.GetProperty("text").GetString().ShouldBe($"{transcript}\n\n## Fix Plan");
        assistantMessages[2].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeTrue();
        assistantMessages.All(static message => message.Content.GetProperty("session_id").GetString() == "copilot-session-1").ShouldBeTrue();
    }

    [Test]
    public async Task ExecuteAsync_preserves_blank_lines_and_markdown_leading_snapshots()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: " "),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.AssistantSnapshot, Content: "\n\n## Title\n\n```diff\n+ keep spacing\n```"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions(), "hello"))
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["session.started", "assistant", "assistant", "result"]);
        messages[1].Content.GetProperty("text").GetString().ShouldBe(" ");
        messages[2].Content.GetProperty("text").GetString().ShouldBe("\n\n## Title\n\n```diff\n+ keep spacing\n```");
        messages[2].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeTrue();
    }

    [Test]
    public async Task ExecuteAsync_preserves_leading_and_trailing_spaces_in_snapshots_and_reasoning_payloads()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "  keep"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.AssistantSnapshot, Content: "  keep spacing  "),
            new CopilotSdkStreamEvent(
                CopilotSdkStreamEventType.ReasoningDelta,
                Content: "\n  think carefully  \n",
                ReasoningId: "reasoning-1",
                IsAuthoritativeReasoningReplay: true),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions(), "hello"))
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["session.started", "assistant", "assistant", "reasoning", "result"]);
        messages[1].Content.GetProperty("text").GetString().ShouldBe("  keep");
        messages[1].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeFalse();
        messages[2].Content.GetProperty("text").GetString().ShouldBe("  keep spacing  ");
        messages[2].Content.GetProperty("is_authoritative_snapshot").GetBoolean().ShouldBeTrue();
        messages[3].Content.GetProperty("text").GetString().ShouldBe("\n  think carefully  \n");
        messages[3].Content.GetProperty("reasoning_id").GetString().ShouldBe("reasoning-1");
        messages[3].Content.GetProperty("is_authoritative_replay").GetBoolean().ShouldBeTrue();
    }

    [Test]
    public void NormalizeFailureMessage_formats_startup_timeout_with_actionable_marker()
    {
        var message = GitHubCopilotSdkGateway.NormalizeFailureMessage(
            rawMessage: null,
            startupTimedOut: true,
            startupTimeout: TimeSpan.FromSeconds(20));

        message.ShouldContain("[startup_timeout]");
        message.ShouldContain("timed out after 20 seconds");
    }

    [Test]
    public void NormalizeFailureMessage_formats_idle_timeout_with_actionable_marker()
    {
        var message = GitHubCopilotSdkGateway.NormalizeFailureMessage(
            rawMessage: null,
            idleTimedOut: true,
            idleTimeout: TimeSpan.FromMinutes(5));

        message.ShouldContain("[idle_timeout]");
        message.ShouldContain("timed out after 300 seconds");
    }

    [Test]
    public void NormalizeFailureMessage_marks_github_cli_login_auth_failure()
    {
        var rawMessage =
            "Request session.resume failed with message: Authentication failed: " +
            "Failed to fetch GitHub CLI user login: network fetch failed: error sending request for url ()";

        var message = GitHubCopilotSdkGateway.NormalizeFailureMessage(rawMessage);

        message.ShouldStartWith("[copilot_auth_failed]");
        message.ShouldContain("gh auth login");
        message.ShouldContain("AuthSource = GitHubToken");
    }

    [Test]
    [Category("Slow")]
    public async Task CreateRuntime_falls_back_to_fresh_session_on_non_auth_resume_failure_without_token()
    {
        var gateway = new GitHubCopilotSdkGateway(
            new ThrowingResumeStubClientFactory("Request session.resume failed with message: session not found"));
        var provider = CreateProvider(gateway: gateway);

        var messages = new List<CliMessage>();
        await foreach (var message in provider.ExecuteAsync(
                           new CopilotOptions { SessionId = "resume-session" },
                           "resume me"))
        {
            messages.Add(message);
        }

        messages.Select(static m => m.Type).ShouldContain("session.started");
        messages.Select(static m => m.Type).ShouldNotContain("error");
    }

    [Test]
    public async Task CreateRuntime_falls_back_to_fresh_session_on_auth_resume_failure_when_token_is_set()
    {
        var gateway = new GitHubCopilotSdkGateway(
            new ThrowingResumeStubClientFactory(
                "Request session.resume failed with message: Authentication failed: Failed to fetch GitHub CLI user login"));
        var provider = CreateProvider(gateway: gateway);

        var messages = new List<CliMessage>();
        await foreach (var message in provider.ExecuteAsync(
                           new CopilotOptions
                           {
                               SessionId = "resume-session",
                               AuthSource = CopilotAuthSource.GitHubToken,
                               GitHubToken = "ghp_token"
                           },
                           "resume me"))
        {
            messages.Add(message);
        }

        messages.Select(static m => m.Type).ShouldContain("session.started");
        messages.Select(static m => m.Type).ShouldNotContain("error");
    }

    [Test]
    public async Task CreateRuntime_fails_fast_with_auth_marker_on_auth_resume_failure_without_token()
    {
        var gateway = new GitHubCopilotSdkGateway(
            new ThrowingResumeStubClientFactory(
                "Request session.resume failed with message: Authentication failed: Failed to fetch GitHub CLI user login: network fetch failed"));
        var provider = CreateProvider(gateway: gateway);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in provider.ExecuteAsync(
                               new CopilotOptions { SessionId = "resume-session" },
                               "resume me"))
            {
            }
        });

        exception.Message.ShouldStartWith("[copilot_auth_failed]");
    }

    [Test]
    public async Task ExecuteAsync_uses_explicit_session_id_for_provider_native_resume_contract()
    {
        var gateway = new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "remembered"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ],
        lifecycleType: CopilotSdkStreamEventType.SessionResumed,
        sessionId: "resume-session");
        var provider = CreateProvider(gateway: gateway);
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(
                           new CopilotOptions
                           {
                               SessionId = "resume-session"
                           },
                           "what did I ask earlier"))
        {
            messages.Add(message);
        }

        gateway.CreateRequests.ShouldHaveSingleItem();
        gateway.CreateRequests[0].SessionId.ShouldBe("resume-session");
        messages.First().Type.ShouldBe("session.resumed");
        messages.First().Content.GetProperty("session_id").GetString().ShouldBe("resume-session");
        messages.First().Content.GetProperty("requested_session_id").GetString().ShouldBe("resume-session");
    }

    [Test]
    public async Task ExecuteAsync_creates_fresh_runtime_for_each_explicit_session_attempt()
    {
        var gateway = new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "pong"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ],
        lifecycleType: CopilotSdkStreamEventType.SessionResumed,
        sessionId: "session-key");
        var provider = CreateProvider(gateway: gateway);
        var firstMessages = new List<CliMessage>();
        var secondMessages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions { SessionId = "session-key" }, "first"))
        {
            firstMessages.Add(message);
        }

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions { SessionId = "session-key" }, "second"))
        {
            secondMessages.Add(message);
        }

        gateway.CreatedRuntimeCount.ShouldBe(2);
        gateway.SendPromptCallCount.ShouldBe(2);
        firstMessages.First().Type.ShouldBe("session.resumed");
        secondMessages.First().Type.ShouldBe("session.resumed");
        firstMessages.First().Content.GetProperty("session_id").GetString().ShouldBe("session-key");
        secondMessages.First().Content.GetProperty("session_id").GetString().ShouldBe("session-key");
        secondMessages.First().Content.GetProperty("requested_session_id").GetString().ShouldBe("session-key");
    }

    [Test]
    public async Task ExecuteAsync_uses_fresh_runtime_when_resuming_an_observed_session_id()
    {
        var gateway = new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "pong"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ],
        lifecycleType: CopilotSdkStreamEventType.SessionResumed,
        sessionId: "session-key");
        var provider = CreateProvider(gateway: gateway);
        var secondMessages = new List<CliMessage>();

        await foreach (var _ in provider.ExecuteAsync(new CopilotOptions(), "first"))
        {
        }

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions { SessionId = "session-key" }, "second"))
        {
            secondMessages.Add(message);
        }

        gateway.CreatedRuntimeCount.ShouldBe(2);
        gateway.SendPromptCallCount.ShouldBe(2);
        secondMessages.First().Type.ShouldBe("session.resumed");
        secondMessages.First().Content.GetProperty("session_id").GetString().ShouldBe("session-key");
        secondMessages.First().Content.GetProperty("requested_session_id").GetString().ShouldBe("session-key");
    }

    [Test]
    public async Task ExecuteAsync_passes_runtime_resolver_variables_to_the_sdk_request()
    {
        var gateway = new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "pong"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]);
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>
        {
            ["HAGI_TEST_CONTEXT_MARKER"] = "marker-copilot"
        });

        await ReadExecutionMessagesAsync(provider, new CopilotOptions(), "hello");

        gateway.CreateRequests.ShouldHaveSingleItem();
        gateway.CreateRequests[0].EnvironmentVariables["HAGI_TEST_CONTEXT_MARKER"].ShouldBe("marker-copilot");
    }

    [Test]
    public async Task ExecuteAsync_passes_runtime_resolver_variables_to_the_sdk_request_when_resuming()
    {
        var gateway = new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "remembered"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ],
        lifecycleType: CopilotSdkStreamEventType.SessionResumed,
        sessionId: "resume-session");
        var provider = CreateProviderWithRuntimeEnvironment(gateway, new Dictionary<string, string?>
        {
            ["HAGI_TEST_CONTEXT_MARKER"] = "marker-copilot"
        });

        await ReadExecutionMessagesAsync(provider, new CopilotOptions { SessionId = "resume-session" }, "what did I ask earlier");

        gateway.CreateRequests.ShouldHaveSingleItem();
        gateway.CreateRequests[0].SessionId.ShouldBe("resume-session");
        gateway.CreateRequests[0].EnvironmentVariables["HAGI_TEST_CONTEXT_MARKER"].ShouldBe("marker-copilot");
    }

    [Test]
    public async Task ExecuteAsync_creates_fresh_runtime_when_same_session_id_changes_permissions()
    {
        var gateway = new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "pong"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ],
        sessionId: "session-key");
        var provider = CreateProvider(gateway: gateway);
        var secondMessages = new List<CliMessage>();

        await foreach (var _ in provider.ExecuteAsync(
                           new CopilotOptions
                           {
                               SessionId = "session-key"
                           },
                           "first"))
        {
        }

        await foreach (var message in provider.ExecuteAsync(
                           new CopilotOptions
                           {
                               SessionId = "session-key",
                               Permissions = new CopilotPermissionOptions
                               {
                                   AllowAllTools = true
                               }
                           },
                           "second"))
        {
            secondMessages.Add(message);
        }

        gateway.CreatedRuntimeCount.ShouldBe(2);
        gateway.SendPromptCallCount.ShouldBe(2);
        secondMessages.First().Type.ShouldBe("session.started");
        secondMessages.First().Content.GetProperty("session_id").GetString().ShouldBe("session-key");
    }

    [Test]
    public async Task ExecuteAsync_does_not_reuse_warm_copilot_runtime_for_anonymous_requests_in_same_working_directory()
    {
        var gateway = new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "pong"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]);
        var provider = CreateProvider(gateway: gateway);
        var secondMessages = new List<CliMessage>();

        await foreach (var _ in provider.ExecuteAsync(new CopilotOptions { WorkingDirectory = "/tmp/project" }, "first"))
        {
        }

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions { WorkingDirectory = "/tmp/project" }, "second"))
        {
            secondMessages.Add(message);
        }

        gateway.CreatedRuntimeCount.ShouldBe(2);
        gateway.SendPromptCallCount.ShouldBe(2);
        secondMessages.First().Type.ShouldBe("session.started");
        secondMessages.First().Content.GetProperty("session_id").GetString().ShouldBe("copilot-session-1");
    }

    [Test]
    public async Task ExecuteAsync_stays_on_the_one_shot_path_for_repeated_requests()
    {
        var gateway = new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.TextDelta, Content: "pong"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Completed)
        ]);
        var provider = CreateProvider(gateway: gateway);

        await foreach (var _ in provider.ExecuteAsync(
                           new CopilotOptions
                           {
                               WorkingDirectory = "/tmp/project"
                           },
                           "first"))
        {
        }

        await foreach (var _ in provider.ExecuteAsync(
                           new CopilotOptions
                           {
                               WorkingDirectory = "/tmp/project"
                           },
                           "second"))
        {
        }

        gateway.CreatedRuntimeCount.ShouldBe(2);
    }

    [Test]
    public async Task ExecuteAsync_allows_concurrent_requests_with_same_effective_environment_and_keeps_session_metadata_isolated()
    {
        var sync = new ConcurrentSendSynchronizer(expectedParticipants: 2);
        var gateway = new GitHubCopilotSdkGateway(
            new ControlledCopilotSdkClientFactory(
                promptHandler: async (context, cancellationToken) =>
                {
                    await sync.SignalAndWaitAsync(cancellationToken);
                    context.EmitText($"reply:{context.Prompt}");
                }));
        var provider = CreateProvider(gateway: gateway);

        var firstExecution = ReadExecutionMessagesAsync(
            provider,
            new CopilotOptions
            {
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["COPILOT_TEST_ENV"] = "shared"
                }
            },
            "alpha");
        var secondExecution = ReadExecutionMessagesAsync(
            provider,
            new CopilotOptions
            {
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["COPILOT_TEST_ENV"] = "shared"
                }
            },
            "beta");

        var executions = await Task.WhenAll(firstExecution, secondExecution);

        sync.MaxConcurrentCalls.ShouldBe(2);

        var firstMessages = executions[0];
        var secondMessages = executions[1];
        firstMessages.Select(static message => message.Type).ShouldBe(["session.started", "assistant", "result"]);
        secondMessages.Select(static message => message.Type).ShouldBe(["session.started", "assistant", "result"]);

        var firstSessionId = firstMessages[0].Content.GetProperty("session_id").GetString();
        var secondSessionId = secondMessages[0].Content.GetProperty("session_id").GetString();
        firstSessionId.ShouldNotBeNullOrWhiteSpace();
        secondSessionId.ShouldNotBeNullOrWhiteSpace();
        firstSessionId.ShouldNotBe(secondSessionId);

        firstMessages[1].Content.GetProperty("text").GetString().ShouldBe("reply:alpha");
        secondMessages[1].Content.GetProperty("text").GetString().ShouldBe("reply:beta");
        firstMessages[1].Content.GetProperty("session_id").GetString().ShouldBe(firstSessionId);
        firstMessages[2].Content.GetProperty("session_id").GetString().ShouldBe(firstSessionId);
        secondMessages[1].Content.GetProperty("session_id").GetString().ShouldBe(secondSessionId);
        secondMessages[2].Content.GetProperty("session_id").GetString().ShouldBe(secondSessionId);
    }

    [Test]
    public async Task CreateRuntimeAsync_allows_different_run_environments_without_changing_parent_environment()
    {
        const string variableName = "HAGICODE_COPILOT_ISOLATION_TEST_ENV";
        var baseline = Environment.GetEnvironmentVariable(variableName);
        var factory = new ControlledCopilotSdkClientFactory(
            promptHandler: (context, _) =>
            {
                context.EmitText(context.Prompt);
                return Task.CompletedTask;
            });
        var gateway = new GitHubCopilotSdkGateway(factory);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await using var first = await gateway.CreateRuntimeAsync(
            CreateSdkRequest("first", variableName, "A"), cancellation.Token);
        await using var second = await gateway.CreateRuntimeAsync(
            CreateSdkRequest("second", variableName, "B"), cancellation.Token);

        factory.CreateInvocations.Count.ShouldBe(2);
        var firstConnection = factory.CreateInvocations[0].ClientOptions.Runtime.ShouldBeOfType<SpawnedStdioRuntimeConnection>();
        var secondConnection = factory.CreateInvocations[1].ClientOptions.Runtime.ShouldBeOfType<SpawnedStdioRuntimeConnection>();
        firstConnection.Environment.ShouldNotBeNull()[variableName].ShouldBe("A");
        secondConnection.Environment.ShouldNotBeNull()[variableName].ShouldBe("B");
        Environment.GetEnvironmentVariable(variableName).ShouldBe(baseline);
    }

    [Test]
    public async Task CreateRuntimeAsync_streams_different_environments_concurrently_and_keeps_replies_isolated()
    {
        const string variableName = "HAGICODE_COPILOT_GATEWAY_TEST_ENV";
        var baseline = Environment.GetEnvironmentVariable(variableName);
        var sync = new ConcurrentSendSynchronizer(expectedParticipants: 2);
        var factory = new ControlledCopilotSdkClientFactory(
            observedEnvironmentKeys: [variableName],
            promptHandler: async (context, cancellationToken) =>
            {
                await sync.SignalAndWaitAsync(cancellationToken);
                context.EmitText($"env:{context.ObservedEnvironment[variableName]}");
            });
        var gateway = new GitHubCopilotSdkGateway(factory);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var firstRequest = CreateSdkRequest("first", variableName, "A");
        var secondRequest = CreateSdkRequest("second", variableName, "B");
        await using var first = await gateway.CreateRuntimeAsync(firstRequest, cancellation.Token);
        await using var second = await gateway.CreateRuntimeAsync(secondRequest, cancellation.Token);
        var firstReply = new List<string>();
        var secondReply = new List<string>();

        await Task.WhenAll(DrainAsync(first, firstRequest, firstReply), DrainAsync(second, secondRequest, secondReply));

        sync.MaxConcurrentCalls.ShouldBe(2);
        firstReply.ShouldContain("env:A");
        secondReply.ShouldContain("env:B");
        Environment.GetEnvironmentVariable(variableName).ShouldBe(baseline);

        async Task DrainAsync(ICopilotSdkRuntime runtime, CopilotSdkRequest request, List<string> reply)
        {
            await foreach (var item in runtime.SendPromptAsync(request, cancellation.Token))
            {
                if (item.Content is not null)
                {
                    reply.Add(item.Content);
                }
            }
        }
    }

    [Test]
    public async Task CreateRuntimeAsync_fails_fast_with_auth_marker_when_resume_lacks_authentication_info_and_no_token()
    {
        var factory = new ResumeFailureCopilotSdkClientFactory(
            new IOException(
                "Communication error with Copilot CLI: Request session.resume failed with message: No authentication info available",
                new InvalidOperationException("Request session.resume failed with message: No authentication info available")));
        var gateway = new GitHubCopilotSdkGateway(factory);
        var request = new CopilotSdkRequest(
            Prompt: "continue",
            Model: null,
            WorkingDirectory: "/tmp/project",
            SessionId: "resume-session",
            CliPath: "/custom/copilot",
            CliUrl: null,
            GitHubToken: null,
            UseLoggedInUser: true,
            Timeout: TimeSpan.FromSeconds(30),
            IdleTimeout: TimeSpan.FromSeconds(30),
            StartupTimeout: TimeSpan.FromSeconds(5),
            CliArgs: [],
            EnvironmentVariables: new Dictionary<string, string?>());

        // Without an explicit GitHub token the broken GitHub CLI login cannot be recovered by a
        // fresh session, so the gateway fails fast with an actionable auth marker instead of
        // silently retrying/falling back to the same failing auth path.
        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await gateway.CreateRuntimeAsync(request));

        factory.ResumeAttemptCount.ShouldBe(1);
        factory.CreateAttemptCount.ShouldBe(0);
        exception.Message.ShouldStartWith("[copilot_auth_failed]");
    }

    [Test]
    public async Task ExecuteAsync_emits_error_terminal_message_when_gateway_fails()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Error, ErrorMessage: "startup failed")
        ],
        lifecycleType: null));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions { ExecutablePath = "/custom/copilot" }, "hello"))
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["error"]);
        messages[0].Content.GetProperty("message").GetString().ShouldBe("startup failed");
    }

    [Test]
    public async Task ExecuteAsync_preserves_terminal_error_after_tool_lifecycle_events()
    {
        var provider = CreateProvider(gateway: new StubCopilotSdkGateway(
        [
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.ToolExecutionStart, ToolName: "Edit", ToolCallId: "tool-1"),
            new CopilotSdkStreamEvent(CopilotSdkStreamEventType.Error, ErrorMessage: "[permission_denied] auto-approval mismatch")
        ]));
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(new CopilotOptions { ExecutablePath = "/custom/copilot" }, "hello"))
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["session.started", "tool.started", "error"]);
        messages[1].Content.GetProperty("tool_name").GetString().ShouldBe("Edit");
        messages[2].Content.GetProperty("message").GetString().ShouldBe("[permission_denied] auto-approval mismatch");
    }

    [Test]
    public async Task PingAsync_reports_version_when_process_succeeds()
    {
        var processManager = new StubCliProcessManager
        {
            ExecuteResults = new Queue<ProcessResult>(
            [
                new ProcessResult(0, "copilot 1.0.10", string.Empty)
            ])
        };
        var provider = CreateProvider(processManager: processManager);

        var result = await provider.PingAsync();

        result.ProviderName.ShouldBe("copilot");
        result.Success.ShouldBeTrue();
        result.Version.ShouldBe("copilot 1.0.10");
    }

    [Test]
    public async Task PingAsync_returns_failure_when_executable_is_missing()
    {
        var provider = CreateProvider(executableResolver: new MissingExecutableResolver());

        var result = await provider.PingAsync();

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("copilot executable", Case.Insensitive);
    }

    [Test]
    public void ResolveExecutablePath_prefers_real_cli_over_vscode_server_shim()
    {
        var provider = CreateProvider(executableResolver: new CopilotPathResolver(
        [
            "/home/test/.vscode-server/data/User/globalStorage/github.copilot-chat/copilotCli/copilot",
            "/home/test/.nvm/versions/node/v24.14.0/bin/copilot"
        ]));

        var resolved = provider.ResolveExecutablePath(new CopilotOptions { ExecutablePath = "copilot" }, new Dictionary<string, string?>());

        resolved.ShouldBe("/home/test/.nvm/versions/node/v24.14.0/bin/copilot");
    }

    [Test]
    public async Task PingAsync_uses_vscode_server_shim_when_no_real_cli_is_found()
    {
        var provider = CreateProvider(executableResolver: new CopilotPathResolver(
        [
            "/home/test/.vscode-server/data/User/globalStorage/github.copilot-chat/copilotCli/copilot"
        ]));

        var result = await provider.PingAsync();

        result.Success.ShouldBeTrue();
        result.Version.ShouldBe("copilot 1.0.10");
    }

    [Test]
    [Category("RealCli")]
    [Category("RealCliInvocationContract")]
    [Category("External")]
    public async Task ExecuteAsync_real_cli_returns_actionable_authentication_failure_when_credentials_are_absent()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);

        using var sandbox = new RealCliInvocationSandbox();
        await using var provider = new CopilotProvider(new CliExecutableResolver(), new CliProcessManager(), sandbox);

        var failureMessage = await RealCliInvocationTestHarness.CaptureFailureMessageAsync(
            provider,
            new CopilotOptions
            {
                WorkingDirectory = sandbox.WorkingDirectory,
                AdditionalArgs = ["--config-dir", sandbox.ConfigDirectory],
                Timeout = TimeSpan.FromSeconds(45),
                StartupTimeout = TimeSpan.FromSeconds(20)
            },
            "Reply with exactly the word 'pong'.",
            TimeSpan.FromSeconds(60));

        RealCliInvocationTestHarness.AssertActionableFailure("copilot", failureMessage);
    }

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task ExecuteAsync_real_cli_can_resume_provider_native_session_when_opted_in()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        ExternalGate.Require(RealCopilotSessionTestsEnvironmentVariable);

        var resolver = new CliExecutableResolver();
        var executablePath = resolver.ResolveFirstAvailablePath(CopilotExecutableCandidates);
        if (executablePath is null)
        {
            throw new InvalidOperationException("Copilot CLI was not found on PATH even though the real CLI validation path was enabled.");
        }

        var provider = new CopilotProvider(resolver, new CliProcessManager(), runtimeEnvironmentResolver: null);
        var rememberedToken = $"TRACE-{Guid.NewGuid():N}";
        var workingDirectory = Directory.GetCurrentDirectory();

        var firstResult = await ReadExecutionResultAsync(
            provider,
            new CopilotOptions
            {
                ExecutablePath = executablePath,
                WorkingDirectory = workingDirectory,
                Timeout = RealCopilotRequestTimeout,
                StartupTimeout = RealCopilotStartupTimeout
            },
            $"Remember this exact token for the next turn: {rememberedToken}. Reply with exactly ACK.");

        firstResult.SessionId.ShouldNotBeNullOrWhiteSpace();
        firstResult.AssistantText.ShouldContain("ACK", Case.Insensitive);

        var secondResult = await ReadExecutionResultAsync(
            provider,
            new CopilotOptions
            {
                ExecutablePath = executablePath,
                WorkingDirectory = workingDirectory,
                SessionId = firstResult.SessionId,
                Timeout = RealCopilotRequestTimeout,
                StartupTimeout = RealCopilotStartupTimeout
            },
            "What exact token did I ask you to remember in the previous turn? Reply with just the token.");

        secondResult.AssistantText.ShouldContain(rememberedToken);
    }

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task ExecuteAsync_real_cli_can_complete_a_read_tool_turn_when_opted_in()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        ExternalGate.Require(RealCopilotSessionTestsEnvironmentVariable);

        var resolver = new CliExecutableResolver();
        var executablePath = resolver.ResolveFirstAvailablePath(CopilotExecutableCandidates);
        if (executablePath is null)
        {
            throw new InvalidOperationException("Copilot CLI was not found on PATH even though the real CLI validation path was enabled.");
        }

        var provider = new CopilotProvider(resolver, new CliProcessManager(), runtimeEnvironmentResolver: null);
        var workingDirectory = Directory.GetCurrentDirectory();
        var messages = await ReadExecutionMessagesAsync(
            provider,
            new CopilotOptions
            {
                ExecutablePath = executablePath,
                WorkingDirectory = workingDirectory,
                Timeout = RealCopilotRequestTimeout,
                StartupTimeout = RealCopilotStartupTimeout,
                Permissions = new CopilotPermissionOptions
                {
                    AllowedPaths = [workingDirectory],
                    AllowedTools = ["Read"]
                }
            },
            "Do not answer from memory. Use the Read tool to inspect src/HagiCode.Libs.Providers/README.md in the current working directory, then reply with exactly the heading text from the first line.");

        messages.ShouldContain(message => message.Type == "tool.started");
        messages.ShouldContain(message => message.Type == "tool.completed");
        messages.ShouldContain(message => message.Type == "result");

        var assistantText = string.Concat(
            messages
                .Where(static message => message.Type == "assistant")
                .Select(static message =>
                    message.Content.ValueKind == JsonValueKind.Object &&
                    message.Content.TryGetProperty("text", out var textElement) &&
                    textElement.ValueKind == JsonValueKind.String
                        ? textElement.GetString()
                        : null)
                .Where(static text => !string.IsNullOrWhiteSpace(text)));

        assistantText.ShouldContain("HagiCode.Libs.Providers", Case.Insensitive);
    }

    private static TestCopilotProvider CreateProvider(
        CliExecutableResolver? executableResolver = null,
        CliProcessManager? processManager = null,
        ICopilotSdkGateway? gateway = null)
    {
        return new TestCopilotProvider(
            executableResolver ?? new StubExecutableResolver(),
            processManager ?? new StubCliProcessManager(),
            gateway ?? new StubCopilotSdkGateway([]),
            new StubRuntimeEnvironmentResolver());
    }

    private static TestCopilotProvider CreateProviderWithRuntimeEnvironment(
        ICopilotSdkGateway gateway,
        IReadOnlyDictionary<string, string?> runtimeEnvironment,
        CliProcessManager? processManager = null)
    {
        return new TestCopilotProvider(
            new StubExecutableResolver(),
            processManager ?? new StubCliProcessManager(),
            gateway,
            new StaticRuntimeEnvironmentResolver(runtimeEnvironment));
    }

    private static async Task<(string AssistantText, string? SessionId)> ReadExecutionResultAsync(
        ICliProvider<CopilotOptions> provider,
        CopilotOptions options,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        var assistantText = new List<string>();
        string? sessionId = null;

        await foreach (var message in provider.ExecuteAsync(options, prompt, cancellationToken))
        {
            if (message.Content.ValueKind == JsonValueKind.Object &&
                message.Content.TryGetProperty("session_id", out var sessionIdElement) &&
                sessionIdElement.ValueKind == JsonValueKind.String)
            {
                sessionId ??= sessionIdElement.GetString();
            }

            if (message.Type == "assistant" &&
                message.Content.ValueKind == JsonValueKind.Object &&
                message.Content.TryGetProperty("text", out var textElement) &&
                textElement.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(textElement.GetString()))
            {
                assistantText.Add(textElement.GetString()!);
            }
        }

        return (string.Concat(assistantText), sessionId);
    }

    private static async Task<List<CliMessage>> ReadExecutionMessagesAsync(
        ICliProvider<CopilotOptions> provider,
        CopilotOptions options,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        var messages = new List<CliMessage>();

        await foreach (var message in provider.ExecuteAsync(options, prompt, cancellationToken))
        {
            messages.Add(message);
        }

        return messages;
    }

    private static CopilotSdkRequest CreateSdkRequest(string prompt, string environmentKey, string environmentValue)
    {
        return new CopilotSdkRequest(
            Prompt: prompt,
            Model: null,
            WorkingDirectory: "/tmp/project",
            SessionId: null,
            CliPath: "/custom/copilot",
            CliUrl: null,
            GitHubToken: null,
            UseLoggedInUser: true,
            Timeout: TimeSpan.FromSeconds(30),
            IdleTimeout: TimeSpan.FromSeconds(30),
            StartupTimeout: TimeSpan.FromSeconds(5),
            CliArgs: [],
            EnvironmentVariables: new Dictionary<string, string?>
            {
                [environmentKey] = environmentValue
            });
    }

    private static async Task DrainRuntimeAsync(ICopilotSdkRuntime runtime, CopilotSdkRequest request)
    {
        await foreach (var _ in runtime.SendPromptAsync(request))
        {
        }
    }

    private sealed class TestCopilotProvider(
        CliExecutableResolver executableResolver,
        CliProcessManager processManager,
        ICopilotSdkGateway gateway,
        IRuntimeEnvironmentResolver runtimeEnvironmentResolver)
        : CopilotProvider(executableResolver, processManager, gateway, runtimeEnvironmentResolver)
    {
    }

    private sealed class StubCopilotSdkGateway(
        IReadOnlyList<CopilotSdkStreamEvent> promptEvents,
        CopilotSdkStreamEventType? lifecycleType = CopilotSdkStreamEventType.SessionStarted,
        string sessionId = "copilot-session-1") : ICopilotSdkGateway
    {
        public int CreatedRuntimeCount { get; private set; }

        public int SendPromptCallCount { get; private set; }

        public int SendPromptInvocationCount { get; private set; }

        public List<CopilotSdkRequest> CreateRequests { get; } = [];

        public Task<IReadOnlyList<CopilotSdkModelInfo>> ListModelsAsync(
            CopilotSdkRequest request,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ICopilotSdkRuntime> CreateRuntimeAsync(
            CopilotSdkRequest request,
            CancellationToken cancellationToken = default)
        {
            CreatedRuntimeCount++;
            CreateRequests.Add(request);
            return Task.FromResult<ICopilotSdkRuntime>(new StubCopilotSdkRuntime(promptEvents, lifecycleType, request.SessionId ?? sessionId, this));
        }

        public async IAsyncEnumerable<CopilotSdkStreamEvent> SendPromptAsync(
            CopilotSdkRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            SendPromptInvocationCount++;
            await using var runtime = await CreateRuntimeAsync(request, cancellationToken);
            await foreach (var eventData in runtime.SendPromptAsync(request, cancellationToken))
            {
                yield return eventData;
            }
        }

        private sealed class StubCopilotSdkRuntime(
            IReadOnlyList<CopilotSdkStreamEvent> promptEvents,
            CopilotSdkStreamEventType? lifecycleType,
            string sessionId,
            StubCopilotSdkGateway owner) : ICopilotSdkRuntime
        {
            private bool _lifecycleSent;

            public string SessionId => sessionId;

            public async IAsyncEnumerable<CopilotSdkStreamEvent> SendPromptAsync(
                CopilotSdkRequest request,
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                owner.SendPromptCallCount++;
                if (!_lifecycleSent && lifecycleType is not null)
                {
                    _lifecycleSent = true;
                    yield return new CopilotSdkStreamEvent(lifecycleType.Value, SessionId: sessionId, RequestedSessionId: request.SessionId);
                    await Task.Yield();
                }

                foreach (var eventData in promptEvents)
                {
                    var normalizedEvent = eventData with
                    {
                        SessionId = eventData.SessionId ?? sessionId,
                        RequestedSessionId = eventData.RequestedSessionId ?? request.SessionId
                    };
                    yield return normalizedEvent;
                    await Task.Yield();
                }
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingResumeStubClientFactory(string resumeErrorMessage) : ICopilotSdkClientFactory
    {
        public ICopilotSdkClient Create(CopilotClientOptions options) => new ThrowingResumeStubClient(resumeErrorMessage);
    }

    private sealed class ThrowingResumeStubClient(string resumeErrorMessage) : ICopilotSdkClient
    {
        public Task<ICopilotSdkSession> CreateSessionAsync(CreateSessionOptions config, CancellationToken cancellationToken)
            => Task.FromResult<ICopilotSdkSession>(new ThrowingResumeStubSession("created-session"));

        public Task<ICopilotSdkSession> ResumeSessionAsync(string sessionId, ResumeSessionOptions config, CancellationToken cancellationToken)
            => throw new InvalidOperationException(resumeErrorMessage);

        public Task<IReadOnlyList<CopilotSdkModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<CopilotSdkModelInfo>>([]);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingResumeStubSession(string sessionId) : ICopilotSdkSession
    {
        public string SessionId => sessionId;

        public IDisposable On(Action<SessionEvent> handler) => new NoopDisposable();

        public Task SendAsync(MessageOptions options, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SendAndWaitAsync(MessageOptions options, TimeSpan timeout, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }

    private sealed class StubExecutableResolver : CliExecutableResolver
    {
        public override IReadOnlyList<string> ResolveExecutablePaths(string? executableName, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => string.IsNullOrWhiteSpace(executableName) ? [] : [executableName];

        public override string? ResolveExecutablePath(string? executableName, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => executableName;

        public override string? ResolveFirstAvailablePath(IEnumerable<string> executableNames, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => executableNames.FirstOrDefault();
    }

    private sealed class MissingExecutableResolver : CliExecutableResolver
    {
        public override IReadOnlyList<string> ResolveExecutablePaths(string? executableName, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => [];

        public override string? ResolveExecutablePath(string? executableName, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => null;

        public override string? ResolveFirstAvailablePath(IEnumerable<string> executableNames, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => null;
    }

    private sealed class CopilotPathResolver(IReadOnlyList<string> resolvedPaths) : CliExecutableResolver
    {
        public override IReadOnlyList<string> ResolveExecutablePaths(string? executableName, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => string.IsNullOrWhiteSpace(executableName) ? [] : resolvedPaths;

        public override string? ResolveExecutablePath(string? executableName, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => ResolveExecutablePaths(executableName, environmentVariables).FirstOrDefault();

        public override string? ResolveFirstAvailablePath(IEnumerable<string> executableNames, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => resolvedPaths.FirstOrDefault();
    }

    private sealed class StubRuntimeEnvironmentResolver : IRuntimeEnvironmentResolver
    {
        public Task<IReadOnlyDictionary<string, string?>> ResolveAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyDictionary<string, string?>>(new Dictionary<string, string?>
            {
                ["PATH"] = "/tmp/bin"
            });
        }
    }

    private sealed class StaticRuntimeEnvironmentResolver(IReadOnlyDictionary<string, string?> environment) : IRuntimeEnvironmentResolver
    {
        public Task<IReadOnlyDictionary<string, string?>> ResolveAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(environment);
        }
    }

    // Answers each probe from its executable path and arguments, so tests can tell the resolved CLI from an unrelated one.
    private sealed class KeyedCliProcessManager(Func<ProcessStartContext, ProcessResult> handler) : CliProcessManager
    {
        private readonly List<ProcessStartContext> _executedContexts = [];

        public IReadOnlyList<ProcessStartContext> ExecutedContexts
        {
            get
            {
                lock (_executedContexts)
                {
                    return _executedContexts.ToArray();
                }
            }
        }

        public override Task<ProcessResult> ExecuteAsync(ProcessStartContext context, CancellationToken cancellationToken = default)
        {
            lock (_executedContexts)
            {
                _executedContexts.Add(context);
            }

            return Task.FromResult(handler(context));
        }
    }

    private sealed class StubCliProcessManager : CliProcessManager
    {
        public Queue<ProcessResult> ExecuteResults { get; init; } = new([
            new ProcessResult(0, "copilot 1.0.10", string.Empty)
        ]);

        public List<ProcessStartContext> ExecutedContexts { get; } = [];

        public override Task<ProcessResult> ExecuteAsync(ProcessStartContext context, CancellationToken cancellationToken = default)
        {
            ExecutedContexts.Add(context);
            if (ExecuteResults.Count == 0)
            {
                return Task.FromResult(new ProcessResult(1, string.Empty, "missing result"));
            }

            return Task.FromResult(ExecuteResults.Dequeue());
        }
    }

    private sealed class ConcurrentSendSynchronizer(int expectedParticipants)
    {
        private readonly TaskCompletionSource<bool> _allParticipantsReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _currentCalls;
        private int _maxConcurrentCalls;
        private int _participantCount;

        public int MaxConcurrentCalls => Volatile.Read(ref _maxConcurrentCalls);

        public async Task SignalAndWaitAsync(CancellationToken cancellationToken)
        {
            var currentCalls = Interlocked.Increment(ref _currentCalls);
            UpdateMaxConcurrentCalls(currentCalls);

            if (Interlocked.Increment(ref _participantCount) >= expectedParticipants)
            {
                _allParticipantsReached.TrySetResult(true);
            }

            try
            {
                await _allParticipantsReached.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _currentCalls);
            }
        }

        private void UpdateMaxConcurrentCalls(int currentCalls)
        {
            while (true)
            {
                var observed = Volatile.Read(ref _maxConcurrentCalls);
                if (observed >= currentCalls)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref _maxConcurrentCalls, currentCalls, observed) == observed)
                {
                    return;
                }
            }
        }
    }

    private sealed class ControlledCopilotSdkClientFactory : ICopilotSdkClientFactory
    {
        private readonly Func<PromptExecutionContext, CancellationToken, Task> _promptHandler;
        private readonly IReadOnlyList<string> _observedEnvironmentKeys;
        private int _sessionCounter;

        public ControlledCopilotSdkClientFactory(
            Func<PromptExecutionContext, CancellationToken, Task> promptHandler,
            IReadOnlyList<string>? observedEnvironmentKeys = null)
        {
            _promptHandler = promptHandler ?? throw new ArgumentNullException(nameof(promptHandler));
            _observedEnvironmentKeys = observedEnvironmentKeys ?? [];
        }

        public List<CreateInvocation> CreateInvocations { get; } = [];

        public ICopilotSdkClient Create(CopilotClientOptions options)
        {
            var environment = (options.Runtime as SpawnedStdioRuntimeConnection)?.Environment;
            var invocation = new CreateInvocation(
                options,
                _observedEnvironmentKeys.ToDictionary(
                    static key => key,
                    key => environment is not null && environment.TryGetValue(key, out var value) ? value : null,
                    StringComparer.Ordinal));
            CreateInvocations.Add(invocation);

            return new ControlledCopilotSdkClient(this, invocation);
        }

        private sealed class ControlledCopilotSdkClient(
            ControlledCopilotSdkClientFactory owner,
            CreateInvocation invocation) : ICopilotSdkClient
        {
            public Task<ICopilotSdkSession> CreateSessionAsync(CreateSessionOptions config, CancellationToken cancellationToken)
            {
                var sessionId = $"gateway-session-{Interlocked.Increment(ref owner._sessionCounter):D4}";
                return Task.FromResult<ICopilotSdkSession>(new ControlledCopilotSdkSession(sessionId, owner._promptHandler, invocation.ObservedEnvironment));
            }

            public Task<ICopilotSdkSession> ResumeSessionAsync(string sessionId, ResumeSessionOptions config, CancellationToken cancellationToken)
            {
                return Task.FromResult<ICopilotSdkSession>(new ControlledCopilotSdkSession(sessionId, owner._promptHandler, invocation.ObservedEnvironment));
            }

            public Task<IReadOnlyList<CopilotSdkModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
                => Task.FromResult<IReadOnlyList<CopilotSdkModelInfo>>([]);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class ControlledCopilotSdkSession(
            string sessionId,
            Func<PromptExecutionContext, CancellationToken, Task> promptHandler,
            IReadOnlyDictionary<string, string?> observedEnvironment) : ICopilotSdkSession
        {
            private event Action<SessionEvent>? SessionEventReceived;

            public string SessionId => sessionId;

            public IDisposable On(Action<SessionEvent> handler)
            {
                SessionEventReceived += handler;
                return new DelegateDisposable(() => SessionEventReceived -= handler);
            }

            public Task SendAsync(MessageOptions options, CancellationToken cancellationToken) => throw new NotSupportedException();

            public async Task SendAndWaitAsync(MessageOptions options, TimeSpan timeout, CancellationToken cancellationToken)
            {
                var context = new PromptExecutionContext(options.Prompt ?? string.Empty, observedEnvironment, EmitText);
                await promptHandler(context, cancellationToken);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            private void EmitText(string text)
            {
                SessionEventReceived?.Invoke(new AssistantMessageDeltaEvent
                {
                    Data = new AssistantMessageDeltaData
                    {
                        MessageId = $"message-{sessionId}",
                        DeltaContent = text
                    }
                });
            }
        }

        private sealed class DelegateDisposable(Action disposeAction) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    disposeAction();
                }
            }
        }

        internal sealed record CreateInvocation(
            CopilotClientOptions ClientOptions,
            IReadOnlyDictionary<string, string?> ObservedEnvironment);

        internal sealed record PromptExecutionContext(
            string Prompt,
            IReadOnlyDictionary<string, string?> ObservedEnvironment,
            Action<string> EmitText);
    }

    private sealed class ResumeFailureCopilotSdkClientFactory(Exception resumeFailure) : ICopilotSdkClientFactory
    {
        public int CreateAttemptCount { get; private set; }

        public int ResumeAttemptCount { get; private set; }

        public ICopilotSdkClient Create(CopilotClientOptions options)
        {
            return new ResumeFailureCopilotSdkClient(this, resumeFailure);
        }

        private sealed class ResumeFailureCopilotSdkClient(
            ResumeFailureCopilotSdkClientFactory owner,
            Exception resumeFailure) : ICopilotSdkClient
        {
            public Task<ICopilotSdkSession> CreateSessionAsync(CreateSessionOptions config, CancellationToken cancellationToken)
            {
                owner.CreateAttemptCount++;
                return Task.FromResult<ICopilotSdkSession>(new ResumeFailureCopilotSdkSession(config.SessionId ?? "created-session"));
            }

            public Task<ICopilotSdkSession> ResumeSessionAsync(string sessionId, ResumeSessionOptions config, CancellationToken cancellationToken)
            {
                owner.ResumeAttemptCount++;
                return Task.FromException<ICopilotSdkSession>(resumeFailure);
            }

            public Task<IReadOnlyList<CopilotSdkModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
                => Task.FromResult<IReadOnlyList<CopilotSdkModelInfo>>([]);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class ResumeFailureCopilotSdkSession(string sessionId) : ICopilotSdkSession
        {
            public string SessionId => sessionId;

            public IDisposable On(Action<SessionEvent> handler)
            {
                return new NoopDisposable();
            }

            public Task SendAsync(MessageOptions options, CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task SendAndWaitAsync(MessageOptions options, TimeSpan timeout, CancellationToken cancellationToken)
            {
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}