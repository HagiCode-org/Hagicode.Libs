using HagiCode.Libs.ConsoleTesting;
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.Grok;

namespace HagiCode.Libs.Grok.Console.Scenarios;

public static class AskQuestionScenario
{
    public static ProviderConsoleScenario<ICliProvider<GrokOptions>> Create(GrokConsoleExecutionOptions executionOptions)
    {
        ArgumentNullException.ThrowIfNull(executionOptions);

        return new ProviderConsoleScenario<ICliProvider<GrokOptions>>(
            "Ask Question",
            "Verify that Grok asks a question through ask_user_question and uses the answer the caller chose.",
            (provider, cancellationToken) => ExecuteAsync(provider, executionOptions, cancellationToken));
    }

    private static async Task<ProviderConsoleScenarioResult> ExecuteAsync(
        ICliProvider<GrokOptions> provider,
        GrokConsoleExecutionOptions executionOptions,
        CancellationToken cancellationToken)
    {
        var asked = new List<GrokUserQuestionRequest>();
        var options = executionOptions.CreateBaseOptions() with
        {
            AskUserQuestionHandler = (request, _) =>
            {
                lock (asked)
                {
                    asked.Add(request);
                }

                return Task.FromResult<GrokUserQuestionResponse?>(GrokScenarioMessageReader.AnswerWithPreferredOption(request, "Blue"));
            }
        };

        var result = await GrokScenarioMessageReader.ReadExecutionResultAsync(
            provider,
            options,
            "Use the ask_user_question tool to ask me to choose a colour from Red and Blue. After I answer, reply with only the colour I chose.",
            cancellationToken);

        bool wasAsked;
        lock (asked)
        {
            wasAsked = asked.Count > 0;
        }

        if (!wasAsked)
        {
            return new ProviderConsoleScenarioResult(provider.Name, "Ask Question", false, 0, ErrorMessage: "Grok did not ask a question through ask_user_question.");
        }

        return result.AssistantText.Contains("blue", StringComparison.OrdinalIgnoreCase)
            ? new ProviderConsoleScenarioResult(provider.Name, "Ask Question", true, 0)
            : new ProviderConsoleScenarioResult(provider.Name, "Ask Question", false, 0, ErrorMessage: $"Expected the answer Blue but got: {result.AssistantText}");
    }
}
