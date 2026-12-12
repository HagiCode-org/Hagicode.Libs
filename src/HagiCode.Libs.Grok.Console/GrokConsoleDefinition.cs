using HagiCode.Libs.ConsoleTesting;

namespace HagiCode.Libs.Grok.Console;

public static class GrokConsoleDefinition
{
    public static ProviderConsoleDefinition Instance { get; } = new(
        consoleName: "HagiCode.Libs.Grok.Console",
        providerDisplayName: "Grok Build",
        defaultProviderName: "grok",
        helpDescription: "Dedicated provider validation for the Grok Build CLI (grok agent stdio). Needs a signed-in account.",
        aliases: ["grok-build"],
        optionLines:
        [
            "--model <model>       Override the Grok model for scenario runs",
            "--executable <path>   Override the grok executable path",
            "--cwd <path>          Working directory for the ACP session (default: the current directory)",
            "--plugin-dir <path>   Start with a prepared plugin directory (grok agent --plugin-dir)",
            "--arg <value>         Append one extra argument before the managed stdio argument",
            "--image <path>        Add the image scenario, sending this PNG or JPEG file",
            "--image-expect <word> Require this word in the image answer (default: any non-empty answer)"
        ],
        exampleLines:
        [
            "HagiCode.Libs.Grok.Console",
            "HagiCode.Libs.Grok.Console --test-provider grok-build",
            "HagiCode.Libs.Grok.Console --test-provider-full --model grok-build --image ./red.png --image-expect red"
        ]);
}
