using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using HagiCode.Libs.Core.Acp;
using Shouldly;

namespace HagiCode.Libs.Core.Tests.Acp;

// The ACP client surface that the OpenCode provider relies on: config options, extension requests, the opt-in elicitation form and
// the handshake capabilities that switch it on. The default handshake of the other providers must stay as it was.
public sealed class AcpOpenCodeContractTests
{
    [Test]
    public async Task SetConfigOptionAsync_sends_the_config_id_and_value_and_returns_the_agent_result()
    {
        var transport = new ScriptedTransport(request => request.Method switch
        {
            "session/set_config_option" => [Result(request.Id, """{"configOptions":[{"id":"model"}]}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}"),
        });
        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var result = await client.SetConfigOptionAsync("session-1", "model", "opencode/big-pickle");

        result.GetProperty("configOptions")[0].GetProperty("id").GetString().ShouldBe("model");
        var request = transport.Requests.Single();
        request.Method.ShouldBe("session/set_config_option");
        request.Params.GetProperty("sessionId").GetString().ShouldBe("session-1");
        request.Params.GetProperty("configId").GetString().ShouldBe("model");
        request.Params.GetProperty("value").GetString().ShouldBe("opencode/big-pickle");
    }

    [Test]
    public async Task SetConfigOptionAsync_surfaces_an_invalid_params_rejection_with_its_code_and_reason()
    {
        var transport = new ScriptedTransport(request => request.Method switch
        {
            "session/set_config_option" => [Error(request.Id, -32602, "model not found: unknown/model")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}"),
        });
        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            client.SetConfigOptionAsync("session-1", "model", "unknown/model"));

        error.Message.ShouldContain("-32602");
        error.Message.ShouldContain("model not found: unknown/model");
    }

    [Test]
    public async Task InvokeExtensionRequestAsync_sends_the_underscore_method_exactly_as_given()
    {
        var transport = new ScriptedTransport(request => request.Method switch
        {
            "_session/steering" => [Result(request.Id, """{"outcome":"injected"}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}"),
        });
        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        var result = await client.InvokeExtensionRequestAsync("_session/steering", new { sessionId = "session-1" });

        result.GetProperty("outcome").GetString().ShouldBe("injected");
        transport.Requests.Single().Method.ShouldBe("_session/steering");
    }

    [Test]
    public async Task InvokeExtensionRequestAsync_rejects_a_method_without_the_underscore_prefix()
    {
        var transport = new ScriptedTransport(_ => []);
        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        await Should.ThrowAsync<ArgumentException>(() => client.InvokeExtensionRequestAsync("session/steering"));
        transport.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task Handshake_advertises_the_form_elicitation_and_drops_file_system_when_both_are_asked_for()
    {
        var transport = new ScriptedTransport(request => request.Method switch
        {
            "initialize" => [Result(request.Id, """{"protocolVersion":1}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}"),
        });
        await using var client = new AcpSessionClient(transport, "opencode", advertiseFileSystem: false, offerElicitationForm: true);
        await client.ConnectAsync();

        await client.InitializeAsync();

        var capabilities = transport.Requests.Single().Params.GetProperty("clientCapabilities");
        capabilities.TryGetProperty("fs", out _).ShouldBeFalse();
        capabilities.GetProperty("elicitation").TryGetProperty("form", out _).ShouldBeTrue();
    }

    [Test]
    public async Task Handshake_without_the_options_keeps_the_file_system_capability_and_no_elicitation()
    {
        var transport = new ScriptedTransport(request => request.Method switch
        {
            "initialize" => [Result(request.Id, """{"protocolVersion":1}""")],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}"),
        });
        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        await client.InitializeAsync();

        var capabilities = transport.Requests.Single().Params.GetProperty("clientCapabilities");
        capabilities.GetProperty("fs").GetProperty("readTextFile").GetBoolean().ShouldBeTrue();
        capabilities.TryGetProperty("elicitation", out _).ShouldBeFalse();
    }

    [Test]
    public async Task Elicitation_request_is_answered_with_the_accepted_content()
    {
        AcpElicitationRequest? seen = null;
        var transport = PromptWithElicitation();
        await using var client = new AcpSessionClient(
            transport,
            elicitationRequestHandler: (request, _) =>
            {
                seen = request;
                var content = new Dictionary<string, object?>(StringComparer.Ordinal) { ["q0"] = "blue" };
                return Task.FromResult<AcpElicitationDecision?>(AcpElicitationDecision.Accept(content));
            });
        await client.ConnectAsync();

        await client.SendRequestAsync("session/prompt", new { sessionId = "session-1" });
        var response = await WaitForResponseAsync(transport, "elicit-1");

        seen.ShouldNotBeNull();
        seen!.RequestId.ShouldBe("elicit-1");
        seen.ToolCallId.ShouldBe("question-1");
        response.GetProperty("action").GetString().ShouldBe("accept");
        response.GetProperty("content").GetProperty("q0").GetString().ShouldBe("blue");
    }

    [Test]
    public async Task Elicitation_request_declined_by_the_handler_is_answered_with_decline()
    {
        var transport = PromptWithElicitation();
        await using var client = new AcpSessionClient(
            transport,
            elicitationRequestHandler: (_, _) => Task.FromResult<AcpElicitationDecision?>(AcpElicitationDecision.Declined));
        await client.ConnectAsync();

        await client.SendRequestAsync("session/prompt", new { sessionId = "session-1" });
        var response = await WaitForResponseAsync(transport, "elicit-1");

        response.GetProperty("action").GetString().ShouldBe("decline");
    }

    [Test]
    public async Task Elicitation_request_without_a_handler_is_declined_at_once()
    {
        var transport = PromptWithElicitation();
        await using var client = new AcpSessionClient(transport);
        await client.ConnectAsync();

        await client.SendRequestAsync("session/prompt", new { sessionId = "session-1" });
        var response = await WaitForResponseAsync(transport, "elicit-1");

        response.GetProperty("action").GetString().ShouldBe("decline");
    }

    [Test]
    public async Task Elicitation_handler_that_throws_is_answered_with_decline()
    {
        var transport = PromptWithElicitation();
        await using var client = new AcpSessionClient(
            transport,
            elicitationRequestHandler: (_, _) => throw new InvalidOperationException("handler failed"));
        await client.ConnectAsync();

        await client.SendRequestAsync("session/prompt", new { sessionId = "session-1" });
        var response = await WaitForResponseAsync(transport, "elicit-1");

        response.GetProperty("action").GetString().ShouldBe("decline");
    }

    private static ScriptedTransport PromptWithElicitation()
    {
        return new ScriptedTransport(request => request.Method switch
        {
            "session/prompt" =>
            [
                """{"jsonrpc":"2.0","id":"elicit-1","method":"elicitation/create","params":{"sessionId":"session-1","toolCallId":"question-1","message":"Pick a colour","requestedSchema":{"type":"object","properties":{"q0":{"type":"string","title":"Colour","description":"Which colour?","oneOf":[{"const":"blue","title":"Blue"}]}}}}}""",
                Result(request.Id, """{"stopReason":"end_turn"}"""),
            ],
            _ => throw new InvalidOperationException($"Unexpected ACP method: {request.Method}"),
        });
    }

    private static async Task<JsonElement> WaitForResponseAsync(ScriptedTransport transport, string requestId)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!transport.OutboundResponses.ContainsKey(requestId))
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"No response was sent for '{requestId}'.");
            }

            await Task.Delay(10);
        }

        return transport.OutboundResponses[requestId];
    }

    private static string Result(string id, string resultJson) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":\"{id}\",\"result\":{resultJson}}}";

    private static string Error(string id, int code, string message) =>
        $"{{\"jsonrpc\":\"2.0\",\"id\":\"{id}\",\"error\":{{\"code\":{code},\"message\":\"{message}\"}}}}";

    private sealed record RpcRequest(string Id, string Method, JsonElement Params);

    private sealed class ScriptedTransport(Func<RpcRequest, IReadOnlyList<string>> responseFactory) : IAcpTransport
    {
        private readonly Channel<string> _messages = Channel.CreateUnbounded<string>();

        public bool IsConnected { get; private set; }

        public List<RpcRequest> Requests { get; } = [];

        public Dictionary<string, JsonElement> OutboundResponses { get; } = new(StringComparer.Ordinal);

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task SendMessageAsync(string message, CancellationToken cancellationToken = default)
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.TryGetProperty("result", out var resultElement) && !root.TryGetProperty("method", out _))
            {
                OutboundResponses[root.GetProperty("id").GetString()!] = resultElement.Clone();
                return Task.CompletedTask;
            }

            if (root.TryGetProperty("error", out _) && !root.TryGetProperty("method", out _))
            {
                return Task.CompletedTask;
            }

            var request = new RpcRequest(
                root.GetProperty("id").GetString()!,
                root.GetProperty("method").GetString()!,
                root.TryGetProperty("params", out var parameters) ? parameters.Clone() : default);
            Requests.Add(request);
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
            _messages.Writer.TryComplete();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            _messages.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
