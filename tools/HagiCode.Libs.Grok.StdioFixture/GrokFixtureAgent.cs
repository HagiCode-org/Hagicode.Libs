using System.Text.Json;
using System.Text.Json.Nodes;

namespace HagiCode.Libs.Grok.StdioFixture;

/// <summary>
/// Plays one scripted Grok ACP agent over stdin and stdout. Each prompt runs on its own task, so the reader keeps handling client
/// answers, <c>session/cancel</c> and steers while a prompt is open. The scenario is chosen by a marker in the prompt text:
/// <c>FORBIDDEN</c> (JSON-RPC error with http_status 403), <c>INTERNAL</c> (JSON-RPC error without a status), <c>ASK</c> (<c>_x.ai/ask_user_question</c>), <c>PERMISSION</c>
/// (<c>session/request_permission</c>), <c>UNKNOWN_EXTENSION</c> (an unrecognised <c>_x.ai/*</c> notification), <c>Count slowly</c>
/// (streamed text that a steer or a cancel ends), <c>STEERED</c> (the steered reply) and any other text (a plain reply).
/// </summary>
internal sealed class GrokFixtureAgent(bool loadSessionAdvertised)
{
    internal const string SessionId = "fixture-session-1";

    private readonly object _writeGate = new();
    private readonly Dictionary<string, TaskCompletionSource<JsonObject>> _clientAnswers = new(StringComparer.Ordinal);
    private int _agentRequestCounter;

    // Set by the open "Count slowly" prompt; a later prompt or a session/cancel ends it.
    private TaskCompletionSource<string>? _steerSignal;
    private TaskCompletionSource? _cancelSignal;

    public int Run()
    {
        while (Console.In.ReadLine() is { } line)
        {
            if (JsonNode.Parse(line) is JsonObject message)
            {
                Dispatch(message);
            }
        }

        return 0;
    }

    private void Dispatch(JsonObject message)
    {
        var method = message["method"]?.GetValue<string>();
        var id = message["id"];

        if (method is null)
        {
            // A response to a request this agent sent (an ask, a permission request).
            if (id is not null && _clientAnswers.Remove(IdKey(id), out var pending))
            {
                pending.TrySetResult(message);
            }

            return;
        }

        var parameters = message["params"] as JsonObject ?? new JsonObject();
        if (id is null)
        {
            if (method == "session/cancel")
            {
                _cancelSignal?.TrySetResult();
            }

            return;
        }

        switch (method)
        {
            case "initialize":
                Reply(id, new
                {
                    protocolVersion = 1,
                    agentInfo = new { name = "grok", version = "1.0.106-fixture" },
                    isAuthenticated = true,
                    authMethods = Array.Empty<object>(),
                    agentCapabilities = new
                    {
                        loadSession = loadSessionAdvertised,
                        promptCapabilities = new { image = true, audio = false, embeddedContext = true }
                    }
                });
                return;
            case "session/new":
                Reply(id, new { sessionId = SessionId, models = Models() });
                return;
            case "session/load":
                if (!loadSessionAdvertised)
                {
                    Error(id, -32601, "session/load is not supported by this agent.");
                    return;
                }

                // A real agent replays the stored conversation as session/update notifications before it answers
                // session/load. The replayed text must not appear as output of the resumed turn.
                EmitChunk("REPLAYED-HISTORY");
                Reply(id, new { models = Models() });
                return;
            case "session/set_model":
                Reply(id, new { });
                return;
            case "session/prompt":
                StartPrompt(id, parameters);
                return;
            default:
                Error(id, -32601, $"Method not found: {method}");
                return;
        }
    }

    private void StartPrompt(JsonNode id, JsonObject parameters)
    {
        var text = PromptText(parameters);
        var imageCount = PromptImageCount(parameters);

        if (_steerSignal is { Task.IsCompleted: false } open)
        {
            // A prompt that arrives while "Count slowly" is open is the steer: it ends the open turn, then runs itself.
            open.TrySetResult(text);
        }
        else if (text.Contains("Count slowly", StringComparison.OrdinalIgnoreCase))
        {
            _steerSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _cancelSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var steer = _steerSignal;
            var cancel = _cancelSignal;
            _ = Task.Run(() => RunCountingAsync(id, steer, cancel));
            return;
        }

        _ = Task.Run(() => RunPromptAsync(id, text, imageCount));
    }

    private async Task RunCountingAsync(JsonNode id, TaskCompletionSource<string> steer, TaskCompletionSource cancel)
    {
        EmitChunk("1");
        await Task.WhenAny(steer.Task, cancel.Task);

        // Both a steer and a user cancel end the first prompt as cancelled.
        Reply(id, new { stopReason = "cancelled" });
    }

