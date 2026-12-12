using System.Text.Json;
using HagiCode.Libs.Core.Acp;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Grok;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

/// <summary>
/// Drives the real <see cref="GrokProvider"/> over stdio against the scripted <c>HagiCode.Libs.Grok.StdioFixture</c> process. Unlike
/// the in-process fakes in <see cref="GrokProviderTests"/>, these tests go through the real JSON-RPC framing, the real
/// <see cref="AcpSessionClient"/> and its completion marker, and the real process start with its argv.
/// </summary>
[Category("Integration")]
public sealed class GrokStdioScenarioTests
{
    [Test]
    public async Task Plain_prompt_streams_session_started_with_the_model_catalog_then_completes()
    {
        var provider = CreateProvider();

        var messages = await CollectAsync(provider.ExecuteAsync(CreateOptions(), "Reply with exactly the word pong"));

        messages.Select(message => message.Type).ShouldBe(["session.started", "assistant", "terminal.completed"]);
        AssistantText(messages).ShouldBe("pong");
        var started = messages[0].Content;
        started.GetProperty("current_model_id").GetString().ShouldBe("grok-4.7");
        started.GetProperty("available_models").GetArrayLength().ShouldBe(2);
    }

    [Test]
    public async Task Ask_question_is_answered_over_the_wire_with_the_label_the_caller_chose()
    {
        GrokUserQuestionRequest? seen = null;
        var options = CreateOptions() with
        {
            AskUserQuestionHandler = (request, _) =>
            {
                seen = request;
                return Task.FromResult<GrokUserQuestionResponse?>(new GrokUserQuestionResponse(new Dictionary<string, IReadOnlyList<string>>
                {
                    ["Which colour do you choose?"] = ["Blue"]
                }));
            }
        };

        var messages = await CollectAsync(CreateProvider().ExecuteAsync(options, "ASK me a colour question"));

        seen.ShouldNotBeNull();
        seen!.Questions[0].Options.Select(option => option.Label).ShouldBe(["Red", "Blue"]);
        AssistantText(messages).ShouldBe("You chose Blue.");
        messages.Select(message => message.Type).ShouldContain("terminal.completed");
    }

    [Test]
    public async Task Ask_question_without_a_handler_is_cancelled_and_the_turn_still_completes()
    {
        var messages = await CollectAsync(CreateProvider().ExecuteAsync(CreateOptions(), "ASK me a colour question"));

        AssistantText(messages).ShouldBe("The question was cancelled.");
        messages.Select(message => message.Type).ShouldContain("terminal.completed");
    }

    [Test]
    public async Task Prompt_rpc_error_with_http_403_becomes_terminal_failed_with_the_status()
    {
        var messages = await CollectAsync(CreateProvider().ExecuteAsync(CreateOptions(), "FORBIDDEN please"));

        var failed = messages.Single(message => message.Type == "terminal.failed");
        failed.Content.GetProperty("http_status").GetInt32().ShouldBe(403);
        failed.Content.GetProperty("message").GetString().ShouldBe("Forbidden: no access");
        messages.Select(message => message.Type).ShouldNotContain("terminal.completed");
    }

    [Test]
    public async Task Prompt_rpc_error_without_an_http_status_becomes_terminal_failed_with_the_rpc_code()
    {
        var messages = await CollectAsync(CreateProvider().ExecuteAsync(CreateOptions(), "INTERNAL failure"));

        var failed = messages.Single(message => message.Type == "terminal.failed");
        failed.Content.GetProperty("code").GetString().ShouldBe("-32603");
        failed.Content.GetProperty("message").GetString().ShouldContain("Internal error without an http status");
        failed.Content.TryGetProperty("http_status", out var status).ShouldBeTrue();
        status.ValueKind.ShouldBe(JsonValueKind.Null);
        messages.Select(message => message.Type).ShouldNotContain("terminal.completed");
    }

