using System.Text.Json;
using HagiCode.Libs.Core.AgentWork;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.OpenCode;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

// Drives the real OpenCodeProvider over stdio against the scripted HagiCode.Libs.OpenCode.StdioFixture process. The fixture replays
// the OpenCode v2.4.2 ACP wire shapes from the replace-opencode-server-integration-with-acp-cli design; it is not the real CLI.
[Category("Integration")]
public sealed class OpenCodeStdioScenarioTests
{
    private const string ScenarioVariable = "OPENCODE_FIXTURE_SCENARIO";

    [Test]
    public async Task Plain_prompt_streams_the_session_and_ends_with_the_accumulated_text()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var messages = await CollectAsync(provider, workspace.Options("plain"), "hi");

        messages.Select(static message => message.Type).ShouldContain("session.started");
        var terminal = Terminal(messages);
        terminal.GetProperty("stop_reason").GetString().ShouldBe("end_turn");
        var text = terminal.GetProperty("text").GetString();
        text.ShouldContain("Hello session=");
        text.ShouldContain("model=opencode/big-pickle");
        text.ShouldContain("images=0");
        text.ShouldEndWith("text=hi");
    }

    [Test]
    public async Task Tool_calls_are_mapped_to_call_and_completion_messages()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var messages = await CollectAsync(provider, workspace.Options("tool"), "read notes");

        var types = messages.Select(static message => message.Type).ToList();
        types.ShouldContain("tool.call");
        types.ShouldContain("tool.completed");
        Terminal(messages).GetProperty("text").GetString().ShouldContain("done");
    }

    [Test]
    public async Task Permission_request_is_answered_by_the_handler_with_the_selected_option()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        AcpPermissionRequest? seen = null;
        var options = workspace.Options("permission") with
        {
            PermissionHandler = (request, _) =>
            {
                seen = request;
                return Task.FromResult<AcpPermissionDecision?>(AcpPermissionDecision.Select("once"));
            },
        };

        var messages = await CollectAsync(provider, options, "run it");

        seen.ShouldNotBeNull();
        Terminal(messages).GetProperty("text").GetString().ShouldContain("permission=once");
    }

    [Test]
    public async Task Single_choice_question_is_yielded_to_the_caller_and_the_answer_reaches_the_agent()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        OpenCodeUserInputRequest? asked = null;
        var options = workspace.Options("question-single") with
        {
            UserInputHandler = (request, _) =>
            {
                asked = request;
                var answers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    [request.Questions[0].Question] = ["blue"],
                };
                return Task.FromResult<OpenCodeUserInputResponse?>(new OpenCodeUserInputResponse(answers));
            },
        };

        var messages = await CollectAsync(provider, options, "pick");

        asked.ShouldNotBeNull();
        asked!.Questions[0].MultiSelect.ShouldBeFalse();
        messages.Select(static message => message.Type).ShouldContain(OpenCodeUserInputRequest.MessageType);
        var terminal = Terminal(messages);
        terminal.GetProperty("stop_reason").GetString().ShouldBe("end_turn");
        terminal.GetProperty("text").GetString().ShouldContain("answer=blue");
    }

    [Test]
    public async Task Multi_choice_question_sends_every_selected_label()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var options = workspace.Options("question-multi") with
        {
            UserInputHandler = (request, _) =>
            {
                request.Questions[0].MultiSelect.ShouldBeTrue();
                var answers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    [request.Questions[0].Question] = ["blue", "red"],
                };
                return Task.FromResult<OpenCodeUserInputResponse?>(new OpenCodeUserInputResponse(answers));
            },
        };

        var messages = await CollectAsync(provider, options, "pick many");

        var text = Terminal(messages).GetProperty("text").GetString();
        text.ShouldContain("answer=blue,red");
    }

    [Test]
    public async Task Declined_question_fails_the_question_tool_and_the_turn_ends_cancelled()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var options = workspace.Options("question-single") with
        {
            UserInputHandler = (_, _) => Task.FromResult<OpenCodeUserInputResponse?>(null),
        };

        var messages = await CollectAsync(provider, options, "pick");

        Terminal(messages).GetProperty("stop_reason").GetString().ShouldBe("cancelled");
    }

    [Test]
    public async Task Question_without_a_handler_is_closed_without_an_answer()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var messages = await CollectAsync(provider, workspace.Options("question-single"), "pick");

        messages.Select(static message => message.Type).ShouldNotContain(OpenCodeUserInputRequest.MessageType);
        Terminal(messages).GetProperty("stop_reason").GetString().ShouldBe("cancelled");
    }

    [Test]
    public async Task Steer_during_a_running_turn_is_injected_and_reported_as_consumed()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var steering = new OpenCodeRunSteering();
        OpenCodeSteerOutcome? outcome = null;
        steering.OutcomeObserved += (_, args) => outcome = args.Outcome;
        var options = workspace.Options("steer") with { Steering = steering };

        var messages = new List<CliMessage>();
        var running = Task.Run(async () =>
        {
            await foreach (var message in provider.ExecuteAsync(options, "work", CancellationToken.None))
            {
                messages.Add(message);
            }
        });

        await WaitUntilAsync(() => messages.Any(static message => message.Type == "assistant" && HasText(message, "Working")));
        var result = await steering.SteerAsync("steer-1", "change course");
        await running;

        result.ShouldBe(OpenCodeSteerResult.Sent);
        outcome.ShouldBe(OpenCodeSteerOutcome.Consumed);
        Terminal(messages).GetProperty("text").GetString().ShouldContain("steered=change course");
    }

    [TestCase("steer-images", "steerImages=1")]
    [TestCase("steer-images-rejected", "steerImages=0")]
    [TestCase("steer", "steerImages=0")]
    public async Task Image_steer_follows_the_image_rule_of_the_first_prompt(string scenario, string expected)
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var steering = new OpenCodeRunSteering();
        var options = workspace.Options(scenario) with { Steering = steering };

        var messages = new List<CliMessage>();
        var running = Task.Run(async () =>
        {
            await foreach (var message in provider.ExecuteAsync(options, "work", CancellationToken.None))
            {
                messages.Add(message);
            }
        });

        await WaitUntilAsync(() => messages.Any(static message => message.Type == "assistant" && HasText(message, "Working")));
        var image = new AcpImageBlock("image/png", Convert.ToBase64String([1, 2, 3]));
        var result = await steering.SteerAsync("steer-1", "look", [image], CancellationToken.None);
        await running;

        result.ShouldBe(OpenCodeSteerResult.Sent);
        Terminal(messages).GetProperty("text").GetString().ShouldContain("steered=look");
        Terminal(messages).GetProperty("text").GetString().ShouldContain(expected);
    }

    [Test]
    public async Task Steer_answered_with_no_running_turn_is_not_steerable()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var steering = new OpenCodeRunSteering();
        var options = workspace.Options("steer-no-turn") with { Steering = steering };

        var messages = new List<CliMessage>();
        var running = Task.Run(async () =>
        {
            await foreach (var message in provider.ExecuteAsync(options, "work", CancellationToken.None))
            {
                messages.Add(message);
            }
        });

        await WaitUntilAsync(() => messages.Any(static message => message.Type == "assistant" && HasText(message, "Working")));
        var result = await steering.SteerAsync("steer-2", "too late");
        await running;

        result.ShouldBe(OpenCodeSteerResult.NotSteerable);
    }

    [Test]
    public async Task Cancelling_the_caller_sends_session_cancel_and_ends_the_turn_cancelled()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        using var cancellation = new CancellationTokenSource();
        var messages = new List<CliMessage>();

        var running = Task.Run(async () =>
        {
            await foreach (var message in provider.ExecuteAsync(workspace.Options("cancel"), "long job", cancellation.Token))
            {
                messages.Add(message);
                if (message.Type == "tool.call")
                {
                    await cancellation.CancelAsync();
                }
            }
        });

        await running.WaitAsync(TimeSpan.FromSeconds(60));

        Terminal(messages).GetProperty("stop_reason").GetString().ShouldBe("cancelled");
    }

    [Test]
    public async Task Process_exit_in_the_middle_of_a_turn_fails_the_prompt_stage()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var error = await Should.ThrowAsync<OpenCodeExecutionException>(() => CollectAsync(provider, workspace.Options("exit"), "die"));

        error.Stage.ShouldBe("prompt");
    }

    [Test]
    public async Task Subagent_work_is_reported_as_a_snapshot_and_stays_out_of_the_transcript()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var messages = await CollectAsync(provider, workspace.Options("subagent"), "delegate");

        var types = messages.Select(static message => message.Type).ToList();
        types.ShouldContain(AgentWorkSnapshot.MessageType);
        // The child's own thought is tagged with its session and never enters the transcript; the parent's late text does.
        var text = Terminal(messages).GetProperty("text").GetString();
        text.ShouldStartWith("Delegated.");
        text.ShouldNotContain("scanning");
    }

    [Test]
    public async Task Accepted_model_is_applied_to_the_session()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var messages = await CollectAsync(provider, workspace.Options("config") with { Model = "opencode/other" }, "which");

        Terminal(messages).GetProperty("text").GetString().ShouldContain("model=opencode/other");
    }

    [Test]
    public async Task Rejected_model_fails_the_configuration_stage_with_the_agent_reason()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var error = await Should.ThrowAsync<OpenCodeExecutionException>(() =>
            CollectAsync(provider, workspace.Options("config") with { Model = "unknown/model" }, "which"));

        error.Stage.ShouldBe("configuration");
        error.Message.ShouldContain("unknown/model");
    }

    [Test]
    public async Task Known_session_is_resumed()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var messages = await CollectAsync(provider, workspace.Options("resume") with { SessionId = "known-session" }, "again");

        var lifecycle = messages.Single(static message => message.Type == "session.resumed");
        lifecycle.Content.GetProperty("resumeMode").GetString().ShouldBe("resumed");
    }

    [Test]
    public async Task Unknown_session_is_restarted_as_a_new_session()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var messages = await CollectAsync(provider, workspace.Options("resume") with { SessionId = "gone-session" }, "again");

        var lifecycle = messages.Single(static message => message.Type == "session.started");
        lifecycle.Content.GetProperty("resumeMode").GetString().ShouldBe("restarted");
        lifecycle.Content.GetProperty("requested_session_id").GetString().ShouldBe("gone-session");
    }

    [Test]
    public async Task Image_prompt_is_sent_when_the_model_accepts_images()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var options = workspace.Options("images") with { Images = [new AcpImageBlock("image/png", Convert.ToBase64String([1, 2, 3]))] };

        var messages = await CollectAsync(provider, options, "look");

        var lifecycle = messages.Single(static message => message.Type == "session.started");
        lifecycle.Content.GetProperty("imagesSupported").GetBoolean().ShouldBeTrue();
        Terminal(messages).GetProperty("text").GetString().ShouldContain("images=1");
    }

    [Test]
    public async Task Image_prompt_rejected_by_the_model_is_retried_as_text_only()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var options = workspace.Options("images-rejected") with { Images = [new AcpImageBlock("image/png", Convert.ToBase64String([1, 2, 3]))] };

        var messages = await CollectAsync(provider, options, "look");

        Terminal(messages).GetProperty("text").GetString().ShouldContain("images=0");
    }

    [Test]
    public async Task Probe_reports_the_agent_identity_session_and_model_options()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var probe = await provider.ProbeAsync(workspace.ProbeOptions("probe"));

        probe.Success.ShouldBeTrue();
        probe.AgentName.ShouldBe("opencode");
        probe.AgentVersion.ShouldBe("2.4.2");
        probe.AuthenticationMethod.ShouldBe("opencode-login");
        probe.SessionId.ShouldNotBeNullOrWhiteSpace();
        probe.Models.Select(static model => model.Value).ShouldContain("opencode/big-pickle");
        probe.DefaultModel.ShouldBe("opencode/big-pickle");
    }

    [Test]
    public async Task Probe_fails_at_the_handshake_when_the_process_never_answers()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var options = workspace.ProbeOptions("silent") with { StartupTimeout = TimeSpan.FromSeconds(2) };

        var probe = await provider.ProbeAsync(options);

        probe.Success.ShouldBeFalse();
        probe.FailureStage.ShouldBe("handshake");
        probe.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
    }

    [Test]
    public async Task Probe_fails_when_the_executable_is_missing()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var options = new OpenCodeOptions
        {
            ExecutablePath = Path.Combine(workspace.Root, "no-such-opencode"),
            WorkingDirectory = workspace.Root,
        };

        var probe = await provider.ProbeAsync(options);

        probe.Success.ShouldBeFalse();
        probe.FailureStage.ShouldNotBeNullOrWhiteSpace();
    }

    [Test]
    public async Task Effort_and_mode_are_selected_through_their_config_options()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var options = workspace.Options("plain") with { Effort = "high", Mode = "build" };

        var messages = await CollectAsync(provider, options, "configure");

        Terminal(messages).GetProperty("text").GetString().ShouldContain("mode=build;effort=high");
    }

    [Test]
    public async Task Images_are_not_sent_when_the_agent_does_not_advertise_image_input()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var options = workspace.Options("plain") with { Images = [new AcpImageBlock("image/png", Convert.ToBase64String([1, 2, 3]))] };

        var messages = await CollectAsync(provider, options, "look");

        messages.Single(static message => message.Type == "session.started").Content.GetProperty("imagesSupported").GetBoolean().ShouldBeFalse();
        Terminal(messages).GetProperty("text").GetString().ShouldContain("images=0");
    }

    [Test]
    public async Task Steer_answered_promptRequired_is_not_steerable_and_carries_the_steer_identity_to_the_agent()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var steering = new OpenCodeRunSteering();
        OpenCodeSteerOutcome? outcome = null;
        steering.OutcomeObserved += (_, args) => outcome = args.Outcome;
        var options = workspace.Options("steer-prompt-required") with { Steering = steering };

        var messages = new List<CliMessage>();
        var running = Task.Run(async () =>
        {
            await foreach (var message in provider.ExecuteAsync(options, "work", CancellationToken.None))
            {
                messages.Add(message);
            }
        });

        await WaitUntilAsync(() => messages.Any(static message => message.Type == "assistant" && HasText(message, "Working")));
        var result = await steering.SteerAsync("steer-3", "needs a prompt");
        await running;

        result.ShouldBe(OpenCodeSteerResult.NotSteerable);
        // The steer is never reported as consumed. Its outcome may be reported as not consumed when the turn ends before the
        // answer's continuation runs (the client completes requests asynchronously); that race is known and not asserted away.
        outcome.ShouldNotBe(OpenCodeSteerOutcome.Consumed);
        Terminal(messages).GetProperty("text").GetString().ShouldContain("id=steer-3");
    }

    [Test]
    public async Task Subagent_that_never_reports_is_reported_stopped_at_the_wait_timeout()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var options = workspace.Options("subagent-hang") with
        {
            AgentWorkWaitTimeout = TimeSpan.FromSeconds(1),
            AgentWorkSettleInterval = TimeSpan.FromMilliseconds(200),
        };

        var messages = await CollectAsync(provider, options, "delegate");

        Terminal(messages).GetProperty("text").GetString().ShouldBe("Delegated.");
        LastSnapshotStatus(messages).ShouldBe(AgentWorkStatuses.Stopped);
    }

    [Test]
    public async Task Subagent_late_result_is_reported_completed_with_its_summary()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();

        var messages = await CollectAsync(provider, workspace.Options("subagent"), "delegate");

        LastSnapshotStatus(messages).ShouldBe(AgentWorkStatuses.Completed);
    }

    [Test]
    public async Task Held_turn_returns_only_after_the_settle_interval_passes_with_no_child_update()
    {
        using var workspace = new Workspace();
        await using var provider = CreateProvider();
        var settle = TimeSpan.FromSeconds(1);
        var options = workspace.Options("subagent") with { AgentWorkSettleInterval = settle };
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var messages = await CollectAsync(provider, options, "delegate");

        // The child's result arrives about 200 ms after the prompt answered; the turn then stays idle for the settle interval.
        stopwatch.Elapsed.ShouldBeGreaterThanOrEqualTo(settle);
        LastSnapshotStatus(messages).ShouldBe(AgentWorkStatuses.Completed);
    }

    private static string? LastSnapshotStatus(IEnumerable<CliMessage> messages)
    {
        var snapshot = messages.Last(static message => message.Type == AgentWorkSnapshot.MessageType);
        var items = snapshot.Content.GetProperty("items");
        return items[items.GetArrayLength() - 1].GetProperty("status").GetString();
    }

    private static OpenCodeProvider CreateProvider()
    {
        return new OpenCodeProvider(new CliExecutableResolver(), new CliProcessManager());
    }

    private static async Task<List<CliMessage>> CollectAsync(OpenCodeProvider provider, OpenCodeOptions options, string prompt)
    {
        var messages = new List<CliMessage>();
        await foreach (var message in provider.ExecuteAsync(options, prompt, CancellationToken.None))
        {
            messages.Add(message);
        }

        return messages;
    }

    private static JsonElement Terminal(IEnumerable<CliMessage> messages)
    {
        return messages.Single(static message => message.Type == "terminal.completed").Content;
    }

    private static bool HasText(CliMessage message, string fragment)
    {
        return message.Content.TryGetProperty("text", out var text)
            && text.ValueKind == JsonValueKind.String
            && text.GetString()!.Contains(fragment, StringComparison.Ordinal);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not met within 30 seconds.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class Workspace : IDisposable
    {
        public Workspace()
        {
            Root = Path.Combine(Path.GetTempPath(), $"opencode-stdio-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public OpenCodeOptions Options(string scenario)
        {
            return new OpenCodeOptions
            {
                ExecutablePath = FixturePath(),
                WorkingDirectory = Root,
                RunEnvironmentVariables = new Dictionary<string, string?> { [ScenarioVariable] = scenario },
                EmitAgentWorkSnapshots = true,
            };
        }

        public OpenCodeOptions ProbeOptions(string scenario)
        {
            return new OpenCodeOptions
            {
                ExecutablePath = FixturePath(),
                WorkingDirectory = Root,
                RunEnvironmentVariables = new Dictionary<string, string?> { [ScenarioVariable] = scenario },
            };
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A process still holding the directory is closed by its own owner; the temp root is not worth failing a test over.
            }
        }
    }

    private static string FixturePath()
    {
        var name = OperatingSystem.IsWindows() ? "HagiCode.Libs.OpenCode.StdioFixture.exe" : "HagiCode.Libs.OpenCode.StdioFixture";
        var path = Path.Combine(AppContext.BaseDirectory, name);
        File.Exists(path).ShouldBeTrue($"The fixture apphost was not copied to the test output: {path}");
        return path;
    }
}
