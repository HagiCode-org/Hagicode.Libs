using Microsoft.Copilot;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Providers.Copilot;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

[NonParallelizable]
public sealed class CopilotFusionGatewayTests
{
    [TestCase(null)]
    [TestCase(CopilotFusionTier.Standard)]
    [TestCase(CopilotFusionTier.High)]
    [TestCase(CopilotFusionTier.Max)]
    [Category("External")]
    public async Task Real_cli_applies_fusion_without_sending_a_prompt(CopilotFusionTier? tier)
    {
        ExternalGate.Require("HAGICODE_REAL_CLI_COPILOT_SESSION_TESTS");
        var executable = new CliExecutableResolver().ResolveFirstAvailablePath(["copilot"])
            ?? throw new InvalidOperationException("Copilot CLI was not found.");
        await using var provider = new CopilotProvider(new CliExecutableResolver(), new CliProcessManager());
        var preflight = await provider.CheckFusionCompatibilityAsync(new CopilotOptions
        {
            ExecutablePath = executable,
            Model = "fusion",
            FusionTier = tier
        });
        preflight.Status.ShouldBe(CopilotFusionPreflightStatus.Supported);

        var request = CreateRequest("fusion", tier) with
        {
            CliPath = executable,
            WorkingDirectory = Path.GetTempPath(),
            CliArgs = ["--no-custom-instructions", "--disable-builtin-mcps"],
            StartupTimeout = TimeSpan.FromSeconds(60)
        };
        var gateway = new GitHubCopilotSdkGateway();
        await using var runtime = await gateway.CreateRuntimeAsync(request);
        runtime.SessionId.ShouldNotBeNullOrWhiteSpace();
    }

    [TestCase(CopilotFusionTier.Standard)]
    [TestCase(CopilotFusionTier.High)]
    [TestCase(CopilotFusionTier.Max)]
    [TestCase(null)]
    public async Task CreateRuntime_maps_each_fusion_tier_into_native_create_configuration(CopilotFusionTier? tier)
    {
        var factory = new CountingClientFactory();
        var gateway = new GitHubCopilotSdkGateway(factory);

        await using var runtime = await gateway.CreateRuntimeAsync(CreateRequest("fusion", tier: tier));

        factory.CreateSessionCount.ShouldBe(1);
        factory.ResumeSessionCount.ShouldBe(0);
        factory.LastSessionConfig.ShouldNotBeNull().Model.ShouldBe("fusion");
#pragma warning disable MCPSDK001
        (factory.LastSessionConfig.GitHub?.Capi?.FusionTier?.Value).ShouldBe(tier?.ToString().ToLowerInvariant());
#pragma warning restore MCPSDK001
    }

    [TestCase(null)]
    [TestCase(CopilotFusionTier.Standard)]
    [TestCase(CopilotFusionTier.High)]
    [TestCase(CopilotFusionTier.Max)]
    public async Task CreateRuntime_maps_each_fusion_tier_into_native_resume_configuration(CopilotFusionTier? tier)
    {
        var factory = new CountingClientFactory();
        var gateway = new GitHubCopilotSdkGateway(factory);

        await using var runtime = await gateway.CreateRuntimeAsync(CreateRequest("fusion", tier: tier, sessionId: "restore-me"));

        factory.CreateSessionCount.ShouldBe(0);
        factory.ResumeSessionCount.ShouldBe(1);
        factory.LastResumeConfig.ShouldNotBeNull().Model.ShouldBe("fusion");
#pragma warning disable MCPSDK001
        (factory.LastResumeConfig.GitHub?.Capi?.FusionTier?.Value).ShouldBe(tier?.ToString().ToLowerInvariant());
#pragma warning restore MCPSDK001
    }

    [TestCase("auto", "standard", CopilotFusionTier.Standard)]
    [TestCase("auto", "high", CopilotFusionTier.High)]
    [TestCase("auto", "max", CopilotFusionTier.Max)]
    [TestCase("auto", "standard", null)]
    public void Runtime_verification_accepts_the_native_fusion_alias(string model, string tier, CopilotFusionTier? requestedTier)
    {
        Should.NotThrow(() => CopilotFusionCompatibility.EnsureRuntimeApplied("fusion", requestedTier, model, tier));
    }

    [TestCase("gpt-6-luna", null, null)]
    [TestCase("auto", null, null)]
    [TestCase("auto", "standard", CopilotFusionTier.Max)]
    public void Runtime_verification_rejects_model_fallback_unknown_tier_and_wrong_tier(
        string model, string? tier, CopilotFusionTier? requestedTier)
    {
        var exception = Should.Throw<InvalidOperationException>(() =>
            CopilotFusionCompatibility.EnsureRuntimeApplied("fusion", requestedTier, model, tier));
        exception.Message.ShouldContain("[copilot_fusion_unsupported]");
        exception.Message.ShouldContain("No prompt was sent.");
    }

