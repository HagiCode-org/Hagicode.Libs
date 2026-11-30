using System.Text.Json;
using HagiCode.Libs.Providers.OpenCode;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

// Replays the sanitized OpenCode v2.4.2 wire recordings (Fixtures/OpenCode/v2.4.2) through the ACP update mapper,
// one session/update at a time, and checks the transcript type each recorded update kind produces.
public sealed class OpenCodeRecordedWireMapperTests
{
    private static readonly string FixtureRoot = Path.Combine(AppContext.BaseDirectory, "Fixtures", "OpenCode", "v2.4.2");

    [Test]
    public void Every_recorded_update_kind_maps_to_the_expected_transcript_type()
    {
        var seen = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var (sessionId, update, status) in RecordedUpdates())
        {
            var kind = Kind(update, status);
            var types = OpenCodeAcpMessageMapper.MapUpdate(sessionId, update).Select(static message => message.Type).ToList();
            if (!seen.TryGetValue(kind, out var set)) seen[kind] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(string.Join("+", types));
        }

        seen.Keys.ShouldBeSubsetOf(["agent_message_chunk", "agent_thought_chunk", "tool_call", "tool_call:completed", "tool_call:failed", "tool_call:in_progress", "tool_call_update", "usage_update", "available_commands_update", "config_option_update"]);
        seen["agent_message_chunk"].ShouldBe(["assistant"]);
        seen["agent_thought_chunk"].ShouldBe(["reasoning"]);
        seen["tool_call"].ShouldBe(["tool.call"]);
        seen["tool_call:completed"].ShouldBe(["tool.completed"]);
        seen["tool_call:failed"].ShouldBe(["tool.failed"]);
        seen["tool_call:in_progress"].ShouldBe(["tool.update"]);
        seen["usage_update"].ShouldBe([""]);
    }

    [Test]
    public void The_recordings_cover_each_scenario_the_design_lists()
    {
        var files = Directory.GetFiles(FixtureRoot, "*.jsonl").Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.Ordinal);

        files.ShouldContain("probe-initialize-session-new");
        files.ShouldContain("prompt-config-accept-reject");
        files.ShouldContain("resume-and-unknown-session");
        files.ShouldContain("steer-injected");
        files.ShouldContain("cancel-shell-tool");
        files.ShouldContain("permission-once");
        files.ShouldContain("question-form-decline-free");
        files.ShouldContain("image-block-text-model");
    }

    private static string Kind(JsonElement update, string? status)
    {
        var kind = update.GetProperty("sessionUpdate").GetString()!;
        return kind == "tool_call_update" ? $"tool_call:{status}" : kind;
    }

    private static IEnumerable<(string SessionId, JsonElement Update, string? Status)> RecordedUpdates()
    {
        foreach (var file in Directory.GetFiles(FixtureRoot, "*.jsonl").OrderBy(static path => path, StringComparer.Ordinal))
        {
            foreach (var line in File.ReadLines(file))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var root = JsonDocument.Parse(line).RootElement;
                if (!root.TryGetProperty("method", out var method) || method.GetString() != "session/update") continue;
                if (root.GetProperty("dir").GetString() != "in") continue;
                var parameters = root.GetProperty("params");
                var update = parameters.GetProperty("update").Clone();
                var sessionId = parameters.GetProperty("sessionId").GetString()!;
                var status = update.TryGetProperty("status", out var s) ? s.GetString() : null;
                yield return (sessionId, update, status);
            }
        }
    }
}
