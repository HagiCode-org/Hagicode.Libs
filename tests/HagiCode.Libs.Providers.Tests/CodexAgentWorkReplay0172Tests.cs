using System.Text.Json;
using System.Text.Json.Nodes;
using HagiCode.Libs.Core.AgentWork;
using HagiCode.Libs.Providers.Codex.AppServer;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

/// <summary>
/// Replays the subagent notifications captured from codex-cli 0.172.0 through <see cref="CodexAgentWorkTracker"/> and checks
/// the item identity, parent, status mapping, usage and no-transcript-leak rules of the codex-agent-work-tracking spec.
/// </summary>
public sealed class CodexAgentWorkReplay0172Tests
{
    private const string Fixture = "subagent-run-codex-0.172.0.json";

    [Test]
    public void Captured_0172_subagent_run_yields_one_completed_subagent_item_under_the_main_run()
    {
        var capture = LoadCapture();
        var tracker = new CodexAgentWorkTracker();

        foreach (var notification in capture.Notifications)
        {
            Feed(tracker, notification);
        }

        var items = tracker.TakeSnapshot().ShouldNotBeNull().Items;
        items.Count.ShouldBe(1, "the 'completed' activity names the same child thread and must not create a second item");
        var item = items.Single();
        item.Id.ShouldBe("codex:" + capture.ChildThreadId);
        item.Kind.ShouldBe(AgentWorkKinds.Subagent);
        item.ParentId.ShouldBeNull("the spawner is the main run, which is not an agent work item");
        item.Status.ShouldBe(AgentWorkStatuses.Completed);
        item.Title.ShouldBe("/root/child");
        item.Summary.ShouldBe("child", "the summary is the child's final agent message, nothing else");
        item.BlocksCompletion.ShouldBeFalse();
    }

    [Test]
    public void Captured_0172_child_usage_is_the_child_threads_own_total()
    {
        var capture = LoadCapture();
        var tracker = new CodexAgentWorkTracker();
        foreach (var notification in capture.Notifications)
        {
            Feed(tracker, notification);
        }

        var expected = capture.Notifications
            .Where(notification => notification.Method == "thread/tokenUsage/updated" && IsChild(notification, capture))
            .Sum(notification => notification.Parameters["tokenUsage"]!["last"]!["totalTokens"]!.GetValue<long>());

        tracker.TakeSnapshot().ShouldNotBeNull().Items.Single().Usage.ShouldNotBeNull().TotalTokens.ShouldBe(expected);
    }

    [Test]
    public void Without_the_child_thread_notifications_the_subagent_completes_with_no_summary_or_usage()
    {
        var capture = LoadCapture();
        var tracker = new CodexAgentWorkTracker();

        // Only the spawner's own notifications: the activity lines still settle the item, but nothing is read from the child thread.
        foreach (var notification in capture.Notifications.Where(notification => !IsChild(notification, capture)))
        {
            Feed(tracker, notification);
        }

        var item = tracker.TakeSnapshot().ShouldNotBeNull().Items.Single();
        item.Id.ShouldBe("codex:" + capture.ChildThreadId);
        item.Status.ShouldBe(AgentWorkStatuses.Completed);
        item.Summary.ShouldBeNull();
        item.Usage.ShouldBeNull();
    }

    private static void Feed(CodexAgentWorkTracker tracker, CapturedNotification notification)
    {
        using var document = JsonDocument.Parse(notification.Parameters.ToJsonString());
        tracker.Observe(notification.Method, document.RootElement);
    }

    private static bool IsChild(CapturedNotification notification, CapturedRun capture)
    {
        return string.Equals(notification.Parameters["threadId"]?.GetValue<string>(), capture.ChildThreadId, StringComparison.Ordinal);
    }

    private static CapturedRun LoadCapture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Codex", "AppServer", Fixture);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var notifications = new List<CapturedNotification>();
        foreach (var entry in document.RootElement.GetProperty("notifications").EnumerateArray())
        {
            var parameters = JsonNode.Parse(entry.GetProperty("params").GetRawText())!.AsObject();
            notifications.Add(new CapturedNotification(entry.GetProperty("method").GetString()!, parameters));
        }

        // The child thread is the agentThreadId of the first "started" subagent activity.
        var childThreadId = notifications
            .Where(notification => notification.Method == "item/started"
                && notification.Parameters["item"]?["type"]?.GetValue<string>() == "subAgentActivity")
            .Select(notification => notification.Parameters["item"]!["agentThreadId"]!.GetValue<string>())
            .First();

        return new CapturedRun(childThreadId, notifications);
    }

    private sealed record CapturedNotification(string Method, JsonObject Parameters);

    private sealed record CapturedRun(string ChildThreadId, IReadOnlyList<CapturedNotification> Notifications);
}
