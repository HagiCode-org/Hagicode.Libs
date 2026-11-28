using System.Text;
using System.Text.Json;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Process;
using HagiCode.Libs.Core.Transport;
using HagiCode.Libs.Providers.Pi;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

// Pi 1.7.0 RPC verification (openspec verify-pi-170-provider-json-rpc-integration, tasks 3.1, 3.2, 3.4 and 4.3). The frames come
// from Fixtures/Pi/pi170-rpc-*.jsonl, recorded from pi 1.7.0 on 2026-11-28 through a local OpenAI-compatible mock (no model, no
// credentials). None of these tests needs pi: the process is replayed from the recorded lines.
public sealed class PiRpc170VerificationTests
{
    private const string SessionId = "01a20000-0000-7000-8000-000000000001";
    private const string AssistantText = "Hello from the fake provider.";

    [Test]
    public async Task Run_reports_its_session_and_streams_its_messages_without_an_extension_lifecycle_event()
    {
        var run = LoadRun("pi170-rpc-text");
        var process = ReplayRpcProcess.FromLines(run.StandardOutput);
        var provider = new ReplayProvider(process);

        var messages = await CollectAsync(provider, Options(), "Say hello");

        messages.Any(message => message.Type == "session.started" && message.Content.GetRawText().Contains(SessionId, StringComparison.Ordinal)).ShouldBeTrue();
        AssistantTexts(messages).ShouldBe([AssistantText]);
        messages.Last().Type.ShouldBe("terminal.completed");
        messages.Any(message => message.Type == "terminal.failed").ShouldBeFalse();
        process.Written.ShouldContain(line => line.Contains("\"type\":\"get_state\"", StringComparison.Ordinal));
        process.Written.ShouldContain(line => line.Contains("\"type\":\"prompt\"", StringComparison.Ordinal) && line.Contains("Say hello", StringComparison.Ordinal));
    }

    [Test]
    public async Task Entry_appended_records_from_the_extension_are_ignored_and_do_not_change_the_run()
    {
        // The capture carries entry_appended before the get_state reply. It is not mapped, so the run matches the one without it.
        var baseline = await CollectAsync(new ReplayProvider(ReplayRpcProcess.FromLines(LoadRun("pi170-rpc-text").StandardOutput)), Options(), "Say hello");
        var run = LoadRun("pi170-rpc-session-start");
        run.StandardOutput.Count(line => line.Contains("\"type\":\"entry_appended\"", StringComparison.Ordinal)).ShouldBe(1);

        var messages = await CollectAsync(new ReplayProvider(ReplayRpcProcess.FromLines(run.StandardOutput)), Options(), "Say hello");

        messages.Select(static message => message.Type).ShouldBe(baseline.Select(static message => message.Type));
        AssistantTexts(messages).ShouldBe([AssistantText]);
        messages.Any(message => message.Type == "terminal.failed").ShouldBeFalse();
        messages.Any(message => message.Content.GetRawText().Contains("capture-note", StringComparison.Ordinal)).ShouldBeFalse();
    }

    [Test]
    public async Task Records_that_are_neither_responses_dialogs_boundaries_nor_mapped_events_are_ignored()
    {
        var lines = LoadRun("pi170-rpc-text").StandardOutput;
        var baseline = await CollectAsync(new ReplayProvider(ReplayRpcProcess.FromLines(lines)), Options(), "Say hello");
        var unknownRecord = JsonSerializer.Serialize(new { type = "extension_custom_record", payload = new { note = "not mapped" } });
        var withUnknown = lines.Take(2).Append(unknownRecord).Concat(lines.Skip(2)).ToArray();

        var messages = await CollectAsync(new ReplayProvider(ReplayRpcProcess.FromLines(withUnknown)), Options(), "Say hello");

        messages.Select(static message => message.Type).ShouldBe(baseline.Select(static message => message.Type));
        messages.Any(message => message.Type == "terminal.failed").ShouldBeFalse();
    }

    [Test]
    public async Task One_record_delivered_in_small_chunks_is_handled_once_and_yields_the_same_messages_as_one_chunk()
    {
        var bytes = Encoding.UTF8.GetBytes(string.Join('\n', LoadRun("pi170-rpc-text").StandardOutput) + "\n");

        var single = await CollectAsync(new ReplayProvider(new ReplayRpcProcess(new MemoryStream(bytes))), Options(), "Say hello");
        var chunked = await CollectAsync(new ReplayProvider(new ReplayRpcProcess(new ChunkedStream(bytes, chunkSize: 3))), Options(), "Say hello");

        chunked.Select(Describe).ShouldBe(single.Select(Describe));
        AssistantTexts(chunked).Count.ShouldBe(1);
        chunked.Count(static message => message.Type == "terminal.completed").ShouldBe(1);
    }