    [Test]
    public async Task CreateRuntime_rejects_explicit_fusion_tier_reset_before_any_session_operation()
    {
        var factory = new CountingClientFactory();
        var gateway = new GitHubCopilotSdkGateway(factory);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await gateway.CreateRuntimeAsync(CreateRequest("fusion", explicitlyUnset: true, sessionId: "restore-me")));

        exception.Message.ShouldContain("explicit Fusion tier reset");
        factory.ClientCreateCount.ShouldBe(0);
        factory.ResumeSessionCount.ShouldBe(0);
    }

    [TestCase(42)]
    [TestCase(0)]
    public async Task CreateRuntime_rejects_undefined_fusion_tier_as_invalid_input(int value)
    {
        var factory = new CountingClientFactory();
        var gateway = new GitHubCopilotSdkGateway(factory);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await gateway.CreateRuntimeAsync(CreateRequest("fusion", tier: (CopilotFusionTier)value)));

        exception.Message.ShouldContain("[copilot_fusion_invalid]");
        factory.ClientCreateCount.ShouldBe(0);
    }

    [Test]
    public async Task CreateRuntime_rejects_concrete_fusion_tier_with_a_single_model_as_invalid_input()
    {
        var factory = new CountingClientFactory();
        var gateway = new GitHubCopilotSdkGateway(factory);

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
            await gateway.CreateRuntimeAsync(CreateRequest("gpt-5", tier: CopilotFusionTier.High)));

        exception.Message.ShouldContain("[copilot_fusion_invalid]");
        factory.ClientCreateCount.ShouldBe(0);
    }

    [Test]
    public async Task CreateRuntime_single_model_without_fusion_intent_sends_no_fusion_configuration()
    {
        var factory = new CountingClientFactory();
        var gateway = new GitHubCopilotSdkGateway(factory);

        var explicitSessionToken = Guid.NewGuid().ToString();
        var inheritedPath = Environment.GetEnvironmentVariable("PATH");
        await using var runtime = await gateway.CreateRuntimeAsync(CreateRequest("gpt-5") with
        {
            WorkingDirectory = Path.GetTempPath(),
            CliArgs = ["--no-ask-user"],
            GitHubToken = explicitSessionToken,
            UseLoggedInUser = false,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["HAGICODE_COPILOT_NATIVE_TEST_ENV"] = "configured",
                ["HAGICODE_COPILOT_NATIVE_UNSET_ENV"] = null
            }
        });

        factory.CreateSessionCount.ShouldBe(1);
        factory.LastSessionConfig.ShouldNotBeNull();
        factory.LastSessionConfig!.Model.ShouldBe("gpt-5");
        (factory.LastSessionConfig.Inference?.ReasoningEffort).ShouldBeNull();
        factory.LastSessionConfig.GitHub.ShouldNotBeNull().Capi.ShouldBeNull();
        factory.LastSessionConfig.GitHub.Token.ShouldBe(explicitSessionToken);
        factory.LastSessionConfig.WorkingDirectory.ShouldBe(Path.GetTempPath());
        factory.LastSessionConfig.Events.ShouldNotBeNull().Streaming.ShouldBe(true);
        var client = factory.LastClientOptions.ShouldNotBeNull();
        client.Mode.ShouldBe(CopilotClientMode.CodingAgent);
        client.GitHub.ShouldNotBeNull().UseLoggedInUser.ShouldBe(false);
        var spawned = client.Runtime.ShouldBeOfType<SpawnedStdioRuntimeConnection>();
        spawned.Path.ShouldBe("/resolved/copilot");
        spawned.Args.ShouldBe(["--no-ask-user"]);
        spawned.WorkingDirectory.ShouldBe(Path.GetTempPath());
        var environment = spawned.Environment.ShouldNotBeNull();
        environment["PATH"].ShouldBe(inheritedPath);
        environment["HAGICODE_COPILOT_NATIVE_TEST_ENV"].ShouldBe("configured");
        environment.ContainsKey("HAGICODE_COPILOT_NATIVE_UNSET_ENV").ShouldBeFalse();
    }

    [TestCase("1234", "localhost", 1234)]
    [TestCase("host.example:1234", "host.example", 1234)]
    [TestCase("http://host.example:1234", "host.example", 1234)]
    [TestCase("[::1]:1234", "::1", 1234)]
    public void BuildClientOptions_preserves_attached_cli_addresses(string url, string host, int port)
    {
        var options = GitHubCopilotSdkGateway.BuildClientOptions(CreateRequest(null) with { CliUrl = url });

        options.Mode.ShouldBe(CopilotClientMode.CodingAgent);
        (options.GitHub?.UseLoggedInUser).ShouldBeNull();
        var attached = options.Runtime.ShouldBeOfType<TcpRuntimeConnection>();
        attached.Host.ShouldBe(host);
        attached.Port.ShouldBe(port);
    }

