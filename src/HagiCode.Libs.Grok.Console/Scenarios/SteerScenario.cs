using HagiCode.Libs.ConsoleTesting;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.Grok;

namespace HagiCode.Libs.Grok.Console.Scenarios;

public static class SteerScenario
{
    public static ProviderConsoleScenario<ICliProvider<GrokOptions>> Create(GrokConsoleExecutionOptions executionOptions)
    {
        ArgumentNullException.ThrowIfNull(executionOptions);

        return new ProviderConsoleScenario<ICliProvider<GrokOptions>>(
            "Steer",
            "Steer a running turn during streamed text and verify the steered answer ends the run.",
            (provider, cancellationToken) => ExecuteAsync(provider, executionOptions, cancellationToken));
    }

    private static async Task<ProviderConsoleScenarioResult> ExecuteAsync(
        ICliProvider<GrokOptions> provider,
        GrokConsoleExecutionOptions executionOptions,
        CancellationToken cancellationToken)
    {
        var steering = new GrokRunSteering();
        var outcome = new TaskCompletionSource<GrokSteerOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        steering.OutcomeObserved += (_, args) => outcome.TrySetResult(args.Outcome);

        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new List<CliMessage>();
        var run = Task.Run(async () =>
        {
            await foreach (var message in provider.ExecuteAsync(
                               executionOptions.CreateBaseOptions() with { Steering = steering },
                               "Count slowly from 1 to 60, one number per line.",
                               cancellationToken))
            {
                lock (messages)
                {
                    messages.Add(message);
                }

                if (message.Type == "assistant")
                {
                    firstChunk.TrySetResult();
                }
            }
        }, cancellationToken);

        await firstChunk.Task.WaitAsync(TimeSpan.FromMinutes(3), cancellationToken);
        var sent = await steering.SteerAsync("console-steer", "Stop counting. Reply with exactly the word STEERED.", cancellationToken);
        if (sent != GrokSteerResult.Sent)
        {
            return Fail(provider, "The steer was not accepted while the turn was running.");
        }

        await run.WaitAsync(TimeSpan.FromMinutes(3), cancellationToken);
        var steerOutcome = await outcome.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);

        List<CliMessage> snapshot;
        lock (messages)
        {
            snapshot = messages.ToList();
        }

        var text = string.Concat(snapshot
            .Where(message => message.Type == "assistant")
            .Select(message => message.Content.TryGetProperty("text", out var value) ? value.GetString() : null));

        if (steerOutcome != GrokSteerOutcome.Consumed)
        {
            return Fail(provider, $"The steered prompt was not consumed: {steerOutcome}.");
        }

        return text.Contains("STEERED", StringComparison.OrdinalIgnoreCase)
            ? new ProviderConsoleScenarioResult(provider.Name, "Steer", true, 0)
            : Fail(provider, $"Expected the steered answer STEERED but got: {text}");
    }

    private static ProviderConsoleScenarioResult Fail(ICliProvider<GrokOptions> provider, string message)
    {
        return new ProviderConsoleScenarioResult(provider.Name, "Steer", false, 0, ErrorMessage: message);
    }
}
