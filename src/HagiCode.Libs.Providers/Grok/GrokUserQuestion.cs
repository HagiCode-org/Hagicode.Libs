using System.Text.Json;

namespace HagiCode.Libs.Providers.Grok;

/// <summary>One option of a Grok <c>_x.ai/ask_user_question</c> question.</summary>
/// <param name="Label">The option text. It is the value sent back when the option is chosen.</param>
/// <param name="Description">Secondary text. Empty when the agent sent none.</param>
public sealed record GrokUserQuestionOption(string Label, string Description);

/// <summary>One question of a Grok <c>_x.ai/ask_user_question</c> request.</summary>
/// <param name="Question">The question text. It is also the key of the answer.</param>
/// <param name="MultiSelect">Whether the user may pick more than one option. Only an explicit <c>true</c> sets it.</param>
/// <param name="Options">The offered options.</param>
public sealed record GrokUserQuestion(string Question, bool MultiSelect, IReadOnlyList<GrokUserQuestionOption> Options);

/// <summary>
/// A question Grok asks while a turn is open. The turn waits until the handler returns an answer or <see langword="null" />.
/// </summary>
/// <param name="SessionId">The ACP session that asked.</param>
/// <param name="ToolCallId">The id of the tool call that asked, when Grok sent one.</param>
/// <param name="Questions">The questions in the order Grok asked them.</param>
public sealed record GrokUserQuestionRequest(string SessionId, string? ToolCallId, IReadOnlyList<GrokUserQuestion> Questions)
{
    /// <summary>The ACP extension method Grok uses to ask a question.</summary>
    public const string MethodName = "_x.ai/ask_user_question";

    /// <summary>
    /// Reads a request from the <c>params</c> of an <see cref="MethodName"/> call.
    /// </summary>
    /// <returns><see langword="false" /> when no question in the request has text.</returns>
    public static bool TryParse(JsonElement parameters, out GrokUserQuestionRequest? request)
    {
        request = null;
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("questions", out var questionsElement) ||
            questionsElement.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var questions = new List<GrokUserQuestion>();
        foreach (var questionElement in questionsElement.EnumerateArray())
        {
            if (questionElement.ValueKind != JsonValueKind.Object ||
                ReadString(questionElement, "question") is not { Length: > 0 } questionText)
            {
                continue;
            }

            var multiSelect = questionElement.TryGetProperty("multiSelect", out var multi) && multi.ValueKind == JsonValueKind.True;
            questions.Add(new GrokUserQuestion(questionText, multiSelect, ReadOptions(questionElement)));
        }

        if (questions.Count == 0)
        {
            return false;
        }

        request = new GrokUserQuestionRequest(
            ReadString(parameters, "sessionId") ?? string.Empty,
            ReadString(parameters, "toolCallId"),
            questions);
        return true;
    }

    private static IReadOnlyList<GrokUserQuestionOption> ReadOptions(JsonElement questionElement)
    {
        var options = new List<GrokUserQuestionOption>();
        if (!questionElement.TryGetProperty("options", out var optionsElement) ||
            optionsElement.ValueKind != JsonValueKind.Array)
        {
            return options;
        }

        foreach (var optionElement in optionsElement.EnumerateArray())
        {
            // Grok sends options as objects with label and description; plain strings are accepted too.
            if (optionElement.ValueKind == JsonValueKind.String && optionElement.GetString() is { Length: > 0 } text)
            {
                options.Add(new GrokUserQuestionOption(text, string.Empty));
            }
            else if (optionElement.ValueKind == JsonValueKind.Object && ReadString(optionElement, "label") is { Length: > 0 } label)
            {
                options.Add(new GrokUserQuestionOption(label, ReadString(optionElement, "description") ?? string.Empty));
            }
        }

        return options;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }
}

/// <summary>
/// The caller's answer to a <see cref="GrokUserQuestionRequest"/>. The key is the question text.
/// </summary>
/// <remarks>
/// A question with one option takes one label. A multi-select question takes one or more labels and is sent as an array, which
/// Grok accepted in the 2026-12-11 probe. A map key that matches no question is ignored.
/// </remarks>
/// <param name="Answers">The chosen labels for each question.</param>
public sealed record GrokUserQuestionResponse(IReadOnlyDictionary<string, IReadOnlyList<string>> Answers);
