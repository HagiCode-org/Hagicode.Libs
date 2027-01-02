using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Qwen;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

public sealed class QwenProviderTests
{
    [Test]
    public async Task ExecuteAsync_streams_tool_call_answer_and_usage()
    {
        var transport = new ScriptedQwen();
        var provider = new TestQwenProvider(transport);

        var messages = await RunAsync(provider, new QwenOptions { Model = "m", ApprovalMode = "yolo" });

        messages.Select(m => m.Type).ShouldBe(
            ["session.started", "reasoning", "tool.call", "tool.completed", "assistant", "terminal.completed"]);
        messages[3].Content.GetProperty("tool_name").GetString().ShouldBe("run_shell_command");
        messages[3].Content.GetProperty("text").GetString().ShouldBe("hi");
        messages[^1].Content.GetProperty("text").GetString().ShouldBe("done");
        messages[^1].Content.GetProperty("usage").GetProperty("input_tokens").GetInt64().ShouldBe(7);
        provider.StartContext!.Arguments.ShouldBe(["--acp", "--model", "m", "--approval-mode", "yolo"]);
    }

    [Test]
    public async Task Question_is_published_and_answered_by_field_position()
    {
        var transport = new ScriptedQwen { AskQuestion = true };
        var options = new QwenOptions
        {
            UserInputHandler = (request, _) => Task.FromResult<QwenUserInputResponse?>(new(
                new Dictionary<string, IReadOnlyList<string>>
                {
                    [request.Questions[0].Question] = ["Blue"],
                    [request.Questions[1].Question] = ["Cat", "Dog"],
                })),
        };

        var messages = await RunAsync(new TestQwenProvider(transport), options);

        var published = messages.Single(m => m.Type == QwenUserInputRequest.MessageType);
        QwenUserInputRequest.TryFromCliMessage(published, out var question).ShouldBeTrue();
        question.Questions[0].Question.ShouldBe("Which color?");
        question.Questions[0].Options[0].ShouldBe(new QwenUserQuestionOption("Blue", "like the sky"));
        question.Questions[1].MultiSelect.ShouldBeTrue();
        var content = transport.ElicitationAnswer!["content"]!;
        content["q0"]!.GetValue<string>().ShouldBe("Blue");
        content["q1"]!.AsArray().Count.ShouldBe(2);
    }

    [Test]
    public async Task Steer_is_delivered_when_the_agent_drains_the_queue()
    {
        var transport = new ScriptedQwen { Drain = true };
        var steering = new QwenRunSteering();
        var outcomes = new List<QwenSteerOutcome>();
        steering.OutcomeObserved += (_, e) => outcomes.Add(e.Outcome);
        (await steering.SteerAsync("early", "x")).ShouldBe(QwenSteerResult.NotSteerable);
        transport.BeforeDrain = async () => (await steering.SteerAsync("s1", "also this")).ShouldBe(QwenSteerResult.Sent);

        await RunAsync(new TestQwenProvider(transport), new QwenOptions { Steering = steering });

        transport.DrainAnswer!["messages"]![0]!.GetValue<string>().ShouldBe("also this");
        transport.DrainAnswer!.AsObject().ContainsKey("items").ShouldBeFalse();
        outcomes.ShouldBe([QwenSteerOutcome.Consumed]);
    }

    [Test]
    public async Task Unknown_session_is_restarted()
    {
        var messages = await RunAsync(new TestQwenProvider(new ScriptedQwen()), new QwenOptions { SessionId = "gone" });

        messages[0].Content.GetProperty("restarted").GetBoolean().ShouldBeTrue();
    }

    [Test]
    public async Task Images_are_sent_as_prompt_blocks_after_the_text()
    {
        var transport = new ScriptedQwen { AcceptsImages = true };

        await RunAsync(new TestQwenProvider(transport), new QwenOptions { Images = [new AcpImageBlock("image/png", "aGk=")] });

        var blocks = transport.Prompt!.AsArray();
        blocks.Count.ShouldBe(2);
        blocks[1]!["type"]!.GetValue<string>().ShouldBe("image");
        blocks[1]!["mimeType"]!.GetValue<string>().ShouldBe("image/png");
        blocks[1]!["data"]!.GetValue<string>().ShouldBe("aGk=");
    }