    [Test]
    public async Task Steer_during_streamed_text_cancels_the_first_prompt_and_the_steered_reply_ends_the_run()
    {
        var provider = CreateProvider();
        var steering = new GrokRunSteering();
        var outcome = new TaskCompletionSource<GrokSteerOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        steering.OutcomeObserved += (_, args) => outcome.TrySetResult(args.Outcome);
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new List<CliMessage>();

        var run = Task.Run(async () =>
        {
            await foreach (var message in provider.ExecuteAsync(
                               CreateOptions() with { Steering = steering },
                               "Count slowly from 1 to 60, one number per line."))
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
        });

        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var sent = await steering.SteerAsync("steer-1", "Stop counting. Reply with exactly the word STEERED.");
        sent.ShouldBe(GrokSteerResult.Sent);
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        (await outcome.Task.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(GrokSteerOutcome.Consumed);
        List<CliMessage> snapshot;
        lock (messages)
        {
            snapshot = messages.ToList();
        }

        snapshot.Select(message => message.Type).ShouldContain("terminal.completed");
        snapshot.Select(message => message.Type).ShouldNotContain("terminal.cancelled");
        AssistantText(snapshot).ShouldContain("STEERED");
    }

    [Test]
    public async Task User_cancel_sends_session_cancel_and_reports_the_turn_cancelled()
    {
        var provider = CreateProvider();
        using var cancellation = new CancellationTokenSource();
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new List<CliMessage>();

        var run = Task.Run(async () =>
        {
            await foreach (var message in provider.ExecuteAsync(
                               CreateOptions(),
                               "Count slowly from 1 to 60, one number per line.",
                               cancellation.Token))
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
        });

        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(30));
        cancellation.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(30));

        List<CliMessage> snapshot;
        lock (messages)
        {
            snapshot = messages.ToList();
        }

