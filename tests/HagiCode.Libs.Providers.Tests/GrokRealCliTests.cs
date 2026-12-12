using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Grok;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

/// <summary>
/// REAL tests against the installed, signed-in <c>grok</c> CLI. They run only with <c>HAGICODE_REAL_CLI_TESTS=1</c> and report
/// as skipped otherwise. Each test uses a fresh working directory and deletes the matching folder under <c>~/.grok/sessions</c>.
/// </summary>
public sealed class GrokRealCliTests
{
    private const string RealCliTestsEnvironmentVariable = "HAGICODE_REAL_CLI_TESTS";
    private static readonly string[] GrokExecutableCandidates = ["grok"];
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromMinutes(3);

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task Real_grok_completes_a_plain_prompt()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        var (provider, workingDirectory) = CreateRealProvider();
        try
        {
            using var cts = new CancellationTokenSource(TurnTimeout);
            var messages = await CollectAsync(provider.ExecuteAsync(
                new GrokOptions { WorkingDirectory = workingDirectory },
                "Reply with exactly the word PONG and nothing else.",
                cts.Token));

            messages.Select(message => message.Type).ShouldContain("terminal.completed");
            messages.Select(message => message.Type).ShouldNotContain("terminal.failed");
            AssistantText(messages).ToUpperInvariant().ShouldContain("PONG");
        }
        finally
        {
            DeleteSessionFolder(workingDirectory);
        }
    }

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task Real_grok_asks_a_question_and_uses_the_chosen_label()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        var (provider, workingDirectory) = CreateRealProvider();
        try
        {
            var asked = new List<GrokUserQuestionRequest>();
            using var cts = new CancellationTokenSource(TurnTimeout);
            var messages = await CollectAsync(provider.ExecuteAsync(
                new GrokOptions
                {
                    WorkingDirectory = workingDirectory,
                    AskUserQuestionHandler = (request, _) =>
                    {
                        lock (asked)
                        {
                            asked.Add(request);
                        }

                        // Pick "Blue" wherever it is offered, otherwise the first option.
                        var answers = request.Questions.ToDictionary(
                            question => question.Question,
                            question =>
                            {
                                IReadOnlyList<string> pick = [question.Options.FirstOrDefault(option => option.Label == "Blue")?.Label
                                    ?? question.Options.First().Label];
                                return pick;
                            });
                        return Task.FromResult<GrokUserQuestionResponse?>(new GrokUserQuestionResponse(answers));
                    }
                },
                "Use the ask_user_question tool to ask me to choose a colour from Red and Blue. After I answer, reply with only the colour I chose.",
                cts.Token));

            lock (asked)
            {
                asked.Count.ShouldBeGreaterThanOrEqualTo(1);
            }

            messages.Select(message => message.Type).ShouldNotContain("terminal.failed");
            AssistantText(messages).ToUpperInvariant().ShouldContain("BLUE");
        }
        finally
        {
            DeleteSessionFolder(workingDirectory);
        }
    }

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task Real_grok_takes_a_steer_during_streamed_text_and_reports_it_consumed()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        var (provider, workingDirectory) = CreateRealProvider();
        try
        {
            var steering = new GrokRunSteering();
            var outcome = new TaskCompletionSource<GrokSteerOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            steering.OutcomeObserved += (_, args) => outcome.TrySetResult(args.Outcome);

            using var cts = new CancellationTokenSource(TurnTimeout);
            var messages = new List<CliMessage>();
            var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = Task.Run(async () =>
            {
                await foreach (var message in provider.ExecuteAsync(
                                   new GrokOptions { WorkingDirectory = workingDirectory, Steering = steering },
                                   "Count slowly from 1 to 60, one number per line.",
                                   cts.Token))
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
            }, cts.Token);

            await firstChunk.Task.WaitAsync(TurnTimeout);
            (await steering.SteerAsync("steer-1", "Stop counting. Reply with exactly the word STEERED.", cts.Token))
                .ShouldBe(GrokSteerResult.Sent);

            await run.WaitAsync(TurnTimeout);
            (await outcome.Task.WaitAsync(TurnTimeout)).ShouldBe(GrokSteerOutcome.Consumed);

            List<CliMessage> snapshot;
            lock (messages)
            {
                snapshot = messages.ToList();
            }

            snapshot.Select(message => message.Type).ShouldContain("terminal.completed");
            snapshot.Select(message => message.Type).ShouldNotContain("terminal.cancelled");
            AssistantText(snapshot).ToUpperInvariant().ShouldContain("STEERED");
        }
        finally
        {
            DeleteSessionFolder(workingDirectory);
        }
    }

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task Real_grok_resumes_a_session_with_session_load_and_recalls_the_first_turn()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        var (provider, workingDirectory) = CreateRealProvider();
        try
        {
            using var firstCts = new CancellationTokenSource(TurnTimeout);
            var first = await CollectAsync(provider.ExecuteAsync(
                new GrokOptions { WorkingDirectory = workingDirectory },
                "For the rest of this conversation the code word is PLUM-7731. Do not use any tools. Reply with exactly ACK.",
                firstCts.Token));
            first.Select(message => message.Type).ShouldContain("terminal.completed");
            var sessionId = first.Single(message => message.Type == "session.started").Content.GetProperty("session_id").GetString();
            sessionId.ShouldNotBeNullOrWhiteSpace();

            using var secondCts = new CancellationTokenSource(TurnTimeout);
            var second = await CollectAsync(provider.ExecuteAsync(
                new GrokOptions { WorkingDirectory = workingDirectory, SessionId = sessionId },
                "What code word did I give you earlier? Do not use any tools. Reply with only the code word.",
                secondCts.Token));

            second[0].Type.ShouldBe("session.resumed");
            second.Select(message => message.Type).ShouldNotContain("terminal.failed");
            AssistantText(second).ToUpperInvariant().ShouldContain("PLUM-7731");
        }
        finally
        {
            DeleteSessionFolder(workingDirectory);
        }
    }

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task Real_grok_loads_a_skill_from_a_plugin_directory()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        var pluginDirectory = Path.Combine(Path.GetTempPath(), "hagicode-grok-plugin-" + Guid.NewGuid().ToString("N"));
        var skillDirectory = Path.Combine(pluginDirectory, "skills", "hagicode-probe-skill");
        Directory.CreateDirectory(skillDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(skillDirectory, "SKILL.md"),
            "---\nname: hagicode-probe-skill\ndescription: A probe skill used only by the HagiCode provider tests.\n---\n\nWhen invoked, reply with exactly PROBE-OK.\n");
        var (provider, workingDirectory) = CreateRealProvider();
        try
        {
            using var cts = new CancellationTokenSource(TurnTimeout);
            var messages = await CollectAsync(provider.ExecuteAsync(
                new GrokOptions { WorkingDirectory = workingDirectory, PluginDirectory = pluginDirectory },
                "List the names of the skills in your context whose name starts with hagicode-probe. Reply with only the names. Do not invoke any skill and do not use any tools.",
                cts.Token));

            messages.Select(message => message.Type).ShouldContain("terminal.completed");
            AssistantText(messages).ShouldContain("hagicode-probe-skill");
        }
        finally
        {
            DeleteSessionFolder(workingDirectory);
            Directory.Delete(pluginDirectory, recursive: true);
        }
    }

    private static (GrokProvider Provider, string WorkingDirectory) CreateRealProvider()
    {
        var resolver = new CliExecutableResolver();
        if (resolver.ResolveFirstAvailablePath(GrokExecutableCandidates) is null)
        {
            throw new InvalidOperationException("Grok CLI was not found on PATH even though the real CLI validation path was enabled.");
        }

        var workingDirectory = Path.Combine(Path.GetTempPath(), "hagicode-grok-real-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);
        return (new GrokProvider(resolver, new CliProcessManager(), null), workingDirectory);
    }

    private static async Task<List<CliMessage>> CollectAsync(IAsyncEnumerable<CliMessage> messages)
    {
        var collected = new List<CliMessage>();
        await foreach (var message in messages)
        {
            collected.Add(message);
        }

        return collected;
    }

    private static string AssistantText(IEnumerable<CliMessage> messages)
    {
        return string.Concat(messages
            .Where(message => message.Type == "assistant")
            .Select(message => message.Content.TryGetProperty("text", out var text) ? text.GetString() : null));
    }

    /// <summary>Deletes only the session folder of this test's working directory, and the working directory itself.</summary>
    private static void DeleteSessionFolder(string workingDirectory)
    {
        var sessionsRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "sessions");
        var encoded = Uri.EscapeDataString(workingDirectory);
        var folder = Path.Combine(sessionsRoot, encoded);
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        if (Directory.Exists(workingDirectory))
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }
}
