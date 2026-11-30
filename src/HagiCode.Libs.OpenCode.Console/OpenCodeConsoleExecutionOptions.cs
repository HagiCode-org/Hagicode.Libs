using HagiCode.Libs.Providers.OpenCode;

namespace HagiCode.Libs.OpenCode.Console;

public sealed record OpenCodeConsoleExecutionOptions(
    string? Model,
    string? RepositoryPath,
    string? ExecutablePath,
    string? Effort,
    string? Mode)
{
    public static OpenCodeConsoleExecutionOptions Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? model = null;
        string? repositoryPath = null;
        string? executablePath = null;
        string? effort = null;
        string? mode = null;
        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (argument)
            {
                case "--model":
                    model = ReadValue(args, ref index, argument);
                    break;
                case "--repo":
                    repositoryPath = ReadValue(args, ref index, argument);
                    break;
                case "--executable":
                    executablePath = ReadValue(args, ref index, argument);
                    break;
                case "--effort":
                    effort = ReadValue(args, ref index, argument);
                    break;
                case "--mode":
                    mode = ReadValue(args, ref index, argument);
                    break;
                default:
                    throw new ArgumentException($"Unknown option: {argument}");
            }
        }

        return new OpenCodeConsoleExecutionOptions(
            model,
            repositoryPath,
            executablePath,
            effort,
            mode);
    }

    public OpenCodeOptions CreateBaseOptions()
    {
        return new OpenCodeOptions
        {
            Model = string.IsNullOrWhiteSpace(Model) ? null : Model,
            ExecutablePath = string.IsNullOrWhiteSpace(ExecutablePath) ? null : ExecutablePath,
            Effort = string.IsNullOrWhiteSpace(Effort) ? null : Effort,
            Mode = string.IsNullOrWhiteSpace(Mode) ? null : Mode,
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

}
