using System.Collections;

namespace HagiCode.Libs.Providers.Copilot;

internal static class CopilotProcessEnvironment
{
    public static Dictionary<string, string> Create(IReadOnlyDictionary<string, string?> overrides)
    {
        var environment = Environment.GetEnvironmentVariables()
            .Cast<DictionaryEntry>()
            .ToDictionary(
                static entry => (string)entry.Key,
                static entry => (string)entry.Value!,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        foreach (var (key, value) in overrides)
        {
            if (value is null)
            {
                environment.Remove(key);
            }
            else
            {
                environment[key] = value;
            }
        }

        return environment;
    }
}
