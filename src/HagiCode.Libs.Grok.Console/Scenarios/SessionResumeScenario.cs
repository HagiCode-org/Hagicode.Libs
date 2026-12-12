using HagiCode.Libs.ConsoleTesting;
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.Grok;

namespace HagiCode.Libs.Grok.Console.Scenarios;

public static class SessionResumeScenario
{
    public static ProviderConsoleScenario<ICliProvider<GrokOptions>> Create(GrokConsoleExecutionOptions executionOptions)
    {
        ArgumentNullException.ThrowIfNull(executionOptions);

        return new ProviderConsoleScenario<ICliProvider<GrokOptions>>(
            "Session Resume",
            "Verify that a follow-up request can resume the same Grok session with session/load.",
            (provider, cancellationToken) => ExecuteAsync(provider, executionOptions, cancellationToken));
    }

    private static async Task<ProviderConsoleScenarioResult> ExecuteAsync(
        ICliProvider<GrokOptions> provider,
        GrokConsoleExecutionOptions executionOptions,
        CancellationToken cancellationToken)
    {
        var secret = $"BLUEPRINT-{Guid.NewGuid():N}";
        var initial = await GrokScenarioMessageReader.ReadExecutionResultAsync(
            provider,
            executionOptions.CreateBaseOptions(),
            $"For the rest of this conversation the secret word is {secret}. Do not use any tools and do not save anything. Reply with exactly ACK.",
            cancellationToken);

        if (initial.Messages.Count == 0)
        {
            return Fail(provider, $"Initial request returned no assistant messages. Grok ended the turn with: {initial.EndReason ?? "no terminal event"}.");
        }

        if (!initial.AssistantText.Contains("ACK", StringComparison.OrdinalIgnoreCase))
        {
            return Fail(provider, $"Initial request did not acknowledge the setup prompt. Response: {initial.AssistantText}");
        }

        if (string.IsNullOrWhiteSpace(initial.SessionId))
        {
            return Fail(provider, "Grok did not expose a session identifier, so the session could not be resumed.");
        }

        var resumedOptions = executionOptions.CreateBaseOptions() with { SessionId = initial.SessionId };
        var followUp = await GrokScenarioMessageReader.ReadExecutionResultAsync(
            provider,
            resumedOptions,
            "What was the secret word I told you earlier? Reply with just the word.",
            cancellationToken);

        if (followUp.Messages.Count == 0)
        {
            return Fail(provider, $"Resume request returned no assistant messages. Grok ended the turn with: {followUp.EndReason ?? "no terminal event"}.");
        }

        var normalized = followUp.AssistantText.Replace("`", string.Empty, StringComparison.Ordinal).Trim();
        return normalized.Contains(secret, StringComparison.OrdinalIgnoreCase)
            ? new ProviderConsoleScenarioResult(provider.Name, "Session Resume", true, 0)
            : Fail(provider, $"Resume request did not return the remembered secret. Expected: {secret}. Response: {followUp.AssistantText}");
    }

    private static ProviderConsoleScenarioResult Fail(ICliProvider<GrokOptions> provider, string message)
    {
        return new ProviderConsoleScenarioResult(provider.Name, "Session Resume", false, 0, ErrorMessage: message);
    }
}
