using HagiCode.Libs.Providers.Grok;

namespace HagiCode.Libs.Grok.Console;

public sealed record GrokConsoleExecutionOptions(
    string? Model,
    string? ExecutablePath,
    string? PluginDirectory,
    string? WorkingDirectory,
    string? ImagePath,
    string? ImageExpectation,
    IReadOnlyList<string> ExtraArguments)
{
    public static GrokConsoleExecutionOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? model = null;
        string? executablePath = null;
        string? pluginDirectory = null;
        string? workingDirectory = null;
        string? imagePath = null;
        string? imageExpectation = null;
        var extraArguments = new List<string>();
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (argument)
            {
                case "--model":
                    model = ReadValue(args, ref index, argument);
                    break;
                case "--executable":
                    executablePath = ReadValue(args, ref index, argument);
                    break;
                case "--cwd":
                    workingDirectory = ReadValue(args, ref index, argument);
                    break;
                case "--plugin-dir":
                    pluginDirectory = ReadValue(args, ref index, argument);
                    break;
                case "--image":
                    imagePath = ReadValue(args, ref index, argument);
                    break;
                case "--image-expect":
                    imageExpectation = ReadValue(args, ref index, argument);
                    break;
                case "--arg":
                    extraArguments.Add(ReadRawValue(args, ref index, argument));
                    break;
                default:
                    throw new ArgumentException($"Unknown option: {argument}");
            }
        }

        return new GrokConsoleExecutionOptions(
            model,
            executablePath,
            pluginDirectory,
            workingDirectory,
            imagePath,
            imageExpectation,
            extraArguments);
    }

    public GrokOptions CreateBaseOptions()
    {
        return new GrokOptions
        {
            Model = string.IsNullOrWhiteSpace(Model) ? null : Model,
            ExecutablePath = string.IsNullOrWhiteSpace(ExecutablePath) ? null : ExecutablePath,
            PluginDirectory = string.IsNullOrWhiteSpace(PluginDirectory) ? null : PluginDirectory,
            WorkingDirectory = string.IsNullOrWhiteSpace(WorkingDirectory) ? null : Path.GetFullPath(WorkingDirectory),
            ExtraArguments = ExtraArguments,
        };
    }

    private static string ReadValue(IReadOnlyList<string> args, ref int index, string flag)
    {
        if (index + 1 >= args.Count || args[index + 1].StartsWith("-", StringComparison.Ordinal))
        {
            throw new ArgumentException($"{flag} requires a value.");
        }

        index++;
        return args[index];
    }

    private static string ReadRawValue(IReadOnlyList<string> args, ref int index, string flag)
    {
        if (index + 1 >= args.Count)
        {
            throw new ArgumentException($"{flag} requires a value.");
        }

        index++;
        return args[index];
    }
}
