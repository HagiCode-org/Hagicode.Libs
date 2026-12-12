using System.Runtime.CompilerServices;
using System.Text.Json;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.ConsoleTesting;
using HagiCode.Libs.Grok.Console;
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.Grok;
using Shouldly;

namespace HagiCode.Libs.ConsoleTesting.Tests;

public sealed class GrokConsoleIntegrationTests
{
    private const string RealCliTestsEnvironmentVariable = "HAGICODE_REAL_CLI_TESTS";

    /// <summary>The shared dispatch contract row for the Grok console (see ProviderConsoleDispatchContractTests).</summary>
    internal static ProviderConsoleDispatchRow CreateDispatchRow() => new GrokDispatchRow();

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task ProgramMain_can_ping_the_real_grok_cli_when_opted_in()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);

        using var output = new StringWriter();
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(output);
            var exitCode = await Program.Main(["--test-provider"]);
            exitCode.ShouldBe(0);
            output.ToString().ShouldContain("[PASS] grok / Ping");
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task ProgramMain_can_run_the_full_default_suite_when_opted_in()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);

        using var output = new StringWriter();
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(output);
            var exitCode = await Program.Main([]);
            exitCode.ShouldBe(0);
            output.ToString().ShouldContain("Summary:");
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    private sealed class GrokDispatchRow : ProviderConsoleDispatchRow
    {
        private FakeGrokProvider _provider = new();

        public override ProviderConsoleDefinition Definition => GrokConsoleDefinition.Instance;

        public override IReadOnlyList<string> DefaultSuiteScenarioNames { get; } =
            ["Ping", "Simple Prompt", "Session Resume", "Ask Question", "Steer"];

        public override IReadOnlyList<string> ExpectedHelpText { get; } =
        [
            "--model <model>",
            "--executable <path>",
            "--cwd <path>",
            "--plugin-dir <path>",
            "--image <path>"
        ];

        public override IProviderConsoleRunner CreateRunner(TextWriter output)
        {
            _provider = new FakeGrokProvider();
            return new GrokConsoleRunner(Definition, _provider, new ProviderConsoleOutputFormatter(output));
        }

        public override IReadOnlyList<string> RuntimeOptionArguments(string repositoryPath) =>
            ["--test-provider-full", "--cwd", repositoryPath, "--executable", "/tmp/grok", "--arg", "--profile=smoke"];

        public override void AssertRuntimeOptions(string repositoryPath, string renderedOutput)
        {
            _provider.ReceivedOptions.Count.ShouldBe(5);
            _provider.ReceivedOptions[0].ExecutablePath.ShouldBe("/tmp/grok");
            _provider.ReceivedOptions[0].ExtraArguments.ShouldBe(["--profile=smoke"]);
            _provider.ReceivedOptions[0].WorkingDirectory.ShouldBe(repositoryPath);
            _provider.ReceivedOptions[2].SessionId.ShouldNotBeNullOrWhiteSpace();
            renderedOutput.ShouldContain("[PASS] grok / Simple Prompt");
        }

        public override IReadOnlyList<string> ExplicitOptionArguments { get; } =
            ["--test-provider-full", "--model", "grok-4.7"];

        public override void AssertExplicitOptions()
        {
            _provider.ReceivedOptions[0].Model.ShouldBe("grok-4.7");
        }
    }

    /// <summary>
    /// A scripted Grok provider. It answers each scenario prompt the way the real agent is expected to, and it attaches the
    /// steering sink through the same internal hook the real provider uses, so the Steer scenario exercises the console's path.
    /// </summary>
    private sealed class FakeGrokProvider : ICliProvider<GrokOptions>
    {
        private readonly Dictionary<string, string> _sessionSecrets = [];

        public string Name => "grok";

        public bool IsAvailable => true;

        public List<GrokOptions> ReceivedOptions { get; } = [];

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<CliProviderTestResult> PingAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new CliProviderTestResult
            {
                ProviderName = Name,
                Success = true,
                Version = "grok-test-1.0.0"
            });
        }

        public async IAsyncEnumerable<CliMessage> ExecuteAsync(
            GrokOptions options,
            string prompt,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ReceivedOptions.Add(options);
            var sessionId = options.SessionId ?? $"session-{ReceivedOptions.Count}";
            yield return new CliMessage(
                options.SessionId is null ? "session.started" : "session.resumed",
                JsonSerializer.SerializeToElement(new
                {
                    type = options.SessionId is null ? "session.started" : "session.resumed",
                    session_id = sessionId
                }));

            if (prompt.Contains("Count slowly", StringComparison.OrdinalIgnoreCase))
            {
                await foreach (var message in RunSteerableTurnAsync(options, sessionId, cancellationToken))
                {
                    yield return message;
                }
            }
            else if (prompt.Contains("ask_user_question", StringComparison.OrdinalIgnoreCase))
            {
                yield return Assistant(sessionId, await AnswerQuestionAsync(options, sessionId, cancellationToken));
            }
            else
            {
                yield return Assistant(sessionId, BuildResponse(prompt, sessionId));
            }

            yield return new CliMessage(
                "terminal.completed",
                JsonSerializer.SerializeToElement(new
                {
                    type = "terminal.completed",
                    session_id = sessionId,
                    stop_reason = "end_turn"
                }));
        }

        private static async IAsyncEnumerable<CliMessage> RunSteerableTurnAsync(
            GrokOptions options,
            string sessionId,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var steered = new TaskCompletionSource<(string SteerId, string Text)>(TaskCreationOptions.RunContinuationsAsynchronously);
            options.Steering?.Attach((steerId, text, _) =>
            {
                steered.TrySetResult((steerId, text));
                return Task.FromResult(GrokSteerResult.Sent);
            });

            try
            {
                yield return Assistant(sessionId, "1");
                var (steerId, _) = await steered.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
                yield return Assistant(sessionId, "STEERED");
                options.Steering?.RaiseOutcome(steerId, GrokSteerOutcome.Consumed);
            }
            finally
            {
                options.Steering?.Detach();
            }
        }

        private static async Task<string> AnswerQuestionAsync(GrokOptions options, string sessionId, CancellationToken cancellationToken)
        {
            if (options.AskUserQuestionHandler is null)
            {
                return "none";
            }

            var request = new GrokUserQuestionRequest(
                sessionId,
                "tool-1",
                [
                    new GrokUserQuestion(
                        "Which colour do you choose?",
                        MultiSelect: false,
                        [new GrokUserQuestionOption("Red", "warm"), new GrokUserQuestionOption("Blue", "cool")])
                ]);
            var response = await options.AskUserQuestionHandler(request, cancellationToken);
            return response?.Answers.Values.FirstOrDefault()?.FirstOrDefault() ?? "none";
        }

        private string BuildResponse(string prompt, string sessionId)
        {
            const string secretMarker = "the secret word is ";
            var markerIndex = prompt.IndexOf(secretMarker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex >= 0)
            {
                var segment = prompt[(markerIndex + secretMarker.Length)..];
                var stopIndex = segment.IndexOf('.', StringComparison.Ordinal);
                _sessionSecrets[sessionId] = (stopIndex >= 0 ? segment[..stopIndex] : segment).Trim();
                return "ACK";
            }

            if (prompt.Contains("What was the secret word I told you earlier", StringComparison.OrdinalIgnoreCase))
            {
                return _sessionSecrets.TryGetValue(sessionId, out var secret) ? secret : "UNKNOWN";
            }

            return "pong";
        }

        private static CliMessage Assistant(string sessionId, string text)
        {
            return new CliMessage(
                "assistant",
                JsonSerializer.SerializeToElement(new
                {
                    type = "assistant",
                    session_id = sessionId,
                    text
                }));
        }
    }
}
