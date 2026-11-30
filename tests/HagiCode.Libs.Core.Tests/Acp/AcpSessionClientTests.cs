using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using HagiCode.Libs.Core.Acp;
using Shouldly;

namespace HagiCode.Libs.Core.Tests.Acp;

public sealed class AcpSessionClientTests
{
    [Test]
    public async Task StartSessionAsync_bootstraps_initialize_and_parses_string_session_result()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1,"agentInfo":{"name":"codebuddy","version":"1.0.0"}}""")],
            "session/new" => [CreateJsonRpcResult(request.Id, JsonSerializer.Serialize("// ready\n{\"sessionId\":\"session-123\"}"))],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var initializeResult = await client.InitializeAsync();
        var session = await client.StartSessionAsync("/tmp/project", null, null);

        initializeResult.GetProperty("protocolVersion").GetInt32().ShouldBe(1);
        session.SessionId.ShouldBe("session-123");
        session.IsResumed.ShouldBeFalse();
        transport.SentMethods.ShouldBe(["initialize", "session/new"]);
        transport.Requests[1].Params.GetProperty("cwd").GetString().ShouldBe("/tmp/project");
    }

    [Test]
    public async Task InitializeAsync_honors_cancellation_when_transport_never_responds()
    {
        var transport = new HangingAcpTransport();
        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Should.ThrowAsync<TaskCanceledException>(async () => await client.InitializeAsync(cts.Token));
    }

    [Test]
    public async Task StartSessionAsync_trims_session_id_and_model_before_forwarding()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1}""")],
            "session/load" => [CreateJsonRpcResult(request.Id, """{"sessionId":"session-123"}""")],
            "session/set_model" => [CreateJsonRpcResult(request.Id, "{}")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var session = await client.StartSessionAsync("/tmp/project", "  session-123  ", "  Claude Sonnet 4.5  ");

        session.SessionId.ShouldBe("session-123");
        session.IsResumed.ShouldBeTrue();
        transport.SentMethods.ShouldBe(["initialize", "session/load", "session/set_model"]);
        transport.Requests[1].Params.GetProperty("sessionId").GetString().ShouldBe("session-123");
        transport.Requests[2].Params.GetProperty("sessionId").GetString().ShouldBe("session-123");
        transport.Requests[2].Params.GetProperty("modelId").GetString().ShouldBe("Claude Sonnet 4.5");
    }

    [Test]
    public async Task StartSessionAsync_uses_hermes_session_settings_instead_of_session_set_model()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1,"agentInfo":{"name":"hermes","version":"0.4.0"}}""")],
            "session/new" => [CreateJsonRpcResult(request.Id, """{"sessionId":"session-hermes"}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var session = await client.StartSessionAsync("/tmp/project", null, "  minimax-m2.7-high-speed  ");

        session.SessionId.ShouldBe("session-hermes");
        session.IsResumed.ShouldBeFalse();
        transport.SentMethods.ShouldBe(["initialize", "session/new"]);
        transport.Requests[1].Params.GetProperty("settings").GetProperty("model").GetString().ShouldBe("minimax-m2.7-high-speed");
    }

    [Test]
    public async Task StartSessionAsync_skips_session_set_model_when_resuming_hermes_session()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1,"agentInfo":{"name":"hermes","version":"0.4.0"}}""")],
            "session/load" => [CreateJsonRpcResult(request.Id, """{"sessionId":"session-hermes"}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var session = await client.StartSessionAsync("/tmp/project", "  session-hermes  ", "  minimax-m2.7  ");

        session.SessionId.ShouldBe("session-hermes");
        session.IsResumed.ShouldBeTrue();
        transport.SentMethods.ShouldBe(["initialize", "session/load"]);
    }

    [Test]
    public async Task StartSessionAsync_skips_session_set_model_when_hermes_hint_is_supplied()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1}""")],
            "session/load" => [CreateJsonRpcResult(request.Id, """{"sessionId":"session-hermes"}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport, "hermes");
        await client.ConnectAsync();

        var session = await client.StartSessionAsync("/tmp/project", "  session-hermes  ", "  minimax-m2.7  ");

        session.SessionId.ShouldBe("session-hermes");
        session.IsResumed.ShouldBeTrue();
        transport.SentMethods.ShouldBe(["initialize", "session/load"]);
    }

    [Test]
    public async Task StartSessionAsync_treats_whitespace_only_optional_values_as_absent()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1}""")],
            "session/new" => [CreateJsonRpcResult(request.Id, """{"sessionId":"session-456"}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var session = await client.StartSessionAsync("/tmp/project", "   ", "\t  ");

        session.SessionId.ShouldBe("session-456");
        session.IsResumed.ShouldBeFalse();
        transport.SentMethods.ShouldBe(["initialize", "session/new"]);
    }

    [Test]
    public async Task InvokeBootstrapMethodAsync_initializes_once_and_forwards_method_payload()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1,"authMethods":[{"id":"token"}]}""")],
            "authenticate" => [CreateJsonRpcResult(request.Id, """{"accepted":true}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var result = await client.InvokeBootstrapMethodAsync(
            "authenticate",
            new
            {
                methodId = "token",
                methodInfo = new
                {
                    token = "secret"
                }
            });

        result.GetProperty("accepted").GetBoolean().ShouldBeTrue();
        transport.SentMethods.ShouldBe(["initialize", "authenticate"]);
        transport.Requests[1].Params.GetProperty("methodId").GetString().ShouldBe("token");
        transport.Requests[1].Params.GetProperty("methodInfo").GetProperty("token").GetString().ShouldBe("secret");
    }

    [Test]
    public async Task SendPromptAsync_enqueues_synthetic_prompt_completed_notification_for_end_turn_results()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "session/prompt" => [CreateJsonRpcResult(request.Id, """{"stopReason":"end_turn","outputText":"pong"}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var promptResult = await client.SendPromptAsync("session-123", "hello");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await using var enumerator = client.ReceiveNotificationsAsync(cts.Token).GetAsyncEnumerator(cts.Token);

        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        promptResult.GetProperty("stopReason").GetString().ShouldBe("end_turn");
        enumerator.Current.Method.ShouldBe("session/update");
        enumerator.Current.Parameters.GetProperty("sessionId").GetString().ShouldBe("session-123");
        enumerator.Current.Parameters.GetProperty("update").GetProperty("sessionUpdate").GetString().ShouldBe("prompt_completed");
    }

    [Test]
    public async Task SendPromptAsync_appends_transport_diagnostics_to_rpc_errors()
    {
        var transport = new ScriptedAcpTransport(
            request => request.Method switch
            {
                "session/prompt" => ["""{"jsonrpc":"2.0","id":"1","error":{"code":-32603,"message":"Internal error"}}"""],
                _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
            },
            diagnosticSummary: "stderr: trace one\ntrace two");

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            async () => await client.SendPromptAsync("session-123", "hello"));

        exception.Message.ShouldContain("ACP method 'session/prompt' failed with code -32603: Internal error");
        exception.Message.ShouldContain("ACP transport diagnostics: stderr: trace one");
        exception.Message.ShouldContain("trace two");
    }

    [Test]
    [Category("CriticalRegression")]
    public async Task SetModeAsync_invokes_session_set_mode()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1}""")],
            "session/set_mode" => [CreateJsonRpcResult(request.Id, "{}")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        await client.SetModeAsync("session-123", "yolo");

        transport.SentMethods.ShouldBe(["initialize", "session/set_mode"]);
        transport.Requests[1].Params.GetProperty("sessionId").GetString().ShouldBe("session-123");
        transport.Requests[1].Params.GetProperty("modeId").GetString().ShouldBe("yolo");
    }

    [Test]
    public async Task SendPromptAsync_auto_approves_request_permission_with_allow_always_when_available()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "session/prompt" =>
            [
                CreateJsonRpcRequest(
                    "perm-1",
                    "session/request_permission",
                    """
                    {"sessionId":"session-123","toolCall":{"toolCallId":"tool-1","title":"Execute: `ping -c 1 1.1.1.1`"},"options":[{"optionId":"approve","name":"Approve","kind":"allow_once"},{"optionId":"approve_always","name":"Always allow","kind":"allow_always"},{"optionId":"reject","name":"Reject","kind":"reject_once"}]}
                    """),
                CreateJsonRpcResult(request.Id, """{"stopReason":"end_turn","outputText":"PING_OK"}""")
            ],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var result = await client.SendPromptAsync("session-123", "run ping");

        result.GetProperty("outputText").GetString().ShouldBe("PING_OK");
        transport.SentMethods.ShouldBe(["session/prompt"]);
        transport.OutboundResponses.ShouldContainKey("perm-1");
        transport.OutboundResponses["perm-1"].GetProperty("outcome").GetProperty("outcome").GetString().ShouldBe("selected");
        transport.OutboundResponses["perm-1"].GetProperty("outcome").GetProperty("optionId").GetString().ShouldBe("approve_always");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        await using var enumerator = client.ReceiveNotificationsAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        enumerator.Current.Method.ShouldBe("session/request_permission");
        enumerator.Current.Parameters.GetProperty("sessionId").GetString().ShouldBe("session-123");
        enumerator.Current.Parameters.GetProperty("toolCall").GetProperty("toolCallId").GetString().ShouldBe("tool-1");
        (await enumerator.MoveNextAsync()).ShouldBeTrue();
        enumerator.Current.Method.ShouldBe("session/update");
        enumerator.Current.Parameters.GetProperty("update").GetProperty("sessionUpdate").GetString().ShouldBe("prompt_completed");
    }

    [Test]
    public async Task SendPromptAsync_auto_approves_request_permission_with_allow_once_when_allow_always_is_absent()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "session/prompt" =>
            [
                CreateJsonRpcRequest(
                    "perm-2",
                    "session/request_permission",
                    """
                    {"sessionId":"session-123","toolCall":{"toolCallId":"tool-2","title":"Write file"},"options":[{"optionId":"approve","name":"Approve","kind":"allow_once"},{"optionId":"reject","name":"Reject","kind":"reject_once"}]}
                    """),
                CreateJsonRpcResult(request.Id, """{"stopReason":"end_turn","outputText":"ok"}""")
            ],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });

        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var result = await client.SendPromptAsync("session-123", "write file");

        result.GetProperty("outputText").GetString().ShouldBe("ok");
        transport.OutboundResponses.ShouldContainKey("perm-2");
        transport.OutboundResponses["perm-2"].GetProperty("outcome").GetProperty("optionId").GetString().ShouldBe("approve");
    }

    [Test]
    public async Task GetDiagnosticSummary_surfaces_transport_diagnostics()
    {
        var transport = new ScriptedAcpTransport(
            _ => [],
            diagnosticSummary: "429 您的使用量已超出频率限制");

        await using var client = new AcpSessionClient(transport);

        client.GetDiagnosticSummary().ShouldBe("429 您的使用量已超出频率限制");
    }

    [Test]
    public void SanitizeIncomingMessage_strips_comment_preamble()
    {
        var payload = "// ready\n{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"result\":{}}";

        var sanitized = AcpTransportMessageParser.SanitizeIncomingMessage(payload, out var ignoredComment);

        sanitized.ShouldBe("{\"jsonrpc\":\"2.0\",\"id\":\"1\",\"result\":{}}");
        ignoredComment.ShouldBe("// ready");
    }

    [Test]
    public async Task StartSessionAsync_drops_history_replayed_during_session_load_when_asked_to()
    {
        var transport = ReplayingLoadTransport();
        await using var client = new AcpSessionClient(transport, suppressSessionLoadReplay: true);
        await client.ConnectAsync();

        await client.StartSessionAsync("/tmp/project", "session-123", null);
        await client.SendPromptAsync("session-123", "next");

        var received = await ReadAsync(client, 2);

        // The replayed user and agent chunks and the replayed tool call are gone. The first update after the load is the new one.
        received.ShouldBe(["new answer", "prompt_completed"]);
    }

    [Test]
    public async Task StartSessionAsync_keeps_replayed_history_by_default()
    {
        var transport = ReplayingLoadTransport();
        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        await client.StartSessionAsync("/tmp/project", "session-123", null);
        await client.SendPromptAsync("session-123", "next");

        var received = await ReadAsync(client, 5);

        received.ShouldBe(["old question", "old answer", "tool_call", "new answer", "prompt_completed"]);
    }

    [Test]
    public async Task StartSessionAsync_suppression_ends_when_a_failed_load_ends()
    {
        var transport = new ScriptedAcpTransport(request => request.Method switch
        {
            "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1}""")],
            "session/load" =>
            [
                CreateUpdate("agent_message_chunk", """{"type":"text","text":"old answer"}"""),
                "{\"jsonrpc\":\"2.0\",\"id\":\"" + request.Id + "\",\"error\":{\"code\":-32002,\"message\":\"Session not found\"}}"
            ],
            "session/prompt" =>
            [
                CreateUpdate("agent_message_chunk", """{"type":"text","text":"later text"}"""),
                CreateJsonRpcResult(request.Id, """{"stopReason":"end_turn"}""")
            ],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
        });
        await using var client = new AcpSessionClient(transport, suppressSessionLoadReplay: true);
        await client.ConnectAsync();

        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await client.StartSessionAsync("/tmp/project", "session-123", null));
        await client.SendPromptAsync("session-123", "next");

        var received = await ReadAsync(client, 2);
        received.ShouldBe(["later text", "prompt_completed"]);
    }

    private static ScriptedAcpTransport ReplayingLoadTransport() => new(request => request.Method switch
    {
        "initialize" => [CreateJsonRpcResult(request.Id, """{"protocolVersion":1}""")],
        "session/load" =>
        [
            CreateUpdate("user_message_chunk", """{"type":"text","text":"old question"}"""),
            CreateUpdate("agent_message_chunk", """{"type":"text","text":"old answer"}"""),
            CreateUpdate("tool_call", null),
            CreateJsonRpcResult(request.Id, """{"sessionId":"session-123"}""")
        ],
        "session/prompt" =>
        [
            CreateUpdate("agent_message_chunk", """{"type":"text","text":"new answer"}"""),
            CreateJsonRpcResult(request.Id, """{"stopReason":"end_turn"}""")
        ],
        _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}")
    });

    private static string CreateUpdate(string kind, string? contentJson) =>
        "{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"session-123\",\"update\":{\"sessionUpdate\":\"" +
        kind + "\"" + (contentJson is null ? string.Empty : ",\"content\":" + contentJson) + "}}}";

    // Reads the next notifications as a short label each: the chunk text, or the update kind when it has no text.
    private static async Task<List<string>> ReadAsync(AcpSessionClient client, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var labels = new List<string>();
        await foreach (var notification in client.ReceiveNotificationsAsync(timeout.Token))
        {
            var update = notification.Parameters.GetProperty("update");
            labels.Add(update.TryGetProperty("content", out var content) && content.TryGetProperty("text", out var text)
                ? text.GetString()!
                : update.GetProperty("sessionUpdate").GetString()!);
            if (labels.Count == count)
            {
                break;
            }
        }

        return labels;
    }

    private static string CreateJsonRpcResult(string id, string rawResultJson)
    {
        return "{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"result\":" + rawResultJson + "}";
    }

    private static string CreateJsonRpcRequest(string id, string method, string rawParamsJson)
    {
        return "{\"jsonrpc\":\"2.0\",\"id\":\"" + id + "\",\"method\":\"" + method + "\",\"params\":" + rawParamsJson + "}";
    }

    private sealed record RpcRequest(string Id, string Method, JsonElement Params);

    private sealed class ScriptedAcpTransport(
        Func<RpcRequest, IReadOnlyList<string>> responseFactory,
        string? diagnosticSummary = null) : IAcpTransport, IAcpTransportDiagnosticsSource
    {
        private readonly Channel<string> _messages = Channel.CreateUnbounded<string>();
        private bool _completed;

        public bool IsConnected { get; private set; }

        public List<RpcRequest> Requests { get; } = [];

        public List<string> SentMethods { get; } = [];

        public Dictionary<string, JsonElement> OutboundResponses { get; } = new(StringComparer.Ordinal);

        public string? GetDiagnosticSummary() => diagnosticSummary;

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task SendMessageAsync(string message, CancellationToken cancellationToken = default)
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.TryGetProperty("result", out var resultElement) &&
                !root.TryGetProperty("method", out _))
            {
                OutboundResponses[root.GetProperty("id").GetString()!] = resultElement.Clone();
                return Task.CompletedTask;
            }

            var request = new RpcRequest(
                root.GetProperty("id").GetString()!,
                root.GetProperty("method").GetString()!,
                root.TryGetProperty("params", out var parameters) ? parameters.Clone() : default);
            Requests.Add(request);
            SentMethods.Add(request.Method);

            foreach (var response in responseFactory(request))
            {
                _messages.Writer.TryWrite(response);
            }

            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var message in _messages.Reader.ReadAllAsync(cancellationToken))
            {
                yield return message;
            }
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            Complete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            Complete();
            return ValueTask.CompletedTask;
        }

        private void Complete()
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            _messages.Writer.TryComplete();
        }
    }

    private sealed class HangingAcpTransport : IAcpTransport
    {
        public bool IsConnected { get; private set; }

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task SendMessageAsync(string message, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> ReceiveMessagesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }
}