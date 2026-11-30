using HagiCode.Libs.ConsoleTesting;

namespace HagiCode.Libs.OpenCode.Console;

public static class OpenCodeConsoleDefinition
{
    public static ProviderConsoleDefinition Instance { get; } = new(
        consoleName: "HagiCode.Libs.OpenCode.Console",
        providerDisplayName: "OpenCode",
        defaultProviderName: "opencode",
        helpDescription: "Dedicated provider validation for the OpenCode CLI over opencode acp.",
        aliases: ["opencode-cli", "open-code"],
        optionLines:
        [
            "--repo <path>         Include the repository summary scenario in the suite",
            "--model <provider/model>  Select the model (set_config_option) for scenario runs",
            "--executable <path>   Override the OpenCode executable path (runs `opencode acp`)",
            "--effort <level>      Set the reasoning effort (the thought_level option)",
            "--mode <mode>         Set the agent mode, for example build or plan"
        ],
        exampleLines:
        [
            "HagiCode.Libs.OpenCode.Console",
            "HagiCode.Libs.OpenCode.Console --test-provider open-code",
            "HagiCode.Libs.OpenCode.Console --test-provider-full --model opencode/big-pickle --mode build",
            "HagiCode.Libs.OpenCode.Console --test-provider-full --repo /path/to/repo"
        ]);
}
