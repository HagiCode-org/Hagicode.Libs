using System.Text.Json.Nodes;
using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Providers.OpenCode;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

// The start context of `opencode acp`: the argument, the working directory, the environment precedence and the skill paths.
public sealed class OpenCodeProcessLauncherTests
{
    private static readonly string Executable = Path.Combine(Path.GetTempPath(), "opencode-launcher-test", "opencode");

    [Test]
    public void Start_context_runs_the_acp_subcommand_in_the_given_working_directory()
    {
        var launcher = new OpenCodeProcessLauncher(new CliExecutableResolver());
        var workingDirectory = Path.Combine(Path.GetTempPath(), "opencode-launcher-work");

        var context = launcher.CreateStartContext(new OpenCodeOptions(), Executable, new Dictionary<string, string?>(), workingDirectory);

        context.ExecutablePath.ShouldBe(Executable);
        context.Arguments.ShouldBe(["acp"]);
        context.WorkingDirectory.ShouldBe(workingDirectory);
    }

    [Test]
    public void Environment_precedence_is_run_values_then_runtime_then_configured_values()
    {
        var launcher = new OpenCodeProcessLauncher(new CliExecutableResolver());
        var options = new OpenCodeOptions
        {
            RunEnvironmentVariables = new Dictionary<string, string?> { ["HAGI_RUN_VALUE"] = "from-run", ["HAGI_SHARED"] = "run", ["HAGI_RUN_AND_RUNTIME"] = "run" },
            EnvironmentVariables = new Dictionary<string, string?> { ["HAGI_SHARED"] = "configured" },
        };
        var runtime = new Dictionary<string, string?> { ["HAGI_RUN_AND_RUNTIME"] = "runtime", ["HAGI_RUNTIME_ONLY"] = "kept" };

        var context = launcher.CreateStartContext(options, Executable, runtime, Path.GetTempPath());

        context.EnvironmentVariables["HAGI_RUN_VALUE"].ShouldBe("from-run");
        context.EnvironmentVariables["HAGI_RUNTIME_ONLY"].ShouldBe("kept");
        context.EnvironmentVariables["HAGI_RUN_AND_RUNTIME"].ShouldBe("runtime");
        context.EnvironmentVariables["HAGI_SHARED"].ShouldBe("configured");
    }

    [Test]
    public void Skill_paths_are_written_to_the_opencode_config_content()
    {
        var launcher = new OpenCodeProcessLauncher(new CliExecutableResolver());
        var options = new OpenCodeOptions { SkillPaths = [Path.Combine(Path.GetTempPath(), "skills-a")] };

        var context = launcher.CreateStartContext(options, Executable, new Dictionary<string, string?>(), Path.GetTempPath());

        var config = JsonNode.Parse(context.EnvironmentVariables[OpenCodeSkillPaths.ConfigContentVariable]!);
        config!["skills"]!["paths"]!.AsArray().Select(static node => node!.GetValue<string>())
            .ShouldContain(Path.Combine(Path.GetTempPath(), "skills-a"));
    }

    [Test]
    public void Explicit_executable_path_is_used_even_when_it_does_not_exist_yet()
    {
        var launcher = new OpenCodeProcessLauncher(new CliExecutableResolver());
        var explicitPath = Path.Combine(Path.GetTempPath(), "opencode-not-installed");

        var resolved = launcher.ResolveExecutablePath(
            new OpenCodeOptions { ExecutablePath = "  " + explicitPath + "  " },
            new Dictionary<string, string?>());

        resolved.ShouldBe(explicitPath);
    }
}
