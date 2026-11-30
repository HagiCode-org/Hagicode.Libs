using System.Text.Json.Nodes;

namespace HagiCode.Libs.OpenCode.StdioFixture;

/// <summary>
/// Entry point. The scenario is chosen by the <c>OPENCODE_FIXTURE_SCENARIO</c> environment variable; the arguments are ignored so the
/// process answers to the same <c>acp</c> argument the real CLI takes.
/// </summary>
internal static class Program
{
    private const string ScenarioVariable = "OPENCODE_FIXTURE_SCENARIO";

    public static int Main()
    {
        var scenario = Environment.GetEnvironmentVariable(ScenarioVariable);
        return new FixtureAgent(string.IsNullOrWhiteSpace(scenario) ? "plain" : scenario.Trim()).Run();
    }
}
