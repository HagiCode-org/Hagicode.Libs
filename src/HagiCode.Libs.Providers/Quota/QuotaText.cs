namespace HagiCode.Libs.Providers.Quota;

/// <summary>
/// Shared text checks and snapshot shortcuts for the quota parsers.
/// </summary>
internal static class QuotaText
{
    private static readonly string[] SignedOutMarkers =
    [
        "not logged in",
        "not signed in",
        "please log in",
        "please sign in",
        "please run /login",
        "run `grok login`",
        "run grok login",
        "agy login",
        "no authentication info available",
        "authentication required",
        "not authenticated",
        "unauthenticated",
        "login required",
        "you are logged out"
    ];

    /// <summary>Whether a CLI's message says that no account is signed in.</summary>
    public static bool LooksSignedOut(params string?[] texts)
        => texts.Any(static text => !string.IsNullOrEmpty(text)
                                    && SignedOutMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The first non-empty line of the texts, trimmed to a readable length.</summary>
    public static string? FirstLine(params string?[] texts)
    {
        foreach (var text in texts)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (!string.IsNullOrEmpty(line))
            {
                return line.Length > 300 ? line[..300] : line;
            }
        }

        return null;
    }

    public static ProviderQuotaSnapshot Status(string providerName, ProviderQuotaStatus status, string? message)
        => new()
        {
            ProviderName = providerName,
            Status = status,
            Message = message
        };
}
