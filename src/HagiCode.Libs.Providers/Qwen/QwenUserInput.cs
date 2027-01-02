using System.Globalization;
using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.Qwen;

/// <summary>One option of a Qwen Code question. The label is also the value sent back.</summary>
public sealed record QwenUserQuestionOption(string Label, string Description);

/// <summary>One question of an <c>ask_user_question</c> form.</summary>
public sealed record QwenUserQuestion(
    string Question,
    string Header,
    bool MultiSelect,
    IReadOnlyList<QwenUserQuestionOption> Options);

/// <summary>
/// For each question text, the selected option labels or the free text the user typed. A question without an entry is left
/// unanswered.
/// </summary>
public sealed record QwenUserInputResponse(IReadOnlyDictionary<string, IReadOnlyList<string>> Answers);

/// <summary>A question the agent asks through its <c>ask_user_question</c> tool.</summary>
public sealed record QwenUserInputRequest(
    string RequestId,
    string SessionId,
    string? ToolCallId,
    IReadOnlyList<QwenUserQuestion> Questions)
{
    /// <summary>The <see cref="CliMessage.Type"/> of the message that carries a question to the caller.</summary>
    public const string MessageType = "question";

    /// <summary>The name of the built-in tool that asks questions.</summary>
    public const string QuestionToolName = "ask_user_question";

    /// <summary>Reads a question from a <see cref="MessageType"/> stream message.</summary>
    public static bool TryFromCliMessage(CliMessage message, out QwenUserInputRequest request)
    {
        ArgumentNullException.ThrowIfNull(message);
        request = null!;
        if (message.Type != MessageType || message.Content.ValueKind != JsonValueKind.Object ||
            !message.Content.TryGetProperty("request", out var payload))
        {
            return false;
        }

        request = payload.Deserialize<QwenUserInputRequest>()!;
        return request is not null;
    }

    internal CliMessage ToCliMessage()
    {
        return new CliMessage(MessageType, JsonSerializer.SerializeToElement(new
        {
            type = MessageType,
            requestId = RequestId,
            sessionId = SessionId,
            toolCallId = ToolCallId,
            request = this,
        }));
    }

    /// <summary>
    /// Reads the form of an <c>elicitation/create</c> request: one field <c>q&lt;N&gt;</c> per question. The title is the header;
    /// the description is the question followed by one <c>label: description</c> line per option.
    /// </summary>
    internal static bool TryCreate(AcpElicitationRequest elicitation, out QwenUserInputRequest request)
    {
        request = null!;
        var schema = elicitation.RequestedSchema;
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var questions = new List<QwenUserQuestion>();
        foreach (var property in properties.EnumerateObject())
        {
            var field = property.Value;
            var header = QwenAcpMessageMapper.ReadString(field, "title") ?? string.Empty;
            var lines = (QwenAcpMessageMapper.ReadString(field, "description") ?? header).Split('\n').ToList();
            var multiSelect = QwenAcpMessageMapper.ReadString(field, "type") == "array";

            var holder = field;
            if (multiSelect && !field.TryGetProperty("items", out holder))
            {
                return false;
            }

            var options = new List<QwenUserQuestionOption>();
            if (holder.TryGetProperty(multiSelect ? "anyOf" : "oneOf", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    var label = QwenAcpMessageMapper.ReadString(entry, "const") ?? QwenAcpMessageMapper.ReadString(entry, "title");
                    if (label is null)
                    {
                        continue;
                    }

                    var prefix = label + ": ";
                    var index = lines.FindLastIndex(line => line.StartsWith(prefix, StringComparison.Ordinal));
                    var description = string.Empty;
                    if (index > 0)
                    {
                        description = lines[index][prefix.Length..];
                        lines.RemoveAt(index);
                    }

                    options.Add(new QwenUserQuestionOption(label, description));
                }
            }

            var text = string.Join('\n', lines).Trim();
            if (text.Length == 0)
            {
                return false;
            }

            questions.Add(new QwenUserQuestion(text, header, multiSelect, options));
        }

        if (questions.Count == 0)
        {
            return false;
        }

        request = new QwenUserInputRequest(elicitation.RequestId, elicitation.SessionId ?? string.Empty, elicitation.ToolCallId, questions);
        return true;
    }

    /// <summary>Builds the accepted content: <c>q{index}</c> is a string, or a list for a multiple choice.</summary>
    internal IReadOnlyDictionary<string, object?> CreateContent(QwenUserInputResponse response)
    {
        var content = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < Questions.Count; index++)
        {
            var question = Questions[index];
            if (response.Answers is null || !response.Answers.TryGetValue(question.Question, out var values) || values is null)
            {
                continue;
            }

            var cleaned = values.Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();
            if (cleaned.Length > 0)
            {
                content["q" + index.ToString(CultureInfo.InvariantCulture)] =
                    question.MultiSelect ? cleaned : string.Join(", ", cleaned);
            }
        }

        return content;
    }
}
