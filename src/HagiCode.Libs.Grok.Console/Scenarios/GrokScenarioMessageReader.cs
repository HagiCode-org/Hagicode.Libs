using System.Text;
using System.Text.Json;
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.Grok;

namespace HagiCode.Libs.Grok.Console.Scenarios;

/// <summary>What one Grok scenario turn produced.</summary>
internal sealed record GrokScenarioExecutionResult(IReadOnlyList<string> Messages, string AssistantText, string? SessionId, string? EndReason = null);

internal static class GrokScenarioMessageReader
{
    public static async Task<GrokScenarioExecutionResult> ReadExecutionResultAsync(
        ICliProvider<GrokOptions> provider,
        GrokOptions options,
        string prompt,
        CancellationToken cancellationToken = default)
    {
        var messages = new List<string>();
        var assistantTextBuilder = new StringBuilder();
        string? sessionId = null;
        string? endReason = null;

        await foreach (var message in provider.ExecuteAsync(options, prompt, cancellationToken))
        {
            if (TryGetFailureMessage(message.Content, out var failureMessage))
            {
                throw new InvalidOperationException(failureMessage);
            }

            if (TryGetSessionId(message.Content, out var resolvedSessionId))
            {
                sessionId ??= resolvedSessionId;
            }

            if (string.Equals(message.Type, "assistant", StringComparison.OrdinalIgnoreCase) &&
                TryGetText(message.Content, out var assistantText) &&
                !string.IsNullOrWhiteSpace(assistantText))
            {
                messages.Add(assistantText);
                assistantTextBuilder.Append(assistantText);
            }

            if (message.Type.StartsWith("terminal.", StringComparison.OrdinalIgnoreCase))
            {
                endReason = TryGetReason(message.Content, out var reason) ? reason : message.Type;
            }

            if (string.Equals(message.Type, "terminal.completed", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        return new GrokScenarioExecutionResult(messages, assistantTextBuilder.ToString().Trim(), sessionId, endReason);
    }

    /// <summary>Answers every question with the preferred label when it is offered, otherwise with the first option.</summary>
    public static GrokUserQuestionResponse AnswerWithPreferredOption(GrokUserQuestionRequest request, string preferredLabel)
    {
        var answers = request.Questions.ToDictionary(
            question => question.Question,
            question =>
            {
                IReadOnlyList<string> chosen =
                [
                    question.Options.FirstOrDefault(option => string.Equals(option.Label, preferredLabel, StringComparison.OrdinalIgnoreCase))?.Label
                        ?? question.Options.First().Label
                ];
                return chosen;
            });
        return new GrokUserQuestionResponse(answers);
    }

    private static bool TryGetReason(JsonElement content, out string? reason)
    {
        reason = null;
        if (content.ValueKind == JsonValueKind.Object &&
            content.TryGetProperty("reason", out var reasonElement) &&
            reasonElement.ValueKind == JsonValueKind.String)
        {
            reason = reasonElement.GetString();
            return !string.IsNullOrWhiteSpace(reason);
        }

        return false;
    }

    private static bool TryGetSessionId(JsonElement content, out string? sessionId)
    {
        sessionId = null;
        if (content.ValueKind != JsonValueKind.Object ||
            !content.TryGetProperty("session_id", out var sessionIdElement) ||
            sessionIdElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        sessionId = sessionIdElement.GetString();
        return !string.IsNullOrWhiteSpace(sessionId);
    }

    private static bool TryGetText(JsonElement content, out string? text)
    {
        text = null;
        if (content.ValueKind == JsonValueKind.Object &&
            content.TryGetProperty("text", out var textElement) &&
            textElement.ValueKind == JsonValueKind.String)
        {
            text = textElement.GetString();
            return true;
        }

        return false;
    }

    private static bool TryGetFailureMessage(JsonElement content, out string failureMessage)
    {
        failureMessage = string.Empty;
        if (content.ValueKind == JsonValueKind.Object &&
            content.TryGetProperty("message", out var messageElement) &&
            messageElement.ValueKind == JsonValueKind.String &&
            content.TryGetProperty("type", out var typeElement) &&
            typeElement.ValueKind == JsonValueKind.String &&
            typeElement.GetString() is "terminal.failed")
        {
            failureMessage = messageElement.GetString() ?? "Grok turn failed.";
            return true;
        }

        return false;
    }
}