    private async Task RunPromptAsync(JsonNode id, string text, int imageCount)
    {
        if (text.Contains("FORBIDDEN", StringComparison.Ordinal))
        {
            Error(id, -32000, "Forbidden", new
            {
                http_status = 403,
                message = "Forbidden: no access",
                error_type = "permission"
            });
            return;
        }

        if (text.Contains("INTERNAL", StringComparison.Ordinal))
        {
            Error(id, -32603, "Internal error without an http status");
            return;
        }

        if (text.Contains("ASK", StringComparison.Ordinal))
        {
            EmitChunk(await AskAsync());
            Reply(id, new { stopReason = "end_turn" });
            return;
        }

        if (text.Contains("PERMISSION", StringComparison.Ordinal))
        {
            var allowed = await RequestPermissionAsync();
            EmitChunk(allowed ? "allowed" : "rejected");
            Reply(id, new { stopReason = allowed ? "end_turn" : "cancelled" });
            return;
        }

        if (text.Contains("UNKNOWN_EXTENSION", StringComparison.Ordinal))
        {
            Notify("_x.ai/session/setup", new { method = "session/new", phase = "agent_build", sessionId = SessionId });
        }

        EmitChunk(text.Contains("STEERED", StringComparison.Ordinal)
            ? "STEERED"
            : imageCount > 0 ? $"image:{imageCount}" : "pong");
        Reply(id, new { stopReason = "end_turn", outputText = "pong" });
    }

    private async Task<string> AskAsync()
    {
        var response = await SendAgentRequestAsync("_x.ai/ask_user_question", new
        {
            sessionId = SessionId,
            toolCallId = "tool-ask",
            mode = "default",
            questions = new object[]
            {
                new
                {
                    question = "Which colour do you choose?",
                    multiSelect = false,
                    options = new object[]
                    {
                        new { label = "Red", description = "warm" },
                        new { label = "Blue", description = "cool" }
                    }
                }
            }
        });

        var result = response["result"] as JsonObject;
        if (result?["outcome"]?.GetValue<string>() != "accepted")
        {
            return "The question was cancelled.";
        }

        var answer = (result["answers"] as JsonObject)?.FirstOrDefault().Value;
        var label = answer is JsonArray labels ? labels.FirstOrDefault()?.GetValue<string>() : answer?.GetValue<string>();
        return $"You chose {label}.";
    }

    private async Task<bool> RequestPermissionAsync()
    {
        var response = await SendAgentRequestAsync("session/request_permission", new
        {
            sessionId = SessionId,
            toolCall = new { toolCallId = "tool-permission", title = "Write a file" },
            options = new object[]
            {
                new { optionId = "allow-once", name = "Allow once", kind = "allow_once" },
                new { optionId = "reject-once", name = "Reject once", kind = "reject_once" }
            }
        });

        var outcome = (response["result"] as JsonObject)?["outcome"] as JsonObject;
        return outcome?["outcome"]?.GetValue<string>() == "selected"
            && outcome["optionId"]?.GetValue<string>() == "allow-once";
    }

    private Task<JsonObject> SendAgentRequestAsync(string method, object parameters)
    {
        var requestId = $"agent-{Interlocked.Increment(ref _agentRequestCounter)}";
        var pending = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_writeGate)
        {
            _clientAnswers[IdKey(JsonValue.Create(requestId)!)] = pending;
        }

        Write(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId,
            ["method"] = method,
            ["params"] = parameters
        });
        return pending.Task;
    }

    private void EmitChunk(string text)
    {
        Notify("session/update", new
        {
            sessionId = SessionId,
            update = new
            {
                sessionUpdate = "agent_message_chunk",
                content = new { type = "text", text }
            }
        });
    }

    private void Notify(string method, object parameters)
    {
        Write(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters
        });
    }

    private void Reply(JsonNode id, object result)
    {
        Write(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(id.ToJsonString()),
            ["result"] = result
        });
    }

    private void Error(JsonNode id, int code, string message, object? data = null)
    {
        Write(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(id.ToJsonString()),
            ["error"] = new Dictionary<string, object?>
            {
                ["code"] = code,
                ["message"] = message,
                ["data"] = data
            }
        });
    }

    private void Write(Dictionary<string, object?> message)
    {
        var line = JsonSerializer.Serialize(message);
        lock (_writeGate)
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
        }
    }

    private static object Models()
    {
        return new
        {
            currentModelId = "grok-4.7",
            availableModels = new object[]
            {
                new { modelId = "grok-4.7", name = "Grok 4.7" },
                new { modelId = "grok-4.6", name = "Grok 4.6" }
            }
        };
    }

    private static string PromptText(JsonObject parameters)
    {
        if (parameters["prompt"] is not JsonArray blocks)
        {
            return string.Empty;
        }

        return string.Concat(blocks
            .OfType<JsonObject>()
            .Where(block => block["type"]?.GetValue<string>() == "text")
            .Select(block => block["text"]?.GetValue<string>() ?? string.Empty));
    }

    private static int PromptImageCount(JsonObject parameters)
    {
        return parameters["prompt"] is JsonArray blocks
            ? blocks.OfType<JsonObject>().Count(block => block["type"]?.GetValue<string>() == "image")
            : 0;
    }

    private static string IdKey(JsonNode id) => id.ToJsonString();
}
