namespace HagiCode.Libs.Providers.Telemetry;

/// <summary>
/// Keeps tool, toolkit and skill names usable as short labels. A value that looks like free text
/// (spaces, quotes, path separators other than <c>/</c>, over-long) is replaced by the fallback so no command or sentence reaches a delta.
/// </summary>
internal static class ToolNameSanitizer
{
    private const int MaxLength = 128;

    /// <summary>Returns the name when it is a short token, otherwise the fallback.</summary>
    public static string Safe(string? value, string fallback)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength)
        {
            return fallback;
        }

        foreach (var ch in value)
        {
            var ok = ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-' or ':' or '/' or '@';
            if (!ok)
            {
                return fallback;
            }
        }

        return value;
    }
}
