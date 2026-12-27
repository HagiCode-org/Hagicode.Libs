using System.Text.Json;
using System.Text.Json.Nodes;

namespace HagiCode.Libs.OpenCode.StdioFixture;

/// <summary>
/// Plays one scripted OpenCode ACP agent over stdin and stdout. Requests are answered in the order they arrive. A prompt that waits for
/// the client (a permission answer, a question answer, a steer, a cancel) keeps reading stdin, so the client's answers are handled
/// while the prompt is open, the same way the real process reads them.
/// </summary>
internal sealed class FixtureAgent
{
    internal const string KnownSessionId = "known-session";
    internal const string NewSessionId = "session-new-1";

    private readonly string _scenario;
    private readonly Dictionary<string, JsonNode?> _responses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _selected = new(StringComparer.Ordinal)
    {
        ["model"] = "opencode/big-pickle",
        ["thought_level"] = "medium",
        ["mode"] = "build",
    };
    private readonly object _writeGate = new();
    private string _sessionId = NewSessionId;
    private bool _cancelled;
    private bool _steerAnswered;
    private string _lastSteerText = string.Empty;
    private string _lastSteerId = string.Empty;
    private int _lastSteerImageCount;
    private int _requestCounter;

    public FixtureAgent(string scenario)
    {
        _scenario = scenario;
    }

    /// <summary>
    /// Reads and dispatches messages until stdin closes.
    /// </summary>
    public int Run()
    {
        WaitUntil(static () => false);
        return 0;
    }

    private void WaitUntil(Func<bool> condition)
    {
        while (!condition())
        {
            var line = Console.In.ReadLine();
            if (line is null)
            {
                return;
            }

            if (JsonNode.Parse(line) is JsonObject message)
            {
                Dispatch(message);
            }
        }
    }

    private JsonNode? WaitForResponse(string requestId)
    {
        WaitUntil(() => _responses.ContainsKey(Key(requestId)));
        if (!_responses.TryGetValue(Key(requestId), out var response))
        {
            // Stdin closed before the client answered: the turn cannot finish, so the process ends.
            Environment.Exit(0);
        }

        _responses.Remove(Key(requestId));
        return response;
    }

    private void Dispatch(JsonObject message)
    {
        var method = message["method"]?.GetValue<string>();
        var id = message["id"];
        if (method is not null && id is not null)
        {
            HandleRequest(id.DeepClone(), method, message["params"] as JsonObject);
            return;
        }

        if (method is not null)
        {
            HandleNotification(method);
            return;
        }

        if (id is not null)
        {
            _responses[id.ToJsonString()] = message["result"] ?? message["error"];
        }
    }

    private void HandleNotification(string method)
    {
        if (string.Equals(method, "session/cancel", StringComparison.Ordinal))
        {
            _cancelled = true;
        }
    }

    private void HandleRequest(JsonNode id, string method, JsonObject? parameters)
    {
        switch (method)
        {
            case "initialize":
                if (_scenario == "silent")
                {
                    // A process that never answers the handshake: the provider must fail at the handshake stage.
                    Thread.Sleep(Timeout.Infinite);
                }

                Respond(id, InitializeResult());
                break;
            case "session/new":
                NewSession(id);
                break;
            case "session/resume":
                ResumeSession(id, parameters);
                break;
            case "session/set_config_option":
                SetConfigOption(id, parameters);
                break;
            case "session/prompt":
                Prompt(id, parameters);
                break;
            case "_session/steering":
                Steer(id, parameters);
                break;
            default:
                RespondError(id, -32601, $"Method not found: {method}");
                break;
        }
    }

    private JsonObject InitializeResult()
    {
        var supportsImages = _scenario is "images" or "images-rejected" or "steer-images" or "steer-images-rejected";
        return new JsonObject
        {
            ["protocolVersion"] = 1,
            ["agentCapabilities"] = new JsonObject
            {
                ["loadSession"] = false,
                ["promptCapabilities"] = new JsonObject { ["image"] = supportsImages },
            },
            ["agentInfo"] = new JsonObject { ["name"] = "opencode", ["version"] = "2.4.2" },
            ["authMethods"] = new JsonArray(new JsonObject { ["id"] = "opencode-login", ["name"] = "Log in with OpenCode" }),
        };
    }