#pragma warning disable MCPSDK001 // Fusion events and attribution are exposed as experimental typed SDK APIs.
    [Test]
    public void DispatchSessionEvent_critique_approve_holds_back_draft_text_and_emits_committed_messages_once()
    {
        var tracker = new GitHubCopilotSdkGateway.CopilotFusionTurnTracker();

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreateFusionResolvedEvent("fusion-1", FusionPattern.Critique),
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        // Pre-commit draft delta and snapshots must be suppressed while tool execution still flows live.
        var draftDelta = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageDeltaEvent
            {
                Data = new AssistantMessageDeltaData { MessageId = "draft-1", DeltaContent = "I'll check " }
            },
            sawDelta: false,
            fusionTracker: tracker);
        draftDelta.SawDelta.ShouldBeFalse();
        draftDelta.Events.ShouldBeEmpty();

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageEvent
            {
                Data = new AssistantMessageData { MessageId = "draft-1", Content = "I'll check the rule." }
            },
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        var toolStart = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new ToolExecutionStartEvent
            {
                Data = new ToolExecutionStartData { ToolName = "bash", ToolCallId = "tool-1" }
            },
            sawDelta: false,
            fusionTracker: tracker);
        toolStart.Events.ShouldHaveSingleItem().Type.ShouldBe(CopilotSdkStreamEventType.ToolExecutionStart);

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageEvent
            {
                Data = new AssistantMessageData { MessageId = "draft-2", Content = "Final approved answer." }
            },
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreatePhaseCompletedEvent(
                "fusion-1",
                "fusion-1:phase:0",
                FusionPhaseKind.Draft,
                "solver",
                FusionConversationScope.Root,
                "claude-opus-5.5",
                "Final approved answer."),
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        // Authoritative commits emit once with full attribution metadata.
        var commit1 = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageEvent
            {
                Data = new AssistantMessageData
                {
                    MessageId = "commit-1",
                    Content = "I'll check the rule.",
                    Fusion = CreateCommitAttribution("fusion-1", "fusion-1:phase:0", "draft", "fusion-1:commit", "critique")
                }
            },
            sawDelta: false,
            fusionTracker: tracker);
        var commit2 = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageEvent
            {
                Data = new AssistantMessageData
                {
                    MessageId = "commit-2",
                    Content = "Final approved answer.",
                    Fusion = CreateCommitAttribution("fusion-1", "fusion-1:phase:0", "draft", "fusion-1:commit", "critique")
                }
            },
            sawDelta: false,
            fusionTracker: tracker);

        // Duplicate commit replay of the same messageId is dropped.
        GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageEvent
            {
                Data = new AssistantMessageData
                {
                    MessageId = "commit-1",
                    Content = "I'll check the rule.",
                    Fusion = CreateCommitAttribution("fusion-1", "fusion-1:phase:0", "draft", "fusion-1:commit", "critique")
                }
            },
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        // Completion sees committed output was already emitted, so no fallback snapshot is added.
        GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreateFusionCompletedEvent("fusion-1", "fusion-1:commit", FusionPattern.Critique),
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        var emitted1 = commit1.Events.ShouldHaveSingleItem();
        emitted1.Type.ShouldBe(CopilotSdkStreamEventType.AssistantSnapshot);
        emitted1.Content.ShouldBe("I'll check the rule.");
        emitted1.MessageId.ShouldBe("commit-1");
        emitted1.FusionId.ShouldBe("fusion-1");
        emitted1.FusionPhaseId.ShouldBe("fusion-1:phase:0");
        emitted1.FusionPhaseKind.ShouldBe("draft");
        emitted1.FusionCommitId.ShouldBe("fusion-1:commit");
        emitted1.FusionPattern.ShouldBe("critique");

        var emitted2 = commit2.Events.ShouldHaveSingleItem();
        emitted2.Content.ShouldBe("Final approved answer.");
        emitted2.MessageId.ShouldBe("commit-2");
    }

    [Test]
    public void DispatchSessionEvent_critique_revise_emits_only_the_committed_revision()
    {
        var tracker = new GitHubCopilotSdkGateway.CopilotFusionTurnTracker();

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreateFusionResolvedEvent("fusion-2", FusionPattern.Critique),
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageEvent
            {
                Data = new AssistantMessageData { MessageId = "draft-1", Content = "Draft answer." }
            },
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageEvent
            {
                Data = new AssistantMessageData { MessageId = "rev-1", Content = "Revised answer." }
            },
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        var commit = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageEvent
            {
                Data = new AssistantMessageData
                {
                    MessageId = "commit-rev",
                    Content = "Revised answer.",
                    Fusion = CreateCommitAttribution("fusion-2", "fusion-2:phase:1", "revision", "fusion-2:commit", "critique")
                }
            },
            sawDelta: false,
            fusionTracker: tracker);

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreateFusionCompletedEvent("fusion-2", "fusion-2:commit", FusionPattern.Critique),
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        var emitted = commit.Events.ShouldHaveSingleItem();
        emitted.Content.ShouldBe("Revised answer.");
        emitted.FusionPhaseKind.ShouldBe("revision");
    }

    [Test]
    public void DispatchSessionEvent_single_pattern_streams_normally()
    {
        var tracker = new GitHubCopilotSdkGateway.CopilotFusionTurnTracker();

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreateFusionResolvedEvent("fusion-single", FusionPattern.Single),
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        var delta = GitHubCopilotSdkGateway.DispatchSessionEvent(
            new AssistantMessageDeltaEvent
            {
                Data = new AssistantMessageDeltaData { MessageId = "m1", DeltaContent = "Hello" }
            },
            sawDelta: false,
            fusionTracker: tracker);

        delta.SawDelta.ShouldBeTrue();
        delta.Events.ShouldHaveSingleItem().Content.ShouldBe("Hello");
        delta.Events[0].MessageId.ShouldBe("m1");
    }

    [Test]
    public void DispatchSessionEvent_critique_without_commit_emits_staged_fallback_on_completion()
    {
        var tracker = new GitHubCopilotSdkGateway.CopilotFusionTurnTracker();

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreateFusionResolvedEvent("fusion-degraded", FusionPattern.Critique),
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreatePhaseCompletedEvent(
                "fusion-degraded",
                "fusion-degraded:phase:0",
                FusionPhaseKind.Draft,
                "solver",
                FusionConversationScope.Root,
                "claude-opus-5.5",
                "Fallback answer."),
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        // Critic phase JSON must never overwrite the solver fallback.
        GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreatePhaseCompletedEvent(
                "fusion-degraded",
                "fusion-degraded:critic",
                FusionPhaseKind.Critic,
                "critic",
                FusionConversationScope.Review,
                "gpt-6-luna",
                "{\"assessment\":\"approve\"}"),
            sawDelta: false,
            fusionTracker: tracker).Events.ShouldBeEmpty();

        var completed = GitHubCopilotSdkGateway.DispatchSessionEvent(
            CreateFusionCompletedEvent("fusion-degraded", "fusion-degraded:commit", FusionPattern.Critique),
            sawDelta: false,
            fusionTracker: tracker);

        var emitted = completed.Events.ShouldHaveSingleItem();
        emitted.Type.ShouldBe(CopilotSdkStreamEventType.AssistantSnapshot);
        emitted.Content.ShouldBe("Fallback answer.");
        emitted.FusionId.ShouldBe("fusion-degraded");
        emitted.FusionCommitId.ShouldBe("fusion-degraded:commit");
        emitted.FusionPattern.ShouldBe("critique");
    }

    private static SessionFusionResolvedEvent CreateFusionResolvedEvent(string fusionId, FusionPattern pattern)
        => new()
        {
            Data = new SessionFusionResolvedData
            {
                FusionId = fusionId,
                TurnId = $"{fusionId}:turn",
                SyntheticModel = "hydrafusion",
                Policy = "standard",
                RouteSource = "capi_plan",
                ContractVersion = 1,
                Pattern = pattern,
                PrimaryModel = "claude-opus-5.5",
                FallbackModel = "claude-opus-5.5",
                FollowUpModel = "claude-opus-5.5"
            }
        };

    private static AssistantFusionPhaseCompletedEvent CreatePhaseCompletedEvent(
        string fusionId,
        string phaseId,
        FusionPhaseKind phaseKind,
        string role,
        FusionConversationScope scope,
        string model,
        string content)
        => new()
        {
            Data = new AssistantFusionPhaseCompletedData
            {
                FusionId = fusionId,
                PhaseId = phaseId,
                PhaseKind = phaseKind,
                Role = role,
                ConversationScope = scope,
                Model = model,
                Status = FusionPhaseStatus.Succeeded,
                Content = content,
                DurationMs = 50,
                Usage = new FusionPhaseUsage
                {
                    RequestCount = 1,
                    InputTokens = 10,
                    OutputTokens = 5,
                    CachedTokens = 0,
                    TotalNanoAiu = 100
                }
            }
        };

    private static SessionFusionCompletedEvent CreateFusionCompletedEvent(string fusionId, string commitId, FusionPattern pattern)
        => new()
        {
            Data = new SessionFusionCompletedData
            {
                FusionId = fusionId,
                CommitId = commitId,
                TurnId = $"{fusionId}:turn",
                SyntheticModel = "hydrafusion",
                Pattern = pattern,
                Outcome = "completed",
                FollowUpModel = "claude-opus-5.5",
                PhaseCount = 2,
                RequestCount = 3,
                InputTokens = 100,
                OutputTokens = 50,
                CachedTokens = 0,
                TotalNanoAiu = 1000,
                DurationMs = 100
            }
        };

    private static FusionAttribution CreateCommitAttribution(
        string fusionId,
        string phaseId,
        string phaseKind,
        string commitId,
        string pattern)
        => new()
        {
            FusionId = fusionId,
            SyntheticModel = "hydrafusion",
            Policy = "standard",
            Pattern = pattern,
            PhaseId = phaseId,
            PhaseKind = phaseKind,
            Role = "solver",
            ConversationScope = "root",
            SourceModel = "claude-opus-5.5",
            CommitId = commitId
        };