        var cancelled = snapshot.Single(message => message.Type == "terminal.cancelled");
        cancelled.Content.GetProperty("reason").GetString().ShouldBe(GrokAcpMessageMapper.UserCancelledReason);
    }

    [Test]
    public async Task Permission_request_is_rejected_by_default_and_the_turn_is_reported_as_permission_rejected()
    {
        var messages = await CollectAsync(CreateProvider().ExecuteAsync(CreateOptions(), "PERMISSION to write"));

        AssistantText(messages).ShouldBe("rejected");
        var cancelled = messages.Single(message => message.Type == "terminal.cancelled");
        cancelled.Content.GetProperty("reason").GetString().ShouldBe(GrokAcpMessageMapper.PermissionRejectedReason);
    }

    [Test]
    public async Task Permission_request_passes_the_users_allow_choice_to_the_agent()
    {
        var options = CreateOptions() with
        {
            PermissionDecisionHandler = (_, _) => Task.FromResult<AcpPermissionDecision?>(AcpPermissionDecision.Select("allow-once"))
        };

        var messages = await CollectAsync(CreateProvider().ExecuteAsync(options, "PERMISSION to write"));

        AssistantText(messages).ShouldBe("allowed");
        messages.Select(message => message.Type).ShouldContain("terminal.completed");
    }

    [Test]
    public async Task Unknown_extension_notification_is_passed_through_and_the_stream_completes()
    {
        var messages = await CollectAsync(CreateProvider().ExecuteAsync(CreateOptions(), "UNKNOWN_EXTENSION please"));

        messages.Select(message => message.Type).ShouldContain("session.notification");
        messages.Select(message => message.Type).ShouldContain("terminal.completed");
        AssistantText(messages).ShouldBe("pong");
    }

    [Test]
    public async Task Resume_uses_session_load_and_reports_session_resumed_with_the_same_id()
    {
        var messages = await CollectAsync(CreateProvider().ExecuteAsync(
            CreateOptions() with { SessionId = FixtureSessionId },
            "Reply with exactly the word pong"));

        messages[0].Type.ShouldBe("session.resumed");
        messages[0].Content.GetProperty("session_id").GetString().ShouldBe(FixtureSessionId);
        messages.Select(message => message.Type).ShouldContain("terminal.completed");
    }

    [Test]
    public async Task Resume_does_not_pass_the_replayed_history_on_as_output_of_the_resumed_turn()
    {
        var messages = await CollectAsync(CreateProvider().ExecuteAsync(
            CreateOptions() with { SessionId = FixtureSessionId },
            "Reply with exactly the word pong"));

        AssistantText(messages).ShouldNotContain("REPLAYED-HISTORY");
        AssistantText(messages).ShouldBe("pong");
    }

    [Test]
    public async Task Resume_is_refused_without_a_run_when_the_agent_does_not_advertise_load_session()
    {
        var options = CreateOptions(new Dictionary<string, string?> { ["GROK_FIXTURE_NO_LOAD_SESSION"] = "1" }) with
        {
            SessionId = FixtureSessionId
        };

        await Should.ThrowAsync<NotSupportedException>(async () =>
            await CollectAsync(CreateProvider().ExecuteAsync(options, "Reply with exactly the word pong")));
    }

    [Test]
    public async Task Image_is_sent_as_an_inline_block_when_the_agent_advertises_image_prompts()
    {
        var options = CreateOptions() with
        {
            ImageAttachments = [new GrokImageAttachment("image/png", [0x89, 0x50, 0x4E, 0x47])]
        };

        var messages = await CollectAsync(CreateProvider().ExecuteAsync(options, "Describe the image"));

        AssistantText(messages).ShouldBe("image:1");
        messages.Select(message => message.Type).ShouldContain("terminal.completed");
    }

    [Test]
    public async Task Plugin_directory_reaches_the_agent_argv_before_the_stdio_argument()
    {
        var argvFile = Path.Combine(Path.GetTempPath(), $"grok-argv-{Guid.NewGuid():N}.txt");
        var pluginDirectory = Path.Combine(Path.GetTempPath(), $"grok-plugin-{Guid.NewGuid():N}");
        try
        {
            var options = CreateOptions(new Dictionary<string, string?> { ["GROK_FIXTURE_ARGV_FILE"] = argvFile }) with
            {
                PluginDirectory = pluginDirectory
            };

            await CollectAsync(CreateProvider().ExecuteAsync(options, "Reply with exactly the word pong"));

            var argv = (await File.ReadAllLinesAsync(argvFile)).ToArray();
            argv.ShouldBe(["agent", "--plugin-dir", Path.GetFullPath(pluginDirectory), "stdio"]);
        }
        finally
        {
            File.Delete(argvFile);
        }
    }

    private const string FixtureSessionId = "fixture-session-1";

    private static GrokProvider CreateProvider()
    {
        return new GrokProvider(new CliExecutableResolver(), new CliProcessManager(), null);
    }

    private static GrokOptions CreateOptions(IReadOnlyDictionary<string, string?>? environment = null)
    {
        return new GrokOptions
        {
            ExecutablePath = FixturePath(),
            WorkingDirectory = Path.GetTempPath(),
            EnvironmentVariables = environment ?? new Dictionary<string, string?>(),
            StartupTimeout = TimeSpan.FromSeconds(30)
        };
    }

    private static string FixturePath()
    {
        var name = OperatingSystem.IsWindows() ? "HagiCode.Libs.Grok.StdioFixture.exe" : "HagiCode.Libs.Grok.StdioFixture";
        var path = Path.Combine(AppContext.BaseDirectory, name);
        File.Exists(path).ShouldBeTrue($"The fixture apphost was not copied to the test output: {path}");
        return path;
    }

    private static string AssistantText(IEnumerable<CliMessage> messages)
    {
        return string.Concat(messages
            .Where(message => message.Type == "assistant")
            .Select(message => message.Content.GetProperty("text").GetString()))
            .Trim();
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
}
