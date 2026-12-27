using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Grok;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

public sealed class GrokProviderTests
{
    [Test]
    public void BuildCommandArguments_puts_plugin_directory_before_stdio_and_drops_managed_tokens()
    {
        var provider = CreateProvider();
        var pluginDirectory = Path.Combine(Path.GetTempPath(), "grok-plugin");

        var arguments = provider.BuildCommandArguments(new GrokOptions
        {
            PluginDirectory = pluginDirectory,
            ExtraArguments = ["  agent  ", "  stdio  ", "   "]
        });

        arguments.ShouldBe(["agent", "--plugin-dir", Path.GetFullPath(pluginDirectory), "stdio"]);
    }

    [Test]
    public void BuildCommandArguments_without_plugin_directory_is_agent_stdio()
    {
        var provider = CreateProvider();

        var arguments = provider.BuildCommandArguments(new GrokOptions());

        arguments.ShouldBe(["agent", "stdio"]);
    }

    [Test]
    public async Task PingAsync_says_account_access_is_not_checked()
    {
        var provider = CreateProvider();

        var result = await provider.PingAsync();

        result.Success.ShouldBeTrue();
        result.Version.ShouldContain("grok");
        result.Version.ShouldContain("account access not checked");
    }

    [Test]
    public async Task ExecuteAsync_streams_session_started_assistant_text_and_terminal_completed()
    {
        var provider = CreateProvider();

        var observation = await AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(new GrokOptions(), "hello"));

