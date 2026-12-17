using System.Diagnostics;
using System.Text.Json;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Providers.Copilot;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

/// <summary>
/// A real Copilot run for a session starts its own headless CLI, which is registered under that session while the run is in
/// progress and removed when it ends.
/// </summary>
[TestFixture]
public sealed class CopilotOwnedCliRealCliTests
{
    private const string RealCliTestsEnvironmentVariable = "HAGICODE_REAL_CLI_TESTS";
    private const string RealCopilotSessionTestsEnvironmentVariable = "HAGICODE_REAL_CLI_COPILOT_SESSION_TESTS";
    private const string OwnerSessionId = "real-cli-owner-session";

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task Different_owner_sessions_complete_real_turns_concurrently_with_isolated_tool_environments()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        ExternalGate.Require(RealCopilotSessionTestsEnvironmentVariable);
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The live isolation probe uses python3 on a POSIX host.");
        }

        var executable = new CliExecutableResolver().ResolveFirstAvailablePath(["copilot"])
            ?? throw new InvalidOperationException("Copilot CLI was not found on PATH.");
        var directory = Path.Combine(Path.GetTempPath(), $"copilot-concurrency-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var firstOwner = $"isolation-a-{Guid.NewGuid():N}";
        var secondOwner = $"isolation-b-{Guid.NewGuid():N}";
        var parentSession = Environment.GetEnvironmentVariable("HAGI_SESSION_ID");
        var clock = Stopwatch.StartNew();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var manager = new CliProcessManager();
        Task<(string Text, string? SessionId)>? first = null;
        Task<(string Text, string? SessionId)>? second = null;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "probe.py"), """
                import os, pathlib, sys, time
                root = pathlib.Path(__file__).parent
                label = sys.argv[1]
                (root / (label + ".env")).write_text(os.environ["HAGI_SESSION_ID"])
                if label == "a":
                    (root / "a.ready").touch()
                    deadline = time.monotonic() + 90
                    while not (root / "release").exists():
                        if time.monotonic() > deadline:
                            raise TimeoutError("B did not finish before the concurrency deadline")
                        time.sleep(0.05)
                print("PROBE_OK_" + label.upper(), flush=True)
                """);

            first = RunAsync("a", firstOwner);
            while (!File.Exists(Path.Combine(directory, "a.ready")) && !first.IsCompleted)
            {
                await Task.Delay(50, cancellation.Token);
            }

            File.Exists(Path.Combine(directory, "a.ready")).ShouldBeTrue(
                first.IsCompleted ? $"A stopped before running its tool: {await first}" : "A must enter its blocking tool.");
            first.IsCompleted.ShouldBeFalse();
            TestContext.Out.WriteLine($"A tool waiting at {clock.ElapsedMilliseconds} ms");

            second = RunAsync("b", secondOwner);
            var secondResult = await second.WaitAsync(cancellation.Token);
            secondResult.Text.ShouldContain("PROBE_OK_B");
            first.IsCompleted.ShouldBeFalse("B must finish a real model/tool turn while A is still waiting.");
            (await File.ReadAllTextAsync(Path.Combine(directory, "a.env"))).ShouldBe(firstOwner);
            (await File.ReadAllTextAsync(Path.Combine(directory, "b.env"))).ShouldBe(secondOwner);
            manager.GetAliveManagedProcesses(new CliManagedProcessQuery
            {
                ProviderName = "copilot",
                SessionId = firstOwner
            }).Count.ShouldBe(1);
            TestContext.Out.WriteLine($"B completed before A was released at {clock.ElapsedMilliseconds} ms");

            await File.WriteAllTextAsync(Path.Combine(directory, "release"), "");
            var firstResult = await first.WaitAsync(cancellation.Token);
            firstResult.Text.ShouldContain("PROBE_OK_A");
            firstResult.SessionId.ShouldNotBeNullOrWhiteSpace();
            secondResult.SessionId.ShouldNotBeNullOrWhiteSpace();
            firstResult.SessionId.ShouldNotBe(secondResult.SessionId);
            Environment.GetEnvironmentVariable("HAGI_SESSION_ID").ShouldBe(parentSession);
            manager.GetAliveManagedProcesses().ShouldBeEmpty();
            TestContext.Out.WriteLine($"Both turns finished with isolated environments at {clock.ElapsedMilliseconds} ms");
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "release"), "");
            await cancellation.CancelAsync();
            try
            {
                await Task.WhenAll(new[] { first, second }.OfType<Task<(string Text, string? SessionId)>>());
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
            }

            Directory.Delete(directory, recursive: true);
        }

        async Task<(string Text, string? SessionId)> RunAsync(string label, string owner)
        {
            await using var provider = new CopilotProvider(
                new CliExecutableResolver(), manager,
                new FixedRuntimeEnvironmentResolver(new Dictionary<string, string?> { ["HAGI_SESSION_ID"] = owner }));
            var options = new CopilotOptions
            {
                ExecutablePath = executable,
                WorkingDirectory = directory,
                Timeout = TimeSpan.FromSeconds(120),
                StartupTimeout = TimeSpan.FromSeconds(30),
                AdditionalArgs = ["--config-dir", Path.Combine(directory, $"config-{label}")]
            };
            var text = new List<string>();
            string? sessionId = null;
            var prompt = $"Run exactly this shell command using your execution tool: python3 '{directory}/probe.py' {label}. " +
                $"Wait for the command to finish (including waiting for any background tool session). " +
                $"Then reply with exactly PROBE_OK_{label.ToUpperInvariant()}. Do not inspect other files or run other commands.";
            await foreach (var item in provider.ExecuteAsync(options, prompt, cancellation.Token))
            {
                if (item.Content.ValueKind == JsonValueKind.Object
                    && item.Content.TryGetProperty("session_id", out var id))
                {
                    sessionId = id.GetString();
                }

                if (item.Type is "session.started" or "assistant" or "tool.started" or "result")
                {
                    TestContext.Out.WriteLine($"{label.ToUpperInvariant()} {item.Type} at {clock.ElapsedMilliseconds} ms");
                }

                item.Type.ShouldNotBe("error", $"Copilot error: {item.Content.GetRawText()}");
                if (item.Type == "assistant" && item.Content.TryGetProperty("text", out var content))
                {
                    text.Add(content.GetString() ?? "");
                }
            }

            TestContext.Out.WriteLine($"{label.ToUpperInvariant()} provider session: {sessionId}");
            return (string.Concat(text), sessionId);
        }
    }

    [Test]
    [Category("RealCli")]
    [Category("External")]
    public async Task Session_run_is_attributed_to_its_headless_cli_while_it_runs_and_the_entry_is_removed_afterwards()
    {
        ExternalGate.Require(RealCliTestsEnvironmentVariable);
        ExternalGate.Require(RealCopilotSessionTestsEnvironmentVariable);

        var resolver = new CliExecutableResolver();
        var executablePath = resolver.ResolveFirstAvailablePath(["copilot"])
            ?? throw new InvalidOperationException("Copilot CLI was not found on PATH even though the real CLI validation path was enabled.");

        var manager = new CliProcessManager();
        var runtimeEnvironment = new FixedRuntimeEnvironmentResolver(
            new Dictionary<string, string?> { ["HAGI_SESSION_ID"] = OwnerSessionId });
        await using var provider = new CopilotProvider(resolver, manager, runtimeEnvironment);

        var query = new CliManagedProcessQuery { ProviderName = OwnedCopilotCli.ProviderName, SessionId = OwnerSessionId };
        var options = new CopilotOptions
        {
            ExecutablePath = executablePath,
            WorkingDirectory = Directory.GetCurrentDirectory(),
            Timeout = TimeSpan.FromSeconds(90),
            StartupTimeout = TimeSpan.FromSeconds(30),
        };

        var run = Task.Run(() => ReadAssistantTextAsync(provider, options, "Reply with exactly the word 'pong'."));
        IReadOnlyList<CliManagedProcessInfo> seen = [];
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (!run.IsCompleted && DateTime.UtcNow < deadline)
        {
            var alive = manager.GetAliveManagedProcesses(query);
            if (alive.Count > 0)
            {
                seen = alive;
            }

            await Task.Delay(50);
        }

        var (assistantText, transcript) = await run.WaitAsync(TimeSpan.FromSeconds(30));

        assistantText.ShouldContain("pong", Case.Insensitive, customMessage: $"Transcript: {transcript}");
        seen.Count.ShouldBe(1, "the headless CLI should be registered under the session while the run is in progress");
        seen[0].ProviderName.ShouldBe("copilot");
        seen[0].SessionId.ShouldBe(OwnerSessionId);
        manager.GetAliveManagedProcesses(query).ShouldBeEmpty();
    }

    private static async Task<(string AssistantText, string Transcript)> ReadAssistantTextAsync(
        ICliProvider<CopilotOptions> provider,
        CopilotOptions options,
        string prompt)
    {
        var assistantText = new List<string>();
        var transcript = new List<string>();
        await foreach (var message in provider.ExecuteAsync(options, prompt))
        {
            transcript.Add($"{message.Type}: {message.Content.GetRawText()}");
            if (message.Type == "assistant" &&
                message.Content.ValueKind == JsonValueKind.Object &&
                message.Content.TryGetProperty("text", out var textElement) &&
                textElement.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(textElement.GetString()))
            {
                assistantText.Add(textElement.GetString()!);
            }
        }

        return (string.Join(Environment.NewLine, assistantText), string.Join(Environment.NewLine, transcript));
    }

    private sealed class FixedRuntimeEnvironmentResolver(IReadOnlyDictionary<string, string?> environment) : IRuntimeEnvironmentResolver
    {
        public Task<IReadOnlyDictionary<string, string?>> ResolveAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult(environment);
        }
    }
}