    [Test]
    public async Task Invalid_models_json_ending_the_run_yields_terminal_failed_with_the_original_diagnostic()
    {
        // pi 1.7.0 exits 1 before it answers get_state; the diagnostic is on standard error.
        var run = LoadRun("pi170-rpc-models-invalid");
        run.ExitCode.ShouldBe(1);
        run.StandardOutput.ShouldBeEmpty();
        var process = ReplayRpcProcess.FromLines([], standardError: run.StandardError, exitCode: run.ExitCode);

        var messages = await CollectAsync(new ReplayProvider(process), Options(), "Say hello");

        var failed = messages.Single(static message => message.Type == "terminal.failed");
        failed.Content.GetProperty("text").GetString().ShouldContain("providers.mock.models.0.contextWindow: must be number");
        failed.Content.GetProperty("stderr").GetString().ShouldContain("contextWindow: must be number");
        failed.Content.GetProperty("exit_code").GetInt32().ShouldBe(1);
    }

    private static PiOptions Options()
    {
        return new PiOptions
        {
            Model = "mock-model",
            Provider = "mock",
            NoSession = true,
            // A handler makes the run an RPC run; no dialog is asked in these replays.
            UserInputHandler = static (_, _) => Task.FromResult<PiUserInputResponse?>(null)
        };
    }

    private static RecordedRun LoadRun(string name)
    {
        var standardOutput = new List<string>();
        var standardError = new StringBuilder();
        var exitCode = 0;
        foreach (var line in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Pi", $"{name}.jsonl")))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            switch (root.GetProperty("dir").GetString())
            {
                case "stdout":
                    standardOutput.Add(root.GetProperty("frame").GetRawText());
                    break;
                case "stderr":
                    standardError.Append(root.GetProperty("text").GetString());
                    break;
                case "exit":
                    exitCode = root.GetProperty("code").GetInt32();
                    break;
            }
        }

        return new RecordedRun(standardOutput, standardError.ToString(), exitCode);
    }

    private static async Task<List<CliMessage>> CollectAsync(ReplayProvider provider, PiOptions options, string prompt)
    {
        var messages = new List<CliMessage>();
        await foreach (var message in provider.ExecuteAsync(options, prompt))
        {
            messages.Add(message);
        }

        return messages;
    }

    private static IReadOnlyList<string?> AssistantTexts(IEnumerable<CliMessage> messages)
    {
        return messages
            .Where(static message => message.Type == "assistant")
            .Select(static message => message.Content.GetProperty("text").GetString())
            .ToArray();
    }

    private static string Describe(CliMessage message) => $"{message.Type} {message.Content.GetRawText()}";

    private sealed record RecordedRun(IReadOnlyList<string> StandardOutput, string StandardError, int ExitCode);

    /// <summary>
    /// Stands in for <c>pi --mode rpc</c>: its standard output is read from a stream through a line reader, as the process
    /// handle does, and the lines the provider writes are recorded. Nothing is answered; the recorded lines are the answers.
    /// </summary>
    private sealed class ReplayRpcProcess : IPiRpcProcess
    {
        private readonly StreamReader _standardOutput;
        private readonly string _standardError;
        private readonly int _exitCode;
        private readonly List<string> _written = [];
        private readonly object _gate = new();

        public ReplayRpcProcess(Stream standardOutput, string standardError = "", int exitCode = 0)
        {
            _standardOutput = new StreamReader(standardOutput, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
            _standardError = standardError;
            _exitCode = exitCode;
        }

        public static ReplayRpcProcess FromLines(IEnumerable<string> lines, string standardError = "", int exitCode = 0)
        {
            var text = string.Concat(lines.Select(static line => line + "\n"));
            return new ReplayRpcProcess(new MemoryStream(Encoding.UTF8.GetBytes(text)), standardError, exitCode);
        }

        public IReadOnlyList<string> Written
        {
            get
            {
                lock (_gate)
                {
                    return [.. _written];
                }
            }
        }

        public Task<string> StandardError => Task.FromResult(_standardError);

        public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            return new ValueTask<string?>(_standardOutput.ReadLineAsync(cancellationToken).AsTask());
        }

        public ValueTask WriteLineAsync(string line, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                _written.Add(line);
            }

            return ValueTask.CompletedTask;
        }

        public void CloseInput()
        {
        }

        public Task<int> WaitForExitAsync(CancellationToken cancellationToken) => Task.FromResult(_exitCode);

        public Task StopAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _standardOutput.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A read-only stream that returns at most <paramref name="chunkSize" /> bytes per read, as a pipe may.</summary>
    private sealed class ChunkedStream(byte[] bytes, int chunkSize) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = bytes.Length - _position;
            if (available <= 0)
            {
                return 0;
            }

            var length = Math.Min(Math.Min(count, chunkSize), available);
            Array.Copy(bytes, _position, buffer, offset, length);
            _position += length;
            return length;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ReplayProvider(ReplayRpcProcess process) : PiProvider(new StubExecutableResolver(), new CliProcessManager(), null, null)
    {
        internal override ValueTask<IPiRpcProcess> StartRpcProcessAsync(ProcessStartContext startContext, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult<IPiRpcProcess>(process);
        }
    }

    private sealed class StubExecutableResolver : CliExecutableResolver
    {
        public override string? ResolveExecutablePath(string? executableName, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => executableName;

        public override string? ResolveFirstAvailablePath(IEnumerable<string> executableNames, IReadOnlyDictionary<string, string?>? environmentVariables = null)
            => executableNames.FirstOrDefault();
    }
}
