namespace HagiCode.Libs.Core.Telemetry;

/// <summary>
/// The classification of an edited file. Holds only the extension and the domain label, never the path.
/// </summary>
/// <param name="Extension">Lowercase extension with the leading dot, or empty.</param>
/// <param name="Domain">One of <see cref="EditedFileDomains" />.</param>
public readonly record struct EditedFileClassification(string Extension, string Domain);

/// <summary>
/// Maps a file path to an extension and a domain label and discards the path.
/// </summary>
public static class EditedFileClassifier
{
    private static readonly HashSet<string> BackendExtensions = new(StringComparer.Ordinal)
    {
        ".cs", ".csproj", ".sln", ".slnx", ".go", ".rs", ".java", ".kt", ".py", ".rb", ".php", ".proto", ".sql", ".fs", ".cpp", ".c", ".h",
    };

    private static readonly HashSet<string> FrontendExtensions = new(StringComparer.Ordinal)
    {
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".vue", ".svelte", ".css", ".scss", ".less", ".html", ".astro", ".razor",
    };

    private static readonly HashSet<string> DocsExtensions = new(StringComparer.Ordinal) { ".md", ".mdx", ".rst", ".txt", ".adoc" };

    private static readonly HashSet<string> ConfigExtensions = new(StringComparer.Ordinal)
    {
        ".json", ".toml", ".ini", ".props", ".targets", ".config", ".env", ".lock", ".editorconfig", ".gitignore",
    };

    private static readonly HashSet<string> LocalizationExtensions = new(StringComparer.Ordinal) { ".resx", ".po", ".pot", ".xlf", ".xliff", ".properties" };

    private static readonly string[] LocalizationSegments = ["i18n", "locales", "locale", "localization", "l10n", "lang"];
    private static readonly string[] TestSegments = ["test", "tests", "__tests__", "spec", "specs"];
    private static readonly string[] DocsSegments = ["docs", "doc", "documentation"];

    /// <summary>
    /// Classifies a path. The path text does not survive in the result.
    /// </summary>
    /// <param name="path">A file path or file name. May be null or malformed.</param>
    /// <returns>The extension and domain.</returns>
    public static EditedFileClassification Classify(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new EditedFileClassification(string.Empty, EditedFileDomains.Other);
        }

        var normalized = path.Replace('\\', '/');
        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var fileName = segments.Length > 0 ? segments[^1] : string.Empty;
        var extension = GetExtension(fileName);
        var directories = segments.Length > 1 ? segments[..^1] : [];
        var lowerDirectories = directories.Select(static x => x.ToLowerInvariant()).ToArray();
        var lowerName = fileName.ToLowerInvariant();

        string domain;
        if (LocalizationExtensions.Contains(extension) || lowerDirectories.Any(static x => LocalizationSegments.Contains(x)))
        {
            domain = EditedFileDomains.Localization;
        }
        else if (IsTestName(lowerName) || lowerDirectories.Any(static x => TestSegments.Contains(x) || x.EndsWith(".tests", StringComparison.Ordinal)))
        {
            domain = EditedFileDomains.Test;
        }
        else if (DocsExtensions.Contains(extension) || lowerDirectories.Any(static x => DocsSegments.Contains(x)))
        {
            domain = EditedFileDomains.Docs;
        }
        else if (BackendExtensions.Contains(extension))
        {
            domain = EditedFileDomains.Backend;
        }
        else if (FrontendExtensions.Contains(extension))
        {
            domain = EditedFileDomains.Frontend;
        }
        else if (ConfigExtensions.Contains(extension) || lowerName is ".gitignore" or ".editorconfig" or "dockerfile")
        {
            domain = EditedFileDomains.Config;
        }
        else
        {
            domain = EditedFileDomains.Other;
        }

        return new EditedFileClassification(extension, domain);
    }

    /// <summary>
    /// Builds a delta that counts one edited file for the path, without keeping the path.
    /// </summary>
    public static SessionTelemetryDelta ToDelta(string? path)
    {
        var classification = Classify(path);
        return new SessionTelemetryDelta { EditedFiles = [new TelemetryEditedFileStat(classification.Extension, classification.Domain, 1)] };
    }

    private static bool IsTestName(string lowerName) =>
        lowerName.Contains(".test.", StringComparison.Ordinal) || lowerName.Contains(".spec.", StringComparison.Ordinal)
        || lowerName.EndsWith("tests.cs", StringComparison.Ordinal) || lowerName.EndsWith("test.cs", StringComparison.Ordinal)
        || lowerName.StartsWith("test_", StringComparison.Ordinal) || lowerName.EndsWith("_test.go", StringComparison.Ordinal);

    private static string GetExtension(string fileName)
    {
        var lower = fileName.ToLowerInvariant();
        var dot = lower.LastIndexOf('.');
        if (dot < 0)
        {
            return string.Empty;
        }

        var extension = lower[dot..];
        // Keep the extension a short label, never a fragment of a path or a name.
        if (extension.Length is < 2 or > 12 || extension.Any(static c => !(char.IsAsciiLetterOrDigit(c) || c == '.')))
        {
            return string.Empty;
        }

        return extension;
    }
}
