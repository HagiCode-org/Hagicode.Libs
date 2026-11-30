using System.Text.Json;
using HagiCode.Libs.Core.AgentWork;
using HagiCode.Libs.Providers.OpenCode;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

// The subagent bookkeeping of one OpenCode turn, driven by updates without a process.
public sealed class OpenCodeAgentWorkTrackerTests
{
    private const string PromptedSession = "session-1";

    [Test]
    public void Subagent_tool_call_announces_one_active_item_and_an_unchanged_list_returns_no_snapshot()
    {
        var tracker = new OpenCodeAgentWorkTracker(PromptedSession);

        tracker.ObserveUpdate(Parse("""{"sessionId":"session-1"}"""), SubagentToolCall("child-1"));

        tracker.HasChildren.ShouldBeTrue();
        tracker.HasActiveWork.ShouldBeTrue();
        var first = tracker.TakeSnapshot();
        first.ShouldNotBeNull();
        first!.Items.Count.ShouldBe(1);
        first.Items[0].Kind.ShouldBe(AgentWorkKinds.Subagent);
        first.Items[0].Status.ShouldBe(AgentWorkStatuses.Running);
        tracker.TakeSnapshot().ShouldBeNull();
    }

    [Test]
    public void A_turn_without_subagents_yields_no_snapshot()
    {
        var tracker = new OpenCodeAgentWorkTracker(PromptedSession);

        tracker.ObserveUpdate(Parse("""{"sessionId":"session-1"}"""), Parse("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"hi"}}"""));

        tracker.HasChildren.ShouldBeFalse();
        tracker.TakeSnapshot().ShouldBeNull();
    }

    [Test]
    public void Late_untagged_agent_message_after_the_prompt_completed_completes_the_active_child()
    {
        var tracker = new OpenCodeAgentWorkTracker(PromptedSession);
        tracker.ObserveUpdate(Parse("""{"sessionId":"session-1"}"""), SubagentToolCall("child-1"));
        tracker.MarkPromptCompleted();

        tracker.ObserveUpdate(Parse("""{"sessionId":"session-1"}"""), Parse("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"child result"}}"""));

        tracker.HasActiveWork.ShouldBeFalse();
        var snapshot = tracker.TakeSnapshot();
        snapshot.ShouldNotBeNull();
        snapshot!.Items[0].Status.ShouldBe(AgentWorkStatuses.Completed);
        snapshot.Items[0].Summary.ShouldBe("child result");
    }

    [Test]
    public void Untagged_agent_message_before_the_prompt_completed_does_not_complete_the_child()
    {
        var tracker = new OpenCodeAgentWorkTracker(PromptedSession);
        tracker.ObserveUpdate(Parse("""{"sessionId":"session-1"}"""), SubagentToolCall("child-1"));

        tracker.ObserveUpdate(Parse("""{"sessionId":"session-1"}"""), Parse("""{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"still working"}}"""));

        tracker.HasActiveWork.ShouldBeTrue();
    }

    [Test]
    public void Child_metadata_marks_its_own_session_and_does_not_complete_the_child_by_text()
    {
        var tracker = new OpenCodeAgentWorkTracker(PromptedSession);
        tracker.ObserveUpdate(Parse("""{"sessionId":"session-1"}"""), SubagentToolCall("child-1"));
        tracker.MarkPromptCompleted();

        var childUpdate = Parse("""{"sessionUpdate":"agent_thought_chunk","content":{"type":"text","text":"scanning"},"_meta":{"opencode/child-session":{"id":"child-1","title":"scan repo"}}}""");
        tracker.ObserveUpdate(Parse("""{"sessionId":"session-1"}"""), childUpdate);

        tracker.HasChildren.ShouldBeTrue();
        tracker.HasActiveWork.ShouldBeTrue();
    }

    [Test]
    public void Stopping_the_turn_stops_every_active_child_and_ends_the_hold()
    {
        var tracker = new OpenCodeAgentWorkTracker(PromptedSession);
        tracker.ObserveUpdate(Parse("""{"sessionId":"session-1"}"""), SubagentToolCall("child-1"));
        tracker.HoldActive();

        tracker.StopActive();
        tracker.ReleaseHold();

        tracker.HasActiveWork.ShouldBeFalse();
        var snapshot = tracker.TakeSnapshot();
        snapshot.ShouldNotBeNull();
        snapshot!.Items[0].Status.ShouldBe(AgentWorkStatuses.Stopped);
    }

    [Test]
    public void Wait_timeout_must_be_positive_or_infinite()
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new OpenCodeAgentWorkTurn(static _ => { }, TimeSpan.Zero, TimeSpan.FromSeconds(2)).Validate());

        Should.NotThrow(() => new OpenCodeAgentWorkTurn(static _ => { }, Timeout.InfiniteTimeSpan, TimeSpan.FromSeconds(2)).Validate());
    }

    private static JsonElement SubagentToolCall(string childSessionId)
    {
        return Parse(
            "{\"sessionUpdate\":\"tool_call\",\"toolCallId\":\"task-1\",\"title\":\"subagent\",\"kind\":\"other\",\"status\":\"in_progress\"," +
            "\"rawInput\":{\"subagent_type\":\"explore\",\"description\":\"scan repo\"}," +
            "\"rawOutput\":{\"metadata\":{\"sessionID\":\"" + childSessionId + "\"}}}");
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
