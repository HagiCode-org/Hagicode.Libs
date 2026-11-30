using System.Text.Json;
using HagiCode.Libs.Providers.OpenCode;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

// Maps single OpenCode session/update payloads to transcript messages, without a process.
public sealed class OpenCodeAcpMapperTests
{
    private const string SessionId = "session-1";

    [Test]
    public void Agent_message_chunk_becomes_an_assistant_message_with_its_text()
    {
        var messages = OpenCodeAcpMessageMapper.MapUpdate(SessionId, Parse("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hello"}}"""));

        messages.Select(static message => message.Type).ShouldBe(["assistant"]);
        messages[0].Content.GetProperty("text").GetString().ShouldBe("Hello");
    }

    [Test]
    public void Agent_thought_chunk_becomes_a_reasoning_message()
    {
        var messages = OpenCodeAcpMessageMapper.MapUpdate(SessionId, Parse("""{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"thinking"}}"""));

        messages.Select(static message => message.Type).ShouldBe(["reasoning"]);
        messages[0].Content.GetProperty("text").GetString().ShouldBe("thinking");
    }

    [Test]
    public void Tool_call_and_its_updates_map_to_call_completed_failed_and_update_messages()
    {
        OpenCodeAcpMessageMapper.MapUpdate(SessionId, Parse("""{"sessionUpdate":"tool_call","toolCallId":"call-1","title":"read","status":"pending"}"""))
            .Select(static message => message.Type).ShouldBe(["tool.call"]);
        OpenCodeAcpMessageMapper.MapUpdate(SessionId, Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"call-1","status":"completed"}"""))
            .Select(static message => message.Type).ShouldBe(["tool.completed"]);
        OpenCodeAcpMessageMapper.MapUpdate(SessionId, Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"call-1","status":"failed"}"""))
            .Select(static message => message.Type).ShouldBe(["tool.failed"]);
        OpenCodeAcpMessageMapper.MapUpdate(SessionId, Parse("""{"sessionUpdate":"tool_call_update","toolCallId":"call-1","status":"in_progress"}"""))
            .Select(static message => message.Type).ShouldBe(["tool.update"]);
    }

    [Test]
    public void Child_session_marker_on_the_update_is_recognised_so_the_provider_keeps_it_out_of_the_transcript()
    {
        // The provider checks IsChildSessionUpdate before mapping; the tracker observes the update instead.
        var update = Parse("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"child"},"_meta":{"opencode/child-session":{"id":"child-1"}}}""");

        OpenCodeAcpMessageMapper.IsChildSessionUpdate(default, update).ShouldBeTrue();
    }

    [Test]
    public void Child_session_marker_on_the_notification_params_is_recognised_too()
    {
        var parameters = Parse("""{"sessionId":"session-1","_meta":{"opencode/child-session":{"id":"child-2"}}}""");
        var update = Parse("""{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"child thought"}}""");

        OpenCodeAcpMessageMapper.IsChildSessionUpdate(parameters, update).ShouldBeTrue();
    }

    [Test]
    public void Updates_that_carry_no_transcript_text_map_to_nothing()
    {
        OpenCodeAcpMessageMapper.MapUpdate(SessionId, Parse("""{"sessionUpdate":"config_option_update","configOptions":[]}""")).ShouldBeEmpty();
        OpenCodeAcpMessageMapper.MapUpdate(SessionId, Parse("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":""}}""")).ShouldBeEmpty();
    }

    [Test]
    public void Resumed_session_is_announced_as_session_resumed()
    {
        var message = OpenCodeAcpMessageMapper.CreateSessionLifecycleMessage(SessionId, "resumed", SessionId, imagesSupported: true);

        message.Type.ShouldBe("session.resumed");
        message.Content.GetProperty("resumed").GetBoolean().ShouldBeTrue();
        message.Content.GetProperty("imagesSupported").GetBoolean().ShouldBeTrue();
    }

    [Test]
    public void Restarted_session_is_announced_as_session_started_with_the_requested_id()
    {
        var message = OpenCodeAcpMessageMapper.CreateSessionLifecycleMessage(SessionId, "restarted", "gone-session", imagesSupported: false);

        message.Type.ShouldBe("session.started");
        message.Content.GetProperty("restarted").GetBoolean().ShouldBeTrue();
        message.Content.GetProperty("requested_session_id").GetString().ShouldBe("gone-session");
    }

    [Test]
    public void Terminal_message_carries_the_stop_reason_text_and_usage_when_present()
    {
        var usage = Parse("""{"inputTokens":10,"outputTokens":5,"totalTokens":15,"thoughtTokens":2,"cachedReadTokens":1}""");

        var withUsage = OpenCodeAcpMessageMapper.CreateTerminalMessage(SessionId, "end_turn", "Done", usage);
        var withoutUsage = OpenCodeAcpMessageMapper.CreateTerminalMessage(SessionId, "cancelled", "", null);

        withUsage.Type.ShouldBe("terminal.completed");
        withUsage.Content.GetProperty("stop_reason").GetString().ShouldBe("end_turn");
        withUsage.Content.GetProperty("text").GetString().ShouldBe("Done");
        withUsage.Content.TryGetProperty("usage", out _).ShouldBeTrue();
        withoutUsage.Content.GetProperty("stop_reason").GetString().ShouldBe("cancelled");
        withoutUsage.Content.TryGetProperty("usage", out _).ShouldBeFalse();
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