    [Test]
    public async Task Images_fail_the_run_when_the_agent_does_not_advertise_them()
    {
        var options = new QwenOptions { Images = [new AcpImageBlock("image/png", "aGk=")] };

        await Should.ThrowAsync<InvalidOperationException>(() => RunAsync(new TestQwenProvider(new ScriptedQwen()), options));
    }

    [Test]
    public async Task Reasoning_effort_is_set_on_the_session_before_the_prompt()
    {
        var transport = new ScriptedQwen();

        await RunAsync(new TestQwenProvider(transport), new QwenOptions { ReasoningEffort = "high" });

        transport.ConfigOption!["sessionId"]!.GetValue<string>().ShouldBe("s");
        transport.ConfigOption["configId"]!.GetValue<string>().ShouldBe("reasoning_effort");
        transport.ConfigOption["value"]!.GetValue<string>().ShouldBe("high");
    }

    [Test]
    public async Task Reasoning_effort_the_model_cannot_take_fails_the_run()
    {
        var transport = new ScriptedQwen { RejectsReasoning = true };

        var failure = await Should.ThrowAsync<InvalidOperationException>(
            () => RunAsync(new TestQwenProvider(transport), new QwenOptions { ReasoningEffort = "high" }));

        failure.Message.ShouldContain("reasoning level 'high'");
        transport.Prompt.ShouldBeNull();
    }

    [Test]
    public async Task A_session_on_another_model_is_switched_to_the_requested_one()
    {
        var transport = new ScriptedQwen
        {
            ModelOption = """{"id":"model","currentValue":"old(openai)","options":[{"value":"old(openai)"},{"value":"new(openai)"}]}""",
        };

        await RunAsync(new TestQwenProvider(transport), new QwenOptions { Model = "new" });

        transport.ConfigOption!["configId"]!.GetValue<string>().ShouldBe("model");
        transport.ConfigOption!["value"]!.GetValue<string>().ShouldBe("new(openai)");
    }

    [Test]
    public async Task A_required_model_that_is_not_registered_fails_the_run()
    {
        var transport = new ScriptedQwen
        {
            ModelOption = """{"id":"model","currentValue":"$runtime|openai|new(openai)","options":[{"value":"$runtime|openai|new(openai)"}]}""",
        };

        var failure = await Should.ThrowAsync<InvalidOperationException>(
            () => RunAsync(new TestQwenProvider(transport), new QwenOptions { Model = "new", RequireRegisteredModel = true }));

        failure.Message.ShouldContain("no model 'new'");
        transport.Prompt.ShouldBeNull();
    }

    private static async Task<List<CliMessage>> RunAsync(QwenProvider provider, QwenOptions options)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var messages = new List<CliMessage>();
        await foreach (var message in provider.ExecuteAsync(options with { ExecutablePath = "qwen-test" }, "hello", timeout.Token))
        {
            messages.Add(message);
        }

