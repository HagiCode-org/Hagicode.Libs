// HERMETIC: the reasoning effort reaches agy as its own `thought_level` session option, separate from the model.
using HagiCode.Libs.Providers.Antigravity;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

public sealed class AntigravityEffortFeatureTests
{
    [Test]
    public async Task Effort_is_applied_with_set_config_option_after_the_model()
    {
        var agent = new AntigravityScriptedAgent().Enqueue(AntigravityTurnScript.EndTurn(AntigravityScriptedFrames.Chunk("ok")));
        var provider = new ScriptedAntigravityProvider(agent);

        await AntigravityTestHelpers.CollectAsync(provider.ExecuteAsync(
            new AntigravityOptions { Model = "gemini-helium", Effort = "low" },
            "hello"));

        var model = agent.RequestsFor("session/set_model");
        model.Count.ShouldBe(1);
        model[0]["params"]!["modelId"]!.GetValue<string>().ShouldBe("gemini-helium");

        var effort = agent.RequestsFor("session/set_config_option");
        effort.Count.ShouldBe(1);
        effort[0]["params"]!["configId"]!.GetValue<string>().ShouldBe("thought_level");
        effort[0]["params"]!["value"]!.GetValue<string>().ShouldBe("low");

        var order = agent.SentFrames.Select(frame => frame["method"]?.GetValue<string>()).ToList();
        order.IndexOf("session/set_config_option").ShouldBeGreaterThan(order.IndexOf("session/set_model"));
    }

    [Test]
    public async Task Effort_without_a_model_still_sets_only_the_level()
    {
        var agent = new AntigravityScriptedAgent().Enqueue(AntigravityTurnScript.EndTurn(AntigravityScriptedFrames.Chunk("ok")));
        var provider = new ScriptedAntigravityProvider(agent);

        await AntigravityTestHelpers.CollectAsync(provider.ExecuteAsync(new AntigravityOptions { Effort = " xhigh " }, "hello"));

        agent.RequestsFor("session/set_model").ShouldBeEmpty();
        agent.RequestsFor("session/set_config_option")[0]["params"]!["value"]!.GetValue<string>().ShouldBe("xhigh");
    }

    [Test]
    public async Task No_effort_sends_no_set_config_option()
    {
        var agent = new AntigravityScriptedAgent().Enqueue(AntigravityTurnScript.EndTurn(AntigravityScriptedFrames.Chunk("ok")));
        var provider = new ScriptedAntigravityProvider(agent);

        await AntigravityTestHelpers.CollectAsync(provider.ExecuteAsync(new AntigravityOptions { Model = "gemini-helium" }, "hello"));

        agent.RequestsFor("session/set_config_option").ShouldBeEmpty();
    }
}