    private void NewSession(JsonNode id)
    {
        _sessionId = NewSessionId;
        Respond(id, new JsonObject
        {
            ["sessionId"] = _sessionId,
            ["configOptions"] = ConfigOptions(),
        });

        if (_scenario == "probe")
        {
            // The model list arrives as an update after the session is created, as the probe expects.
            Notify("session/update", new JsonObject
            {
                ["sessionId"] = _sessionId,
                ["update"] = new JsonObject
                {
                    ["sessionUpdate"] = "config_option_update",
                    ["configOptions"] = ConfigOptions(),
                },
            });
        }
    }

    private void ResumeSession(JsonNode id, JsonObject? parameters)
    {
        var requested = parameters?["sessionId"]?.GetValue<string>();
        if (!string.Equals(requested, KnownSessionId, StringComparison.Ordinal))
        {
            RespondError(id, -32602, $"Session not found: {requested}");
            return;
        }

        _sessionId = KnownSessionId;
        Respond(id, new JsonObject { ["configOptions"] = ConfigOptions() });
    }

    private void SetConfigOption(JsonNode id, JsonObject? parameters)
    {
        var configId = parameters?["configId"]?.GetValue<string>() ?? string.Empty;
        var value = parameters?["value"]?.GetValue<string>() ?? string.Empty;
        if (string.Equals(configId, "model", StringComparison.Ordinal) && !ModelValues().Contains(value))
        {
            RespondError(id, -32602, $"model not found: {value}");
            return;
        }

        _selected[configId] = value;
        Respond(id, new JsonObject { ["configOptions"] = ConfigOptions() });
    }

    private void Prompt(JsonNode id, JsonObject? parameters)
    {
        var blocks = parameters?["prompt"] as JsonArray ?? new JsonArray();
        var text = string.Concat(blocks
            .OfType<JsonObject>()
            .Where(static block => block["type"]?.GetValue<string>() == "text")
            .Select(static block => block["text"]?.GetValue<string>() ?? string.Empty));
        var imageCount = blocks.OfType<JsonObject>().Count(static block => block["type"]?.GetValue<string>() == "image");

        if (imageCount > 0 && _scenario == "images-rejected")
        {
            RespondError(id, -32602, "image input is not supported by this model");
            return;
        }

        var summary = $"session={_sessionId};model={_selected["model"]};mode={_selected["mode"]};effort={_selected["thought_level"]};images={imageCount};text={text}";
        switch (_scenario)
        {
            case "tool":
                PromptWithTool(id);
                break;
            case "permission":
                PromptWithPermission(id);
                break;
            case "question-single":
                PromptWithQuestion(id, multiSelect: false);
                break;
            case "question-multi":
                PromptWithQuestion(id, multiSelect: true);
                break;
            case "steer":
            case "steer-no-turn":
            case "steer-prompt-required":
            case "steer-images":
            case "steer-images-rejected":
                PromptWithSteer(id);
                break;
            case "cancel":
                PromptWithCancel(id);
                break;
            case "exit":
                AgentMessage("partial answer");
                Environment.Exit(7);
                break;
            case "subagent":
            case "subagent-hang":
                PromptWithSubagent(id);
                break;
            default:
                AgentMessage("Hello ");
                AgentMessage(summary);
                Respond(id, PromptResult("end_turn"));
                break;
        }
    }