        return messages;
    }

    private sealed class TestQwenProvider(ScriptedQwen transport)
        : QwenProvider(new CliExecutableResolver(), new CliProcessManager())
    {
        public ProcessStartContext? StartContext { get; private set; }

        protected override IAcpTransport CreateAcpTransport(ProcessStartContext startContext)
        {
            StartContext = startContext;
            return transport;
        }
    }

    /// <summary>Answers the provider with frames in the shape recorded from Qwen Code 0.36.1.</summary>
    private sealed class ScriptedQwen : IAcpTransport
    {
        private readonly Channel<string> _frames = Channel.CreateUnbounded<string>();
        private readonly Dictionary<int, TaskCompletionSource<JsonNode>> _replies = [];

        public bool AcceptsImages { get; init; }

        public JsonNode? Prompt { get; private set; }

        public bool RejectsReasoning { get; init; }

        public JsonNode? ConfigOption { get; private set; }

        /// <summary>The model option of the session the agent reports, as JSON, or null for a session without one.</summary>
        public string? ModelOption { get; init; }

        public bool AskQuestion { get; init; }

        public bool Drain { get; init; }

        public Func<Task>? BeforeDrain { get; set; }

        public JsonNode? ElicitationAnswer { get; private set; }

        public JsonNode? DrainAnswer { get; private set; }

        public bool IsConnected { get; private set; }

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            _frames.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => new(DisconnectAsync());

        public IAsyncEnumerable<string> ReceiveMessagesAsync(CancellationToken cancellationToken = default) =>
            _frames.Reader.ReadAllAsync(cancellationToken);

        public Task SendMessageAsync(string message, CancellationToken cancellationToken = default)
        {
            var frame = JsonNode.Parse(message)!;
            var method = frame["method"]?.GetValue<string>();
            var id = frame["id"];
            if (method is null)
            {
                _replies[id!.GetValue<int>()].SetResult(frame["result"]!.DeepClone());
                return Task.CompletedTask;
            }

            switch (method)
            {
                case "initialize":
                    Reply(id!, JsonSerializer.Serialize(new
                    {
                        protocolVersion = 1,
                        agentInfo = new { version = "0.36.1" },
                        agentCapabilities = new { promptCapabilities = new { image = AcceptsImages } },
                    }));
                    break;
                case "session/new":
                    Reply(id!, ModelOption is null ? """{"sessionId":"s"}""" : $$"""{"sessionId":"s","configOptions":[{{ModelOption}}]}""");
                    break;
                case "session/resume":
                    Send(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id!.GetValue<int>(), error = new { code = -32002, message = "Resource not found" } }));
                    break;
                case "session/set_config_option":
                    ConfigOption = frame["params"]!.DeepClone();
                    if (RejectsReasoning)
                    {
                        Send(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = id!.GetValue<int>(), error = new { code = -32602, message = "Reasoning is not supported by the current model" } }));
                    }
                    else
                    {
                        Reply(id!, """{"configOptions":[]}""");
                    }

                    break;
                case "session/prompt":
                    Prompt = frame["params"]!["prompt"]!.DeepClone();
                    _ = RunTurnAsync(id!.DeepClone());
                    break;
            }

            return Task.CompletedTask;
        }

        private async Task RunTurnAsync(JsonNode promptId)
        {
            Update("""{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"hmm"}}""");
            Update("""{"sessionUpdate":"tool_call","toolCallId":"c1","status":"pending","title":"Shell","kind":"execute","_meta":{"toolName":"run_shell_command"}}""");
            Update("""{"sessionUpdate":"tool_call_update","toolCallId":"c1","_meta":{"toolLifecycle":{"phase":"started"}}}""");
            Update("""{"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed","content":[{"type":"content","content":{"type":"text","text":"hi"}}]}""");

            if (AskQuestion)
            {
                ElicitationAnswer = await RequestAsync(100, "elicitation/create", """
                    {"mode":"form","sessionId":"s","message":"q","requestedSchema":{"type":"object","properties":{
                    "q0":{"type":"string","title":"Color","description":"Which color?\nBlue: like the sky","oneOf":[{"const":"Blue","title":"Blue"}]},
                    "q1":{"type":"array","title":"Pets","description":"Which pets?","items":{"anyOf":[{"const":"Cat","title":"Cat"},{"const":"Dog","title":"Dog"}]}}}}}
                    """);
            }

            if (Drain)
            {
                await BeforeDrain!();
                DrainAnswer = await RequestAsync(101, "craft/drainMidTurnQueue", """{"sessionId":"s"}""");
            }

            Update("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":""},"_meta":{"usage":{"inputTokens":7}}}""");
            Update("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"done"}}""");
            Reply(promptId, """{"stopReason":"end_turn"}""");
        }

        private Task<JsonNode> RequestAsync(int id, string method, string parameters)
        {
            var reply = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
            _replies[id] = reply;
            Send(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = JsonNode.Parse(parameters) }));
            return reply.Task;
        }

        private void Update(string update) =>
            Send(JsonSerializer.Serialize(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId = "s", update = JsonNode.Parse(update) } }));

        private void Reply(JsonNode id, string result) =>
            Send(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result = JsonNode.Parse(result) }));

        private void Send(string frame) => _frames.Writer.TryWrite(frame);
    }
}
