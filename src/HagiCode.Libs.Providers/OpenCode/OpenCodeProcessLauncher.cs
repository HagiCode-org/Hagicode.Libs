using HagiCode.Libs.Core.Discovery;
using HagiCode.Libs.Core.Environment;
using HagiCode.Libs.Core.Process;

namespace HagiCode.Libs.Providers.OpenCode;

/// <summary>
/// Builds the start context of one <c>opencode acp</c> child process. The process runs the ACP stdio server only: there is no
/// <c>--cwd</c>, no port, no log parsing and no password capture. The working directory is the process working directory, the
/// environment carries the skill paths, and the managed process launch (agent memory limit and the Windows command-script launch)
/// is applied by <see cref="CliProcessManager"/> from the returned context.
/// </summary>
public sealed class OpenCodeProcessLauncher
{
    /// <summary>The arguments of the ACP stdio server.</summary>
    internal static readonly IReadOnlyList<string> AcpArguments = ["acp"];

    private readonly CliExecutableResolver _executableResolver;

    /// <summary>
    /// Initializes a new instance of the <see cref="OpenCodeProcessLauncher" /> class.
    /// </summary>
    /// <param name="executableResolver">Resolves the OpenCode executable.</param>
    public OpenCodeProcessLauncher(CliExecutableResolver executableResolver)
    {
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
    }

    /// <summary>
    /// Resolves the executable of the child process: the explicit path when given, otherwise <c>opencode</c> from the environment.
    /// </summary>
    /// <returns>The executable path, or <see langword="null" /> when it was not found.</returns>
    public string? ResolveExecutablePath(OpenCodeOptions options, IReadOnlyDictionary<string, string?> runtimeEnvironment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(runtimeEnvironment);

        if (!string.IsNullOrWhiteSpace(options.ExecutablePath))
        {
            var explicitPath = options.ExecutablePath.Trim();
            return _executableResolver.ResolveExecutablePath(explicitPath, runtimeEnvironment) ?? explicitPath;
        }

        return _executableResolver.ResolveProviderExecutable("OpenCode", ["opencode"], runtimeEnvironment).ResolvedPath;
    }

    /// <summary>
    /// Builds the start context for <c>opencode acp</c>. Precedence of the environment, lowest first: the run's injected values, the
    /// resolved runtime environment, the skill paths in <c>OPENCODE_CONFIG_CONTENT</c>, then the configured values.
    /// </summary>
    /// <param name="options">The execution options.</param>
    /// <param name="executablePath">The resolved executable.</param>
    /// <param name="runtimeEnvironment">The resolved runtime environment.</param>
    /// <param name="workingDirectory">The absolute working directory of the process and the session.</param>
    public ProcessStartContext CreateStartContext(
        OpenCodeOptions options,
        string executablePath,
        IReadOnlyDictionary<string, string?> runtimeEnvironment,
        string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(runtimeEnvironment);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var environment = new Dictionary<string, string?>(
            RunEnvironment.Merge(options.RunEnvironmentVariables, runtimeEnvironment, null),
            StringComparer.Ordinal);
        foreach (var (key, value) in OpenCodeSkillPaths.Apply(options))
        {
            environment[key] = value;
        }

        return new ProcessStartContext
        {
            ExecutablePath = executablePath,
            Arguments = AcpArguments,
            WorkingDirectory = workingDirectory,
            EnvironmentVariables = environment,
            Ownership = new CliProcessOwnershipRegistration
            {
                ProviderName = "opencode",
                SessionId = options.SessionId,
            },
        };
    }
}