#pragma warning restore MCPSDK001

    private static CopilotSdkRequest CreateRequest(
        string? model,
        CopilotFusionTier? tier = null,
        bool explicitlyUnset = false,
        string? sessionId = null)
    {
        return new CopilotSdkRequest(
            Prompt: "do not send this prompt",
            Model: model,
            WorkingDirectory: null,
            SessionId: sessionId,
            CliPath: "/resolved/copilot",
            CliUrl: null,
            GitHubToken: null,
            UseLoggedInUser: true,
            Timeout: TimeSpan.FromSeconds(30),
            IdleTimeout: TimeSpan.FromSeconds(30),
            StartupTimeout: TimeSpan.FromSeconds(30),
            CliArgs: [],
            EnvironmentVariables: new Dictionary<string, string?>(),
            FusionTier: tier,
            FusionTierIsExplicitlyUnset: explicitlyUnset);
    }

    private sealed class CountingClientFactory : ICopilotSdkClientFactory
    {
        public int ClientCreateCount { get; private set; }

        public int CreateSessionCount { get; private set; }

        public int ResumeSessionCount { get; private set; }

        public CreateSessionOptions? LastSessionConfig { get; private set; }

        public ResumeSessionOptions? LastResumeConfig { get; private set; }

        public CopilotClientOptions? LastClientOptions { get; private set; }

        public ICopilotSdkClient Create(CopilotClientOptions options)
        {
            ClientCreateCount++;
            LastClientOptions = options;
            return new CountingClient(this);
        }

        private sealed class CountingClient(CountingClientFactory owner) : ICopilotSdkClient
        {
            public Task<ICopilotSdkSession> CreateSessionAsync(CreateSessionOptions config, CancellationToken cancellationToken)
            {
                owner.CreateSessionCount++;
                owner.LastSessionConfig = config;
                return Task.FromResult<ICopilotSdkSession>(new CountingSession(config.SessionId ?? "fresh-session"));
            }

            public Task<ICopilotSdkSession> ResumeSessionAsync(string sessionId, ResumeSessionOptions config, CancellationToken cancellationToken)
            {
                owner.ResumeSessionCount++;
                owner.LastResumeConfig = config;
                return Task.FromResult<ICopilotSdkSession>(new CountingSession(sessionId));
            }

            public Task<IReadOnlyList<CopilotSdkModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
                => Task.FromResult<IReadOnlyList<CopilotSdkModelInfo>>([]);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class CountingSession(string sessionId) : ICopilotSdkSession
        {
            public string SessionId => sessionId;

            public IDisposable On(Action<SessionEvent> handler) => new NoopDisposable();

            public Task SendAsync(MessageOptions options, CancellationToken cancellationToken) => Task.CompletedTask;

            public Task SendAndWaitAsync(MessageOptions options, TimeSpan timeout, CancellationToken cancellationToken) => Task.CompletedTask;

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
