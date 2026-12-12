using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Grok;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

/// <summary>
/// Replays frames recorded from Grok Build 1.0.106 (<c>Fixtures/Grok</c>) through the mapper, the question parser and the answer
/// builder. The recordings are sanitized: <c>_meta</c>, local paths and gateway model ids are removed, and only the frames a replay
/// needs are kept. Nothing here starts a process, so the tests stay hermetic.
/// </summary>
public sealed class GrokRecordedFrameTests
{
    private const string FixtureSessionId = "fixture-session-1";
    private const string QuestionText = "Which colour do you choose?";

    [Test]
    public void Recorded_plain_turn_maps_to_assistant_text_and_terminal_completed()
    {
        var messages = Replay(ReadFrames("plain-turn.jsonl"));

        messages.Select(message => message.Type).ShouldBe(["assistant", "terminal.completed"]);
        AssistantText(messages).ShouldBe("pong");
        messages[1].Content.GetProperty("stop_reason").GetString().ShouldBe("end_turn");
    }

    [Test]
    public void Recorded_ask_request_parses_into_the_single_select_question_with_both_labels()
    {
        var askFrame = FindFrame(ReadFrames("ask-turn.jsonl"), GrokUserQuestionRequest.MethodName);

        GrokUserQuestionRequest.TryParse(askFrame.GetProperty("params"), out var request).ShouldBeTrue();
        request.ShouldNotBeNull();
        request!.Questions.Count.ShouldBe(1);
        request.Questions[0].Question.ShouldBe(QuestionText);
        request.Questions[0].MultiSelect.ShouldBeFalse();
        request.Questions[0].Options.Select(option => option.Label).ShouldBe(["Red", "Blue"]);
    }

    [Test]
    public async Task Recorded_ask_is_answered_in_the_accepted_shape_and_the_recorded_turn_reports_the_answer()
    {
        var frames = ReadFrames("ask-turn.jsonl");
        var askFrame = FindFrame(frames, GrokUserQuestionRequest.MethodName);

        var answer = await GrokProvider.HandleExtensionRequestAsync(
            GrokUserQuestionRequest.MethodName,
            askFrame.GetProperty("params"),
            (_, _) => Task.FromResult<GrokUserQuestionResponse?>(new GrokUserQuestionResponse(new Dictionary<string, IReadOnlyList<string>>
            {
                [QuestionText] = ["Blue"]
            })),
            CancellationToken.None);

        answer.ShouldNotBeNull();
        answer.Value.GetProperty("outcome").GetString().ShouldBe("accepted");
        answer.Value.GetProperty("answers").GetProperty(QuestionText).GetString().ShouldBe("Blue");

        var messages = Replay(frames);
        messages.Select(message => message.Type).ShouldContain("tool.call");
        messages.Select(message => message.Type).ShouldContain("tool.update");
        AssistantText(messages).ShouldBe("Blue");
        messages[^1].Type.ShouldBe("terminal.completed");
    }

    /// <summary>Maps the session updates and the prompt results of a recording, in the order they were sent.</summary>
    private static List<CliMessage> Replay(IEnumerable<JsonElement> frames)
    {
        var messages = new List<CliMessage>();
        foreach (var frame in frames)
        {
            if (frame.TryGetProperty("method", out var method))
            {
                if (string.Equals(method.GetString(), "session/update", StringComparison.Ordinal))
                {
                    messages.AddRange(GrokAcpMessageMapper.NormalizeNotification(
                        new AcpNotification("session/update", frame.GetProperty("params"))));
                }

                continue;
            }

            if (frame.TryGetProperty("result", out var result))
            {
                messages.Add(GrokAcpMessageMapper.CreateTerminalMessage(FixtureSessionId, result, permissionRejected: false));
            }
        }

        return messages;
    }

    private static JsonElement FindFrame(IEnumerable<JsonElement> frames, string method)
    {
        return frames.Single(frame => frame.TryGetProperty("method", out var value) &&
                                      string.Equals(value.GetString(), method, StringComparison.Ordinal));
    }

    private static string AssistantText(IEnumerable<CliMessage> messages)
    {
        return string.Concat(messages
            .Where(message => message.Type == "assistant")
            .Select(message => message.Content.GetProperty("text").GetString()))
            .Trim();
    }

    private static List<JsonElement> ReadFrames(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Grok", name);
        File.Exists(path).ShouldBeTrue($"The recorded Grok fixture was not copied to the test output: {path}");
        return File.ReadLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }
}