    private void PromptWithTool(JsonNode id)
    {
        Update(new JsonObject
        {
            ["sessionUpdate"] = "agent_thought_chunk",
            ["content"] = TextBlock("reading the file"),
        });
        Update(new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = "call-1",
            ["title"] = "read",
            ["kind"] = "read",
            ["status"] = "pending",
            ["rawInput"] = new JsonObject { ["filePath"] = "notes.txt" },
        });
        Update(new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = "call-1",
            ["status"] = "completed",
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "content",
                ["content"] = TextBlock("file contents"),
            }),
        });
        AgentMessage("done");
        Respond(id, PromptResult("end_turn"));
    }

    private void PromptWithPermission(JsonNode id)
    {
        var requestId = NextRequestId("perm");
        Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId,
            ["method"] = "session/request_permission",
            ["params"] = new JsonObject
            {
                ["sessionId"] = _sessionId,
                ["toolCall"] = new JsonObject { ["toolCallId"] = "call-2", ["title"] = "bash", ["kind"] = "execute" },
                ["options"] = new JsonArray(
                    new JsonObject { ["optionId"] = "once", ["name"] = "Allow once", ["kind"] = "allow_once" },
                    new JsonObject { ["optionId"] = "always", ["name"] = "Always allow", ["kind"] = "allow_always" },
                    new JsonObject { ["optionId"] = "reject", ["name"] = "Reject", ["kind"] = "reject_once" }),
            },
        });

        var answer = WaitForResponse(requestId);
        var outcome = answer?["outcome"];
        var decided = outcome?["optionId"]?.GetValue<string>() ?? outcome?["outcome"]?.GetValue<string>() ?? "none";
        AgentMessage($"permission={decided}");
        Respond(id, PromptResult("end_turn"));
    }

    private void PromptWithQuestion(JsonNode id, bool multiSelect)
    {
        var requestId = NextRequestId("question");
        var field = multiSelect
            ? new JsonObject
            {
                ["type"] = "array",
                ["title"] = "Colours",
                ["description"] = "Which colours?",
                ["items"] = new JsonObject
                {
                    ["anyOf"] = new JsonArray(
                        new JsonObject { ["const"] = "blue", ["title"] = "Blue", ["description"] = "Calm" },
                        new JsonObject { ["const"] = "red", ["title"] = "Red", ["description"] = "Warm" }),
                },
            }
            : new JsonObject
            {
                ["type"] = "string",
                ["title"] = "Colour",
                ["description"] = "Which colour?",
                ["oneOf"] = new JsonArray(
                    new JsonObject { ["const"] = "blue", ["title"] = "Blue", ["description"] = "Calm" },
                    new JsonObject { ["const"] = "red", ["title"] = "Red", ["description"] = "Warm" }),
            };
        Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId,
            ["method"] = "elicitation/create",
            ["params"] = new JsonObject
            {
                ["sessionId"] = _sessionId,
                ["toolCallId"] = "question-1",
                ["message"] = "Pick a colour",
                ["requestedSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["q0"] = field,
                        ["q0_custom"] = new JsonObject { ["type"] = "string", ["title"] = "Other" },
                    },
                },
            },
        });

        var answer = WaitForResponse(requestId);
        var action = answer?["action"]?.GetValue<string>();
        if (!string.Equals(action, "accept", StringComparison.Ordinal))
        {
            // OpenCode fails the question tool when the form is declined, and the prompt ends as cancelled.
            Update(new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update",
                ["toolCallId"] = "question-1",
                ["status"] = "failed",
                ["rawOutput"] = "The user dismissed this question",
            });
            Respond(id, PromptResult("cancelled"));
            return;
        }

        var content = answer?["content"]?["q0"];
        var value = content is JsonArray list
            ? string.Join(",", list.Select(static item => item?.GetValue<string>()))
            : content?.GetValue<string>();
        AgentMessage($"answer={value}");
        Respond(id, PromptResult("end_turn"));
    }

    private void PromptWithSteer(JsonNode id)
    {
        AgentMessage("Working");
        WaitUntil(() => _steerAnswered);
        // A real turn keeps running after an injected steer. Ending it at once races the client reading the steer's answer.
        Thread.Sleep(200);
        AgentMessage($"steered={_lastSteerText};id={_lastSteerId};steerImages={_lastSteerImageCount}");
        Respond(id, PromptResult("end_turn"));
    }

    private void PromptWithCancel(JsonNode id)
    {
        Update(new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = "call-3",
            ["title"] = "bash",
            ["kind"] = "execute",
            ["status"] = "in_progress",
            ["rawInput"] = new JsonObject { ["command"] = "sleep 600" },
        });
        WaitUntil(() => _cancelled);
        Update(new JsonObject
        {
            ["sessionUpdate"] = "tool_call_update",
            ["toolCallId"] = "call-3",
            ["status"] = "failed",
            ["rawOutput"] = "Command interrupted by the user",
        });
        Respond(id, PromptResult("cancelled"));
    }

    private void PromptWithSubagent(JsonNode id)
    {
        Update(new JsonObject
        {
            ["sessionUpdate"] = "tool_call",
            ["toolCallId"] = "task-1",
            ["title"] = "subagent",
            ["kind"] = "other",
            ["status"] = "in_progress",
            ["rawInput"] = new JsonObject { ["subagent_type"] = "explore", ["description"] = "scan repo" },
            ["rawOutput"] = new JsonObject { ["metadata"] = new JsonObject { ["sessionID"] = "child-1" } },
        });
        Update(new JsonObject
        {
            ["sessionUpdate"] = "agent_thought_chunk",
            ["content"] = TextBlock("scanning"),
            ["_meta"] = ChildMeta("child-1", "scan repo"),
        });
        AgentMessage("Delegated.");
        Respond(id, PromptResult("end_turn"));

        // The child's result reaches the prompted session after the prompt answered, with no new prompt.
        if (_scenario == "subagent-hang")
        {
            // The child never reports back: the turn must end at the wait timeout with the item stopped.
            return;
        }

        Thread.Sleep(200);
        AgentMessage("child result");
    }

    private void Steer(JsonNode id, JsonObject? parameters)
    {
        var text = parameters?["prompt"] is JsonArray blocks && blocks.Count > 0
            ? blocks[0]?["text"]?.GetValue<string>() ?? string.Empty
            : string.Empty;
        var imageCount = (parameters?["prompt"] as JsonArray)?.OfType<JsonObject>()
            .Count(static block => block["type"]?.GetValue<string>() == "image") ?? 0;
        if (imageCount > 0 && _scenario == "steer-images-rejected")
        {
            RespondError(id, -32602, "image input is not supported by this model");
            return;
        }

        _lastSteerImageCount = imageCount;
        _lastSteerText = text;
        _lastSteerId = parameters?["clientUserMessageId"]?.GetValue<string>() ?? string.Empty;
        var outcome = _scenario switch
        {
            "steer-no-turn" => "noRunningTurn",
            "steer-prompt-required" => "promptRequired",
            _ => "injected",
        };
        Respond(id, new JsonObject { ["outcome"] = outcome });
        _steerAnswered = true;
    }

    private IEnumerable<string> ModelValues()
    {
        return ["opencode/big-pickle", "opencode/other"];
    }

    private JsonArray ConfigOptions()
    {
        return new JsonArray(
            new JsonObject
            {
                ["id"] = "model",
                ["category"] = "model",
                ["name"] = "Model",
                ["type"] = "select",
                ["currentValue"] = _selected["model"],
                ["options"] = new JsonArray(
                    new JsonObject { ["value"] = "opencode/big-pickle", ["name"] = "Big Pickle" },
                    new JsonObject { ["value"] = "opencode/other", ["name"] = "Other" }),
            },
            new JsonObject
            {
                ["id"] = "thought_level",
                ["category"] = "thought_level",
                ["name"] = "Effort",
                ["type"] = "select",
                ["currentValue"] = _selected["thought_level"],
                ["options"] = new JsonArray(
                    new JsonObject { ["value"] = "low", ["name"] = "Low" },
                    new JsonObject { ["value"] = "medium", ["name"] = "Medium" },
                    new JsonObject { ["value"] = "high", ["name"] = "High" }),
            },
            new JsonObject
            {
                ["id"] = "mode",
                ["category"] = "mode",
                ["name"] = "Mode",
                ["type"] = "select",
                ["currentValue"] = _selected["mode"],
                ["options"] = new JsonArray(
                    new JsonObject { ["value"] = "build", ["name"] = "Build" },
                    new JsonObject { ["value"] = "plan", ["name"] = "Plan" }),
            });
    }

    private static JsonObject ChildMeta(string childId, string title)
    {
        return new JsonObject
        {
            ["opencode/child-session"] = new JsonObject
            {
                ["id"] = childId,
                ["parentID"] = NewSessionId,
                ["depth"] = 1,
                ["title"] = title,
            },
        };
    }

    private static JsonObject TextBlock(string text)
    {
        return new JsonObject { ["type"] = "text", ["text"] = text };
    }

    private static JsonObject PromptResult(string stopReason)
    {
        return new JsonObject
        {
            ["stopReason"] = stopReason,
            ["usage"] = new JsonObject
            {
                ["inputTokens"] = 10,
                ["outputTokens"] = 5,
                ["totalTokens"] = 15,
                ["thoughtTokens"] = 2,
                ["cachedReadTokens"] = 1,
            },
        };
    }

    private void AgentMessage(string text)
    {
        Update(new JsonObject
        {
            ["sessionUpdate"] = "agent_message_chunk",
            ["content"] = TextBlock(text),
        });
    }

    private void Update(JsonObject update)
    {
        Notify("session/update", new JsonObject
        {
            ["sessionId"] = _sessionId,
            ["update"] = update,
        });
    }

    private string NextRequestId(string prefix)
    {
        return $"{prefix}-{Interlocked.Increment(ref _requestCounter)}";
    }

    private static string Key(string requestId) => JsonValue.Create(requestId)!.ToJsonString();

    private void Respond(JsonNode id, JsonNode? result)
    {
        Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["result"] = result,
        });
    }

    private void RespondError(JsonNode id, int code, string message)
    {
        Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        });
    }

    private void Notify(string method, JsonObject parameters)
    {
        Send(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
        });
    }

    private void Send(JsonObject message)
    {
        lock (_writeGate)
        {
            Console.Out.WriteLine(message.ToJsonString());
            Console.Out.Flush();
        }
    }
}
