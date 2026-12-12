using HagiCode.Libs.ConsoleTesting;
using HagiCode.Libs.Grok.Console.Scenarios;
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.Grok;

namespace HagiCode.Libs.Grok.Console;

public sealed class GrokConsoleRunner : ProviderConsoleRunnerBase<ICliProvider<GrokOptions>>
{
    public GrokConsoleRunner(
        ProviderConsoleDefinition definition,
        ICliProvider<GrokOptions> provider,
        ProviderConsoleOutputFormatter formatter)
        : base(definition, provider, formatter)
    {
    }

    protected override void ValidateAdditionalArgs(IReadOnlyList<string> additionalArgs)
    {
        _ = GrokConsoleExecutionOptions.Parse(additionalArgs);
    }

    protected override IReadOnlyList<ProviderConsoleScenario<ICliProvider<GrokOptions>>> CreateScenarios(
        IReadOnlyList<string> additionalArgs)
    {
        var options = GrokConsoleExecutionOptions.Parse(additionalArgs);
        var scenarios = new List<ProviderConsoleScenario<ICliProvider<GrokOptions>>>
        {
            SimplePromptScenario.Create(options),
            SessionResumeScenario.Create(options),
            AskQuestionScenario.Create(options),
            SteerScenario.Create(options)
        };

        if (!string.IsNullOrWhiteSpace(options.ImagePath))
        {
            scenarios.Add(ImageScenario.Create(options));
        }

        return scenarios;
    }
}
