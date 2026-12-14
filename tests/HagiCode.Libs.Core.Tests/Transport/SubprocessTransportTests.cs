using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Shouldly;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;

namespace HagiCode.Libs.Core.Tests.Transport;

[Category("Integration")]
public sealed class SubprocessTransportTests
{
    [Test]
    public async Task SubprocessTransport_sends_and_receives_json_lines()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments =
            [
                "-lc",
                "while IFS= read -r line; do printf '%s\\n' \"$line\"; printf '%s' \"$line\" | grep -q '\"type\":\"result\"' && break; done"
            ]
        });

        await transport.ConnectAsync();
        await transport.SendAsync(new CliMessage("assistant", JsonSerializer.SerializeToElement(new { text = "hello" })));
        await transport.SendAsync(new CliMessage("result", JsonSerializer.SerializeToElement(new { done = true })));

        var messages = new List<CliMessage>();
        await foreach (var message in transport.ReceiveAsync())
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["assistant", "result"]);
    }

    [Test]
    public async Task SubprocessTransport_tolerates_utf8_bom_prefix_on_first_output_line()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments =
            [
                "-lc",
                "printf '\\357\\273\\277{\"type\":\"assistant\",\"text\":\"hello\"}\\n'; printf '{\"type\":\"result\",\"done\":true}\\n'"
            ]
        });

        await transport.ConnectAsync();

        var messages = new List<CliMessage>();
        await foreach (var message in transport.ReceiveAsync())
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["assistant", "result"]);
        messages[0].Content.GetProperty("text").GetString().ShouldBe("hello");
    }

    [Test]
    public async Task SubprocessTransport_uses_payload_time_or_read_time_as_event_timestamp()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments =
            [
                "-lc",
                "printf '{\"type\":\"assistant\",\"timestamp\":\"2020-01-02T03:04:05Z\"}\\n'; printf '{\"type\":\"result\",\"done\":true}\\n'"
            ]
        });

        var before = DateTimeOffset.UtcNow;
        await transport.ConnectAsync();

        var messages = new List<CliMessage>();
        await foreach (var message in transport.ReceiveAsync())
        {
            messages.Add(message);
        }

        messages[0].EventTimestamp.ShouldBe(new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero));
        messages[1].EventTimestamp.ShouldBeGreaterThanOrEqualTo(before);
        messages[1].EventTimestamp.Offset.ShouldBe(TimeSpan.Zero);
    }

    [Test]
    public async Task SubprocessTransport_rejects_send_before_connect()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-lc", "cat"]
        });

        var action = async () => await transport.SendAsync(new CliMessage("user", JsonSerializer.SerializeToElement(new { text = "oops" })));

        await Should.ThrowAsync<InvalidOperationException>(action());
    }

    [Test]
    public async Task SubprocessTransport_windows_batch_shim_under_whitespace_path_preserves_messages()
    {
        var manager = new WindowsBatchRecordingCliProcessManager(
            @"C:\Program Files\Anthropic\claude.cmd",
            "while IFS= read -r line; do printf '%s\\n' \"$line\"; printf '%s' \"$line\" | grep -q '\"type\":\"result\"' && break; done");
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "claude",
            Arguments = ["--output-format", "stream-json", "--append-system-prompt", "reply in Chinese"]
        });

        await transport.ConnectAsync();
        await transport.SendAsync(new CliMessage("assistant", JsonSerializer.SerializeToElement(new { text = "hello" })));
        await transport.SendAsync(new CliMessage("result", JsonSerializer.SerializeToElement(new { done = true })));

        var messages = new List<CliMessage>();
        await foreach (var message in transport.ReceiveAsync())
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["assistant", "result"]);
        manager.LastStartInfo.ShouldNotBeNull();
        manager.LastStartInfo.FileName.ShouldBe(Path.Combine(System.Environment.SystemDirectory, "cmd.exe"));
        manager.LastStartInfo.Arguments.ShouldBe("/d /v:off /s /c \"\"C:\\Program Files\\Anthropic\\claude.cmd\" --output-format stream-json --append-system-prompt \"reply in Chinese\"\"");
        manager.LastStartInfo.ArgumentList.ShouldBeEmpty();
        manager.LastStartInfo.StandardErrorEncoding.ShouldNotBeNull();
        manager.LastStartInfo.StandardErrorEncoding.WebName.ShouldBe(Encoding.Unicode.WebName);
    }

    [Test]
    public async Task SubprocessTransport_preserves_non_zero_exit_diagnostics_for_unrelated_failures()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-lc", "printf 'startup failed' >&2; exit 23"]
        });

        await transport.ConnectAsync();

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in transport.ReceiveAsync())
            {
            }
        });

        exception.Message.ShouldContain("code 23");
        exception.Message.ShouldContain("startup failed");
    }

    [Test]
    public async Task SubprocessTransport_names_the_signal_and_pid_when_the_process_is_killed()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Exit codes above 128 only encode a signal on POSIX platforms.");
        }

        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-c", "kill -9 $$"]
        });

        await transport.ConnectAsync();

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in transport.ReceiveAsync())
            {
            }
        });

        exception.Message.ShouldContain("code 137");
        exception.Message.ShouldContain("signal 9 SIGKILL");
        exception.Message.ShouldContain("pid ");
    }

    [Test]
    public async Task SubprocessTransport_waits_for_non_zero_exit_after_stdout_closes()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-lc", "exec 1>&-; sleep 0.5; printf 'auth required' >&2; exit 23"]
        });

        await transport.ConnectAsync();

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in transport.ReceiveAsync())
            {
            }
        });

        exception.Message.ShouldContain("code 23");
        exception.Message.ShouldContain("auth required");
    }

    [Test]
    public async Task SubprocessTransport_surfaces_exit_diagnostics_when_send_fails_after_process_exits()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-lc", "printf 'auth required' >&2; exit 23"]
        });

        await transport.ConnectAsync();

        // A login shell can take a while to start and exit, so keep sending until the exit is observed.
        InvalidOperationException? exception = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (exception is null && DateTime.UtcNow < deadline)
        {
            try
            {
                await transport.SendAsync(new CliMessage("user", JsonSerializer.SerializeToElement(new { text = "hello" })));
                await Task.Delay(50);
            }
            catch (InvalidOperationException ex)
            {
                exception = ex;
            }
        }

        exception.ShouldNotBeNull();
        exception.Message.ShouldContain("code 23");
        exception.Message.ShouldContain("auth required");
    }

    [Test]
    public async Task SubprocessTransport_natural_eof_with_zero_exit_completes()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-lc", "printf '{\"type\":\"result\",\"done\":true}\\n'; exit 0"]
        });

        await transport.ConnectAsync();

        var messages = new List<CliMessage>();
        await foreach (var message in transport.ReceiveAsync())
        {
            messages.Add(message);
        }

        messages.Select(static message => message.Type).ShouldBe(["result"]);
    }

    [Test]
    public async Task SubprocessTransport_cancellation_while_waiting_for_output_throws()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-lc", "sleep 30"]
        });

        await transport.ConnectAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Should.ThrowAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in transport.ReceiveAsync(cancellation.Token))
            {
            }
        });
    }

    [Test]
    public async Task SubprocessTransport_cancellation_between_yielded_messages_throws()
    {
        var manager = new CliProcessManager();
        await using var transport = new SubprocessTransport(manager, new ProcessStartContext
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-lc", "printf '{\"type\":\"assistant\",\"text\":\"first\"}\\n{\"type\":\"assistant\",\"text\":\"second\"}\\n'; sleep 30"]
        });

        await transport.ConnectAsync();
        using var cancellation = new CancellationTokenSource();
        await using var messages = transport.ReceiveAsync(cancellation.Token).GetAsyncEnumerator();

        (await messages.MoveNextAsync()).ShouldBeTrue();
        cancellation.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(async () => await messages.MoveNextAsync());
    }

    private sealed class WindowsBatchRecordingCliProcessManager(string resolvedExecutablePath, string shellCommand) : CliProcessManager
    {
        public ProcessStartInfo? LastStartInfo { get; private set; }

        protected override bool IsWindows() => true;

        protected override string ResolveExecutablePath(string executablePath, IReadOnlyDictionary<string, string?>? environmentVariables)
            => resolvedExecutablePath;

        protected override Encoding ResolveWindowsBatchStandardErrorEncoding(Encoding fallbackEncoding)
            => Encoding.Unicode;

        public override ValueTask<CliProcessHandle> StartAsync(ProcessStartContext context, CancellationToken cancellationToken = default)
        {
            LastStartInfo = CreateStartInfo(context);

            var process = new System.Diagnostics.Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "/bin/sh",
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.StartInfo.ArgumentList.Add("-lc");
            process.StartInfo.ArgumentList.Add(shellCommand);

            if (!process.Start())
            {
                throw new InvalidOperationException("Failed to start the transport test subprocess.");
            }

            return ValueTask.FromResult(new CliProcessHandle(
                process,
                process.StandardInput,
                process.StandardOutput,
                process.StandardError));
        }
    }
}
