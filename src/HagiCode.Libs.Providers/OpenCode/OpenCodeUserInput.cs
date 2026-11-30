using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Providers.OpenCode;

/// <summary>
/// One option of an interactive OpenCode question.
/// </summary>
/// <param name="Label">The option text. It is the value sent back when the option is chosen.</param>
/// <param name="Description">Secondary text that explains the option. Empty when the agent sent none.</param>
public sealed record OpenCodeUserQuestionOption(string Label, string Description);

/// <summary>
/// One question of an interactive OpenCode <c>question</c> form. It maps to one form field, by position.
/// </summary>
/// <param name="Question">The question text. It is also the key of the answer.</param>
/// <param name="Header">A short label for the question. Empty when the agent sent none.</param>
/// <param name="MultiSelect">Whether the user may pick more than one option (a <c>multiselect</c> field).</param>
/// <param name="Options">The offered options, in the order the agent sent them.</param>
public sealed record OpenCodeUserQuestion(
    string Question,
    string Header,
    bool MultiSelect,
    IReadOnlyList<OpenCodeUserQuestionOption> Options);

/// <summary>
/// A question the OpenCode agent asks through its built-in <c>question</c> tool, read from an OpenCode form of kind
/// <c>question</c>.
/// </summary>
/// <param name="RequestId">The form id (<c>frm_...</c>). It is unique per question and is the id the answer is written back for.</param>
/// <param name="SessionId">The OpenCode session the question belongs to.</param>
/// <param name="ToolCallId">The id of the tool call that asked the question. Diagnostic only; null when OpenCode sent none.</param>
/// <param name="Questions">The questions in the order the agent asked them.</param>
public sealed record OpenCodeUserInputRequest(
    string RequestId,
    string SessionId,
    string? ToolCallId,
    IReadOnlyList<OpenCodeUserQuestion> Questions)
{
    /// <summary>
    /// The <see cref="CliMessage.Type" /> of the CLI message that carries a question. When a user-input handler is set, the
    /// provider yields each question to its caller as this message type, in the position it arrived in the stream.
    /// </summary>
    public const string MessageType = "question";

    /// <summary>
    /// The name of OpenCode's built-in tool that asks questions.
    /// </summary>
    public const string QuestionToolName = "question";

    /// <summary>
    /// Reads a question from a <see cref="MessageType" /> stream message.
    /// </summary>
    /// <returns><see langword="false" /> when the message is not a question message or its content is not a readable question.</returns>
    public static bool TryFromCliMessage(CliMessage message, out OpenCodeUserInputRequest request)
    {
        ArgumentNullException.ThrowIfNull(message);
        request = null!;
        if (message.Type != MessageType || message.Content.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var content = message.Content;
        if (ReadString(content, "requestId") is not { Length: > 0 } requestId ||
            ReadString(content, "sessionId") is not { Length: > 0 } sessionId ||
            !content.TryGetProperty("questions", out var questionElements) ||
            questionElements.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var questions = new List<OpenCodeUserQuestion>();
        foreach (var questionElement in questionElements.EnumerateArray())
        {
            if (ReadString(questionElement, "question") is not { Length: > 0 } text)
            {
                return false;
            }

            var options = new List<OpenCodeUserQuestionOption>();
            if (questionElement.TryGetProperty("options", out var optionElements) && optionElements.ValueKind == JsonValueKind.Array)
            {
                foreach (var optionElement in optionElements.EnumerateArray())
                {
                    options.Add(new OpenCodeUserQuestionOption(
                        ReadString(optionElement, "label") ?? string.Empty,
                        ReadString(optionElement, "description") ?? string.Empty));
                }
            }

            questions.Add(new OpenCodeUserQuestion(
                text,
                ReadString(questionElement, "header") ?? string.Empty,
                questionElement.TryGetProperty("multiSelect", out var multiSelect) && multiSelect.ValueKind == JsonValueKind.True,
                options));
        }

        request = new OpenCodeUserInputRequest(requestId, sessionId, ReadString(content, "toolCallId"), questions);
        return true;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }
}

/// <summary>
/// The answers a <see cref="OpenCodeOptions.UserInputHandler" /> returns for one request.
/// </summary>
/// <param name="Answers">
/// For each question text, the selected option labels or the free text the user typed. A value that is not one of the offered
/// labels is sent unchanged. A question with no entry, or with only empty values, is left unanswered; OpenCode then reports it
/// to the agent as unanswered. Two questions of one request with the same text share one entry, so they receive the same answer.
/// </param>
public sealed record OpenCodeUserInputResponse(IReadOnlyDictionary<string, IReadOnlyList<string>> Answers);

/// <summary>
/// The OpenCode question mapping: form detection, the form to question mapping by position, and the answer encoding by field
/// type.
/// </summary>
public static class OpenCodeUserInput
{
    /// <summary>
    /// Reads the questions of an ACP <c>elicitation/create</c> form request. The form has one field per question, named <c>q0</c>,
    /// <c>q1</c>, ... in the order they are asked. A single-choice field carries its options in <c>oneOf</c>; a multiple-choice field
    /// is an <c>array</c> whose options are in <c>items.anyOf</c>. Each option has a <c>const</c> (the value sent back), a
    /// <c>title</c> and a <c>description</c>. Fields named <c>q&lt;N&gt;_custom</c> are the free-text fields and are not questions.
    /// </summary>
    /// <returns>
    /// <see langword="false" /> when the form has no question field, or a question has neither a text nor a title. An unreadable
    /// question is declined rather than left pending.
    /// </returns>
    public static bool TryCreateRequest(AcpElicitationRequest elicitation, out OpenCodeUserInputRequest request)
    {
        ArgumentNullException.ThrowIfNull(elicitation);
        request = null!;
        var schema = elicitation.RequestedSchema;
        if (schema.ValueKind != System.Text.Json.JsonValueKind.Object ||
            !schema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return false;
        }

        var questions = new List<OpenCodeUserQuestion>();
        foreach (var property in properties.EnumerateObject())
        {
            if (!IsQuestionFieldName(property.Name))
            {
                continue;
            }

            var field = property.Value;
            var title = ReadOptionalString(field, "title");
            var text = FirstNonEmpty(ReadOptionalString(field, "description"), title);
            if (text is null)
            {
                return false;
            }

            var multiSelect = string.Equals(ReadOptionalString(field, "type"), "array", StringComparison.Ordinal);
            var optionSource = multiSelect
                ? ReadOptionArray(field, "items", "anyOf")
                : ReadOptionArray(field, null, "oneOf");
            var options = optionSource
                .Select(static option => new OpenCodeUserQuestionOption(
                    FirstNonEmpty(ReadOptionalString(option, "const"), ReadOptionalString(option, "title")) ?? string.Empty,
                    ReadOptionalString(option, "description") ?? string.Empty))
                .ToArray();
            questions.Add(new OpenCodeUserQuestion(text, title ?? string.Empty, multiSelect, options));
        }

        if (questions.Count == 0)
        {
            return false;
        }

        request = new OpenCodeUserInputRequest(
            elicitation.RequestId,
            elicitation.SessionId ?? string.Empty,
            elicitation.ToolCallId,
            questions);
        return true;
    }

    /// <summary>
    /// Builds the content of an accepted answer to a question form. A value that is one of the offered labels goes into the
    /// question's field (<c>q{index}</c>): a single string for a single choice, a list for a multiple choice. Any other value goes
    /// into the question's free-text field (<c>q{index}_custom</c>), joined by <c>", "</c>. A question without an answer has no entry.
    /// </summary>
    internal static IReadOnlyDictionary<string, object?> CreateElicitationContent(OpenCodeUserInputRequest request, OpenCodeUserInputResponse response)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);

        var content = new Dictionary<string, object?>(StringComparer.Ordinal);
        for (var index = 0; index < request.Questions.Count; index++)
        {
            var question = request.Questions[index];
            if (response.Answers is null ||
                !response.Answers.TryGetValue(question.Question, out var values) ||
                values is null)
            {
                continue;
            }

            var cleaned = values.Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();
            if (cleaned.Length == 0)
            {
                continue;
            }

            var labels = new HashSet<string>(question.Options.Select(static option => option.Label), StringComparer.Ordinal);
            var chosen = cleaned.Where(labels.Contains).ToArray();
            var custom = cleaned.Where(value => !labels.Contains(value)).ToArray();

            if (chosen.Length > 0)
            {
                content[FieldKey(index)] = question.MultiSelect ? chosen.ToList() : chosen[0];
            }

            if (custom.Length > 0)
            {
                content[FieldKey(index) + "_custom"] = string.Join(", ", custom);
            }
        }

        return content;
    }

    private static bool IsQuestionFieldName(string name)
    {
        return name.Length > 1 &&
               name[0] == 'q' &&
               name.Skip(1).All(static character => character is >= '0' and <= '9');
    }

    private static IEnumerable<System.Text.Json.JsonElement> ReadOptionArray(
        System.Text.Json.JsonElement field,
        string? container,
        string arrayName)
    {
        var holder = field;
        if (container is not null)
        {
            if (!field.TryGetProperty(container, out holder) || holder.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return [];
            }
        }

        if (!holder.TryGetProperty(arrayName, out var array) || array.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return [];
        }

        return array.EnumerateArray().Where(static option => option.ValueKind == System.Text.Json.JsonValueKind.Object).ToArray();
    }

    private static string? ReadOptionalString(System.Text.Json.JsonElement element, string propertyName)
    {
        return element.ValueKind == System.Text.Json.JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == System.Text.Json.JsonValueKind.String
            ? property.GetString()
            : null;
    }

    /// <summary>
    /// The field key of the question at <paramref name="index"/>: <c>q0</c>, <c>q1</c>, ...
    /// </summary>
    internal static string FieldKey(int index)
    {
        return "q" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Rejects a question timeout that is neither positive nor infinite. Called before any request is sent.
    /// </summary>
    internal static void ValidateQuestionTimeout(TimeSpan questionTimeout, string parameterName)
    {
        if (questionTimeout != Timeout.InfiniteTimeSpan && questionTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                questionTimeout,
                "QuestionTimeout must be positive or Timeout.InfiniteTimeSpan.");
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
    }
}