        observation.MessageTypes.ShouldBe(["session.started", "assistant", "terminal.completed"]);
        observation.AssistantText.ShouldBe("pong");
    }

    [Test]
    public async Task Ask_question_without_a_handler_is_answered_cancelled_and_never_method_not_found()
    {
        var answer = await GrokProvider.HandleExtensionRequestAsync(
            GrokUserQuestionRequest.MethodName,
            JsonSerializer.SerializeToElement(AskParameters(multiSelect: null)),
            askHandler: null,
            CancellationToken.None);

        answer.ShouldNotBeNull();
        answer.Value.GetProperty("outcome").GetString().ShouldBe("cancelled");
    }

    [Test]
    public async Task Ask_question_answers_single_select_with_a_label_and_multi_select_with_an_array()
    {
        GrokUserQuestionRequest? seen = null;
        var answer = await GrokProvider.HandleExtensionRequestAsync(
            GrokUserQuestionRequest.MethodName,
            JsonSerializer.SerializeToElement(AskParameters(multiSelect: true)),
            (request, _) =>
            {
                seen = request;
                return Task.FromResult<GrokUserQuestionResponse?>(new GrokUserQuestionResponse(new Dictionary<string, IReadOnlyList<string>>
                {
                    ["What is your favourite colour?"] = ["Red", "Blue"],
                    ["Unknown question"] = ["ignored"]
                }));
            },
            CancellationToken.None);

        seen.ShouldNotBeNull();
        seen!.Questions.Count.ShouldBe(1);
        seen.Questions[0].MultiSelect.ShouldBeTrue();
        seen.Questions[0].Options.Select(option => option.Label).ShouldBe(["Red", "Blue"]);
        answer.ShouldNotBeNull();
        answer.Value.GetProperty("outcome").GetString().ShouldBe("accepted");
        var colour = answer.Value.GetProperty("answers").GetProperty("What is your favourite colour?");
        colour.ValueKind.ShouldBe(JsonValueKind.Array);
        colour.EnumerateArray().Select(element => element.GetString()).ShouldBe(["Red", "Blue"]);
        answer.Value.GetProperty("answers").EnumerateObject().Count().ShouldBe(1);

        var singleAnswer = await GrokProvider.HandleExtensionRequestAsync(
            GrokUserQuestionRequest.MethodName,
            JsonSerializer.SerializeToElement(AskParameters(multiSelect: null)),
            (_, _) => Task.FromResult<GrokUserQuestionResponse?>(new GrokUserQuestionResponse(new Dictionary<string, IReadOnlyList<string>>
            {
                ["What is your favourite colour?"] = ["Blue"]
            })),
            CancellationToken.None);

        singleAnswer.ShouldNotBeNull();
        singleAnswer.Value.GetProperty("answers").GetProperty("What is your favourite colour?").GetString().ShouldBe("Blue");
    }

    [Test]
    public async Task Ask_question_is_declined_when_the_handler_returns_null_or_throws()
    {
        var declined = await GrokProvider.HandleExtensionRequestAsync(
            GrokUserQuestionRequest.MethodName,
            JsonSerializer.SerializeToElement(AskParameters(multiSelect: null)),
            (_, _) => Task.FromResult<GrokUserQuestionResponse?>(null),
            CancellationToken.None);

        var thrown = await GrokProvider.HandleExtensionRequestAsync(
            GrokUserQuestionRequest.MethodName,
            JsonSerializer.SerializeToElement(AskParameters(multiSelect: null)),
            (_, _) => throw new InvalidOperationException("handler bug"),
            CancellationToken.None);

        declined.ShouldNotBeNull();
        declined.Value.GetProperty("outcome").GetString().ShouldBe("cancelled");
        thrown.ShouldNotBeNull();
        thrown.Value.GetProperty("outcome").GetString().ShouldBe("cancelled");
    }

    [Test]
    public async Task Unknown_agent_request_is_left_to_the_client_which_answers_method_not_found()
    {
        var answer = await GrokProvider.HandleExtensionRequestAsync(
            "_x.ai/something_else",
            JsonSerializer.SerializeToElement(new { }),
            (_, _) => Task.FromResult<GrokUserQuestionResponse?>(null),
            CancellationToken.None);

        answer.ShouldBeNull();
    }

    [Test]
    public async Task Steer_during_a_streamed_first_prompt_is_consumed_and_the_steered_result_ends_the_run()
    {
        var client = new ScriptedPromptSessionClient();
        var steering = new GrokRunSteering();
        var outcome = new TaskCompletionSource<GrokSteerOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        steering.OutcomeObserved += (_, args) => outcome.TrySetResult(args.Outcome);
        var provider = new ScriptedGrokProvider(client);

        var collected = AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(new GrokOptions { Steering = steering }, "first"));
        await WaitUntilAsync(() => client.PromptCount >= 1);

        var steerResult = await steering.SteerAsync("steer-1", "second");
        steerResult.ShouldBe(GrokSteerResult.Sent);
        await WaitUntilAsync(() => client.PromptCount >= 2);

        // Grok interrupts the first prompt during text, so it returns cancelled; the steered prompt then runs to end_turn.
        client.Results[0].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "cancelled" }));
        client.Results[1].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "second answer" }));

        var observation = await collected.WaitAsync(TimeSpan.FromSeconds(10));
        observation.MessageTypes.ShouldBe(["session.started", "assistant", "terminal.completed"]);
        observation.AssistantText.ShouldBe("second answer");
        (await outcome.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(GrokSteerOutcome.Consumed);
        client.PromptTexts.ShouldBe(["first", "second"]);
    }

    [Test]
    public async Task Steer_cancels_the_running_turn_before_it_sends_the_steered_prompt()
    {
        var client = new ScriptedPromptSessionClient();
        var steering = new GrokRunSteering();
        var provider = new ScriptedGrokProvider(client);

        var collected = AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(new GrokOptions { Steering = steering }, "first"));
        await WaitUntilAsync(() => client.PromptCount >= 1);
        (await steering.SteerAsync("steer-1", "second")).ShouldBe(GrokSteerResult.Sent);
        await WaitUntilAsync(() => client.PromptCount >= 2);

        // Grok 2.x queues a prompt sent during a turn, so the cancel must reach it first, in wire order.
        lock (client.Results)
        {
            client.WireOrder.ShouldBe(["prompt:first", "cancel", "prompt:second"]);
        }

        client.Results[0].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "cancelled" }));
        client.Results[1].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "second answer" }));
        var observation = await collected.WaitAsync(TimeSpan.FromSeconds(10));
        observation.AssistantText.ShouldBe("second answer");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task An_image_steer_is_sent_only_when_the_agent_takes_images(bool supportsImages)
    {
        var client = new ScriptedPromptSessionClient(supportsImages);
        var steering = new GrokRunSteering();
        var provider = new ScriptedGrokProvider(client);

        var collected = AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(new GrokOptions { Steering = steering }, "first"));
        await WaitUntilAsync(() => client.PromptCount >= 1);
        var result = await steering.SteerAsync("steer-1", "second", [new GrokImageAttachment("image/png", [1, 2, 3])], CancellationToken.None);
        result.ShouldBe(supportsImages ? GrokSteerResult.Sent : GrokSteerResult.NotSteerable);

        if (supportsImages)
        {
            await WaitUntilAsync(() => client.PromptCount >= 2);
            client.Results[1].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "second answer" }));
        }

        client.Results[0].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "first answer" }));
        await collected.WaitAsync(TimeSpan.FromSeconds(10));

        client.PromptImageCounts.ShouldBe(supportsImages ? [0, 1] : [0]);
        if (!supportsImages)
        {
            // Refused before the running turn was touched.
            client.WireOrder.ShouldBe(["prompt:first"]);
        }
    }

    [Test]
    public async Task Steer_is_still_sent_when_the_cancel_cannot_be_written()
    {
        var client = new ScriptedPromptSessionClient { FailCancel = true };
        var steering = new GrokRunSteering();
        var provider = new ScriptedGrokProvider(client);

        var collected = AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(new GrokOptions { Steering = steering }, "first"));
        await WaitUntilAsync(() => client.PromptCount >= 1);
        (await steering.SteerAsync("steer-1", "second")).ShouldBe(GrokSteerResult.Sent);
        await WaitUntilAsync(() => client.PromptCount >= 2);

        client.Results[0].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "first answer" }));
        client.Results[1].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "second answer" }));
        var observation = await collected.WaitAsync(TimeSpan.FromSeconds(10));
        observation.AssistantText.ShouldBe("second answer");
        client.PromptTexts.ShouldBe(["first", "second"]);
    }

    [Test]
    public async Task Steer_during_a_tool_call_waits_for_the_first_prompt_to_end_before_the_steered_one_runs()
    {
        var client = new ScriptedPromptSessionClient();
        var steering = new GrokRunSteering();
        var provider = new ScriptedGrokProvider(client);

        var collected = AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(new GrokOptions { Steering = steering }, "first"));
        await WaitUntilAsync(() => client.PromptCount >= 1);
        (await steering.SteerAsync("steer-1", "second")).ShouldBe(GrokSteerResult.Sent);
        await WaitUntilAsync(() => client.PromptCount >= 2);

        // The first prompt is not cancelled: it ends normally, and the steered prompt is its own turn after it.
        client.Results[0].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "first answer" }));
        await Task.Delay(50);
        collected.IsCompleted.ShouldBeFalse();
        client.Results[1].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "second answer" }));

        var observation = await collected.WaitAsync(TimeSpan.FromSeconds(10));
        observation.MessageTypes.ShouldBe(["session.started", "assistant", "terminal.completed"]);
        observation.AssistantText.ShouldBe("second answer");
    }

    [Test]
    public async Task Steer_after_the_run_has_ended_is_not_steerable_and_writes_nothing()
    {
        var client = new ScriptedPromptSessionClient();
        var steering = new GrokRunSteering();
        var provider = new ScriptedGrokProvider(client);

        var collected = AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(new GrokOptions { Steering = steering }, "first"));
        await WaitUntilAsync(() => client.PromptCount >= 1);
        client.Results[0].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "done" }));
        await collected.WaitAsync(TimeSpan.FromSeconds(10));

        (await steering.SteerAsync("late", "too late")).ShouldBe(GrokSteerResult.NotSteerable);
        client.PromptTexts.ShouldBe(["first"]);
    }

    [Test]
    public async Task Empty_steer_text_is_never_written()
    {
        var steering = new GrokRunSteering();

        (await steering.SteerAsync("empty", "   ")).ShouldBe(GrokSteerResult.NotSteerable);
    }

    [Test]
    public async Task Images_are_sent_as_inline_blocks_when_the_agent_advertises_image_prompts()
    {
        var client = new ScriptedPromptSessionClient(supportsImages: true);
        var provider = new ScriptedGrokProvider(client);
        var image = new GrokImageAttachment("image/png", [1, 2, 3]);

        var collected = AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(
            new GrokOptions { ImageAttachments = [image] },
            "describe"));
        await WaitUntilAsync(() => client.PromptCount >= 1);
        client.Results[0].SetResult(JsonSerializer.SerializeToElement(new { stopReason = "end_turn", outputText = "red" }));

        var observation = await collected.WaitAsync(TimeSpan.FromSeconds(10));
        observation.MessageTypes.ShouldContain("terminal.completed");
        client.PromptImageCounts.ShouldBe([1]);
    }

    [Test]
    public async Task Images_fail_loudly_when_the_agent_does_not_advertise_image_prompts()
    {
        var client = new ScriptedPromptSessionClient(supportsImages: false);
        var provider = new ScriptedGrokProvider(client);

        await Should.ThrowAsync<NotSupportedException>(async () =>
            await AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(
                new GrokOptions { ImageAttachments = [new GrokImageAttachment("image/png", [1])] },
                "describe")));
        client.PromptTexts.ShouldBeEmpty();
    }

    [Test]
    public void Lifecycle_message_carries_the_model_catalog_that_session_new_returned()
    {
        var response = JsonSerializer.SerializeToElement(new
        {
            sessionId = "session-9",
            models = new
            {
                currentModelId = "grok-4.7",
                availableModels = new object[]
                {
                    new { modelId = "grok-4.7", name = "Grok 4.7" },
                    new { modelId = "grok-4.6" }
                }
            }
        });

        var started = GrokAcpMessageMapper.CreateSessionLifecycleMessage(new AcpSessionHandle("session-9", false, response));

        started.Type.ShouldBe("session.started");
        started.Content.GetProperty("session_id").GetString().ShouldBe("session-9");
        started.Content.GetProperty("current_model_id").GetString().ShouldBe("grok-4.7");
        var models = started.Content.GetProperty("available_models").EnumerateArray().ToArray();
        models.Length.ShouldBe(2);
        models[0].GetProperty("model_id").GetString().ShouldBe("grok-4.7");
        models[0].GetProperty("name").GetString().ShouldBe("Grok 4.7");
        models[1].GetProperty("name").GetString().ShouldBe("grok-4.6");
    }

    [Test]
    public void Lifecycle_message_without_a_catalog_omits_the_model_fields_and_a_resume_is_session_resumed()
    {
        var resumed = GrokAcpMessageMapper.CreateSessionLifecycleMessage(new AcpSessionHandle(
            "session-9",
            true,
            JsonSerializer.SerializeToElement(new { sessionId = "session-9" })));

        resumed.Type.ShouldBe("session.resumed");
        resumed.Content.GetProperty("session_id").GetString().ShouldBe("session-9");
        resumed.Content.TryGetProperty("available_models", out _).ShouldBeFalse();
        resumed.Content.TryGetProperty("current_model_id", out _).ShouldBeFalse();
    }

    [Test]
    public async Task Resume_is_reported_as_session_resumed_when_the_agent_advertises_load_session()
    {
        var provider = new ScriptedGrokProvider(new FakeAcpSessionClient());

        var observation = await AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(
            new GrokOptions { SessionId = "session-1" },
            "hello"));

        observation.MessageTypes.ShouldBe(["session.resumed", "assistant", "terminal.completed"]);
    }

    [Test]
    public async Task Resume_is_refused_without_sending_session_load_when_the_agent_does_not_advertise_it()
    {
        var client = new FakeAcpSessionClient(advertisesLoadSession: false);
        var provider = new ScriptedGrokProvider(client);

        await Should.ThrowAsync<NotSupportedException>(async () =>
            await AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(
                new GrokOptions { SessionId = "session-9" },
                "hello")));
        client.StartSessionCalls.ShouldBe(0);
    }

    [Test]
    public async Task Prompt_rpc_error_with_http_403_becomes_terminal_failed_with_the_status_and_message()
    {
        var client = new ScriptedPromptSessionClient();
        var provider = new ScriptedGrokProvider(client);
        var collected = CollectMessagesAsync(provider.ExecuteAsync(new GrokOptions(), "hi"));
        await WaitUntilAsync(() => client.PromptCount >= 1);

        client.Results[0].SetException(new AcpRpcException(
            "session/prompt",
            "-32000",
            JsonSerializer.SerializeToElement(new { http_status = 403, message = "Forbidden: no access", error_type = "permission" }),
            "Forbidden"));

        var messages = await collected.WaitAsync(TimeSpan.FromSeconds(10));
        var failed = messages.Single(message => message.Type == "terminal.failed");
        failed.Content.GetProperty("http_status").GetInt32().ShouldBe(403);
        failed.Content.GetProperty("message").GetString().ShouldBe("Forbidden: no access");
        failed.Content.GetProperty("code").GetString().ShouldBe("-32000");
        messages.Any(message => message.Type == "terminal.completed").ShouldBeFalse();
    }

    [Test]
    public async Task User_cancel_sends_session_cancel_and_reports_the_turn_cancelled()
    {
        var client = new ScriptedPromptSessionClient();
        var provider = new ScriptedGrokProvider(client);
        using var cancellation = new CancellationTokenSource();
        var collected = CollectMessagesAsync(provider.ExecuteAsync(new GrokOptions(), "hi", cancellation.Token));
        await WaitUntilAsync(() => client.PromptCount >= 1);

        cancellation.Cancel();

        var messages = await collected.WaitAsync(TimeSpan.FromSeconds(10));
        var cancelled = messages.Single(message => message.Type == "terminal.cancelled");
        cancelled.Content.GetProperty("reason").GetString().ShouldBe(GrokAcpMessageMapper.UserCancelledReason);
        client.CancelledSessionIds.ShouldBe(["session-1"]);
    }

    [Test]
    public async Task Permission_request_is_rejected_without_a_decision_channel_and_the_rejection_is_recorded()
    {
        var run = new GrokRunState();
        var handler = GrokProvider.BuildPermissionHandler(new GrokOptions(), run);

        var decision = await handler(AcpPermissionRequest.FromParameters(PermissionParameters()), CancellationToken.None);

        decision.ShouldNotBeNull();
        decision!.SelectedOptionId.ShouldBe("reject-once");
        run.PermissionRejected.ShouldBeTrue();
    }

    [Test]
    public async Task Permission_request_passes_the_users_allow_choice_through_without_recording_a_rejection()
    {
        var run = new GrokRunState();
        var options = new GrokOptions
        {
            PermissionDecisionHandler = (_, _) => Task.FromResult<AcpPermissionDecision?>(AcpPermissionDecision.Select("allow-once"))
        };
        var handler = GrokProvider.BuildPermissionHandler(options, run);

        var decision = await handler(AcpPermissionRequest.FromParameters(PermissionParameters()), CancellationToken.None);

        decision.ShouldNotBeNull();
        decision!.SelectedOptionId.ShouldBe("allow-once");
        run.PermissionRejected.ShouldBeFalse();
    }

    [Test]
    public void Unknown_extension_notification_is_passed_through_as_session_notification()
    {
        var messages = GrokAcpMessageMapper.NormalizeNotification(new AcpNotification(
            "_x.ai/session/setup",
            JsonSerializer.SerializeToElement(new { phase = "agent_build" })));

        messages.Count.ShouldBe(1);
        messages[0].Type.ShouldBe("session.notification");
        messages[0].Content.GetProperty("method").GetString().ShouldBe("_x.ai/session/setup");
    }

    private static JsonElement PermissionParameters()
    {
        return JsonSerializer.SerializeToElement(new
        {
            sessionId = "session-1",
            toolCall = new { toolCallId = "tool-1" },
            options = new object[]
            {
                new { optionId = "allow-once", name = "Allow once", kind = "allow_once" },
                new { optionId = "reject-once", name = "Reject once", kind = "reject_once" }
            }
        });
    }

    private static async Task<List<CliMessage>> CollectMessagesAsync(IAsyncEnumerable<CliMessage> messages)
    {
        var collected = new List<CliMessage>();
        await foreach (var message in messages)
        {
            collected.Add(message);
        }

        return collected;
    }

    private static object AskParameters(bool? multiSelect)
    {
        return new
        {
            sessionId = "session-1",
            toolCallId = "tool-1",
            mode = "default",
            questions = new object[]
            {
                new
                {
                    question = "What is your favourite colour?",
                    options = new object[]
                    {
                        new { label = "Red", description = "warm" },
                        new { label = "Blue", description = "cool" }
                    },
                    multiSelect
                }
            }
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The condition was not met in time.");
            }

            await Task.Delay(5);
        }
    }

    private sealed class ScriptedGrokProvider(IAcpSessionClient sessionClient)
        : GrokProvider(new StubExecutableResolver(), new CliProcessManager(), new StubRuntimeEnvironmentResolver())
    {
        internal override IAcpSessionClient CreateSessionClient(ProcessStartContext startContext, GrokOptions options, GrokRunState run) => sessionClient;
    }

    /// <summary>A session client whose prompts finish only when the test says so, to script steering and image runs.</summary>
    private sealed class ScriptedPromptSessionClient(bool supportsImages = false) : IAcpSessionClient
    {
        private readonly Channel<AcpNotification> _pending = Channel.CreateUnbounded<AcpNotification>();

        public List<string> PromptTexts { get; } = [];

        public List<int> PromptImageCounts { get; } = [];

        public List<TaskCompletionSource<JsonElement>> Results { get; } = [];

        /// <summary>The number of prompts started so far, read under the same lock that adds them.</summary>
        public int PromptCount
        {
            get
            {
                lock (Results)
                {
                    return Results.Count;
                }
            }
        }

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<JsonElement> InitializeAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                protocolVersion = 1,
                agentInfo = new { name = "grok", version = "1.0.106" },
                agentCapabilities = new { loadSession = true, promptCapabilities = new { image = supportsImages } }
            }));
        }

        public Task<JsonElement> InvokeBootstrapMethodAsync(string method, object? parameters = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("Grok does not use bootstrap methods.");
        }

        public Task<AcpSessionHandle> StartSessionAsync(string workingDirectory, string? sessionId, string? model, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new AcpSessionHandle("session-1", false, JsonSerializer.SerializeToElement(new { sessionId = "session-1" })));
        }

        public Task<JsonElement> SetModeAsync(string sessionId, string modeId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        }

        public Task<JsonElement> SendPromptAsync(string sessionId, string prompt, CancellationToken cancellationToken = default)
        {
            return Enqueue(prompt, 0);
        }

        public Task<JsonElement> SendPromptAsync(string sessionId, string prompt, IReadOnlyList<AcpImageBlock> images, CancellationToken cancellationToken = default)
        {
            return Enqueue(prompt, images.Count);
        }

        public Task<JsonElement> SendPromptWithCompletionMarkerAsync(
            string sessionId,
            string prompt,
            IReadOnlyList<AcpImageBlock> images,
            CancellationToken cancellationToken = default)
        {
            var task = Enqueue(prompt, images.Count);

            // The marker follows the result, as the real client queues it after an answered prompt.
            _ = task.ContinueWith(
                completed =>
                {
                    if (completed.IsCompletedSuccessfully)
                    {
                        var stopReason = completed.Result.TryGetProperty("stopReason", out var value) ? value.GetString() : null;
                        _pending.Writer.TryWrite(CompletionMarkerFor(stopReason));
                    }
                },
                TaskScheduler.Default);
            return task;
        }

        public List<string> CancelledSessionIds { get; } = [];

        /// <summary>Every prompt and cancel in the order they were written, as <c>prompt:text</c> and <c>cancel</c>.</summary>
        public List<string> WireOrder { get; } = [];

        /// <summary>Makes <see cref="CancelSessionAsync"/> fail, to prove a steer is still sent without the cancel.</summary>
        public bool FailCancel { get; set; }

        public Task CancelSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            lock (Results)
            {
                WireOrder.Add("cancel");
            }

            if (FailCancel)
            {
                throw new InvalidOperationException("cancel failed");
            }

            CancelledSessionIds.Add(sessionId);
            return Task.CompletedTask;
        }

        public IAsyncEnumerable<AcpNotification> ReceiveNotificationsAsync(CancellationToken cancellationToken = default)
        {
            return _pending.Reader.ReadAllAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public string? GetDiagnosticSummary() => null;

        private Task<JsonElement> Enqueue(string prompt, int imageCount)
        {
            var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Results)
            {
                PromptTexts.Add(prompt);
                WireOrder.Add("prompt:" + prompt);
                PromptImageCounts.Add(imageCount);
                Results.Add(result);
            }

            return result.Task;
        }
    }

    /// <summary>The shared ACP contract row for grok (see AcpProviderContractTests).</summary>
    internal static AcpProviderContractRow CreateContractRow() => new GrokAcpContractRow();

    private sealed class GrokAcpContractRow : AcpProviderContractRow
    {
        public override string ProviderId => "grok";

        public override Type ProviderType => typeof(GrokProvider);

        public override string VersionFragment => "grok";

        public override IReadOnlyList<string> ExtraVersionFragments { get; } = [];

        public override string MultilineFallbackText => "Paragraph one.\n\n- item one\n- item two\n\n| Repo | Value |\n| --- | --- |\n| core | yes |";

        public override async Task<AcpPingObservation> PingWithMissingExecutableAsync()
        {
            var provider = CreateProvider(executableResolver: new MissingExecutableResolver());
            var result = await provider.PingAsync();
            return new AcpPingObservation(result.Success, result.ErrorMessage, result.Version, 0);
        }

        public override async Task<AcpPingObservation> PingAsync()
        {
            var provider = CreateProvider();
            var result = await provider.PingAsync();
            return new AcpPingObservation(result.Success, result.ErrorMessage, result.Version, provider.SessionClient!.InitializeCalls);
        }

        public override Task<AcpExecutionObservation> ExecuteWithoutNotificationsAsync(string? promptOutputText)
        {
            var provider = promptOutputText is null
                ? CreateProvider(sessionClient: new FakeAcpSessionClient(emitNotifications: false, promptStopReason: "fallback"))
                : CreateProvider(sessionClient: new FakeAcpSessionClient(emitNotifications: false, promptStopReason: "fallback", promptOutputText: promptOutputText));
            return AcpExecutionObservation.CollectAsync(provider.ExecuteAsync(new GrokOptions(), "hello"));
        }
    }

    private static TestGrokProvider CreateProvider(
        CliExecutableResolver? executableResolver = null,
        FakeAcpSessionClient? sessionClient = null)
    {
        return new TestGrokProvider(
            executableResolver ?? new StubExecutableResolver(),
            new CliProcessManager(),
            new StubRuntimeEnvironmentResolver(),
            sessionClient ?? new FakeAcpSessionClient());
    }

    private sealed class TestGrokProvider(
        CliExecutableResolver executableResolver,
        CliProcessManager processManager,
        IRuntimeEnvironmentResolver runtimeEnvironmentResolver,
        FakeAcpSessionClient sessionClient)
        : GrokProvider(executableResolver, processManager, runtimeEnvironmentResolver)
    {
        public ProcessStartContext? LastStartContext { get; private set; }

        public FakeAcpSessionClient? SessionClient { get; private set; }

        internal override IAcpSessionClient CreateSessionClient(ProcessStartContext startContext, GrokOptions options, GrokRunState run)
        {
            LastStartContext = startContext;
            SessionClient = sessionClient;
            return sessionClient;
        }
    }

    private sealed class FakeAcpSessionClient(
        bool emitNotifications = true,
        string? promptStopReason = "end_turn",
        string? promptOutputText = null,
        bool advertisesLoadSession = true) : IAcpSessionClient
    {
        private readonly Channel<AcpNotification> _pending = Channel.CreateUnbounded<AcpNotification>();

        public int InitializeCalls { get; private set; }

        public int StartSessionCalls { get; private set; }

        public int PromptCalls { get; private set; }

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<JsonElement> InitializeAsync(CancellationToken cancellationToken = default)
        {
            InitializeCalls++;
            return Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                protocolVersion = 1,
                agentInfo = new { name = "grok", version = "1.0.106" },
                isAuthenticated = true,
                agentCapabilities = new { loadSession = advertisesLoadSession },
                authMethods = Array.Empty<object>()
            }));
        }

        public Task<JsonElement> InvokeBootstrapMethodAsync(string method, object? parameters = null, CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException("Grok does not use bootstrap methods.");
        }

        public Task<AcpSessionHandle> StartSessionAsync(string workingDirectory, string? sessionId, string? model, CancellationToken cancellationToken = default)
        {
            StartSessionCalls++;
            var resolvedSessionId = sessionId ?? "session-1";
            return Task.FromResult(new AcpSessionHandle(resolvedSessionId, sessionId is not null, JsonSerializer.SerializeToElement(new { sessionId = resolvedSessionId })));
        }

        public Task<JsonElement> SetModeAsync(string sessionId, string modeId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        }

        public Task<JsonElement> SendPromptAsync(string sessionId, string prompt, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["stopReason"] = promptStopReason,
                ["outputText"] = promptOutputText ?? "pong"
            }));
        }

        public Task CancelSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<JsonElement> SendPromptWithCompletionMarkerAsync(
            string sessionId,
            string prompt,
            IReadOnlyList<AcpImageBlock> images,
            CancellationToken cancellationToken = default)
        {
            PromptCalls++;
            var result = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["stopReason"] = promptStopReason,
                ["outputText"] = promptOutputText ?? "pong"
            });

            // Updates first, then the marker, in the order the real client queues them.
            if (emitNotifications)
            {
                _pending.Writer.TryWrite(AssistantChunkFor("pong"));
            }

            _pending.Writer.TryWrite(CompletionMarkerFor(promptStopReason));
            return Task.FromResult(result);
        }

        public IAsyncEnumerable<AcpNotification> ReceiveNotificationsAsync(CancellationToken cancellationToken = default)
        {
            return _pending.Reader.ReadAllAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public string? GetDiagnosticSummary() => null;
    }

    /// <summary>The end-of-prompt marker the real session client queues after an answered prompt.</summary>
    private static AcpNotification CompletionMarkerFor(string? stopReason)
    {
        return new AcpNotification(
            "session/update",
            JsonSerializer.SerializeToElement(new
            {
                sessionId = "session-1",
                update = new { sessionUpdate = "prompt_completed", stopReason }
            }));
    }

    private static AcpNotification AssistantChunkFor(string text)
    {
        return new AcpNotification(
            "session/update",
            JsonSerializer.SerializeToElement(new
            {
                sessionId = "session-1",
                update = new
                {
                    sessionUpdate = "agent_message_chunk",
                    content = new { type = "text", text }
                }
            }));
    }

    private sealed class StubExecutableResolver : CliExecutableResolver
    {
        public override string? ResolveExecutablePath(string? executableName, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => executableName;

        public override string? ResolveFirstAvailablePath(IEnumerable<string> executableNames, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => executableNames.FirstOrDefault();
    }

    private sealed class MissingExecutableResolver : CliExecutableResolver
    {
        public override string? ResolveExecutablePath(string? executableName, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => null;

        public override string? ResolveFirstAvailablePath(IEnumerable<string> executableNames, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => null;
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
}
