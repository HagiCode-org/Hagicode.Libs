using System.Text;

namespace HagiCode.Libs.Providers.Grok;

/// <summary>
/// The plugin directories a host keeps registered in Grok's user configuration (<c>[plugins].paths</c> of
/// <c>$GROK_HOME/config.toml</c>). Grok 2.x runs sessions on a background agent host that loads only the hooks of
/// <c>--plugin-dir</c>, so skills reach a session only through a registered plugin.
/// </summary>
/// <param name="OwnedRoot">
/// The folder the host builds its plugin directories under. A registered path below it whose directory no longer exists is removed.
/// A path outside it is never touched.
/// </param>
/// <param name="Directories">The plugin directories to register. Each one must itself be a plugin directory, not a parent of plugins.</param>
public sealed record GrokManagedPlugins(string OwnedRoot, IReadOnlyList<string> Directories);

/// <summary>
/// The outcome of one registration.
/// </summary>
/// <param name="ConfigPath">The configuration file that was read.</param>
/// <param name="Changed">Whether the file was rewritten.</param>
/// <param name="Added">The paths that were added.</param>
/// <param name="Removed">The owned paths that were removed because their directory is gone.</param>
/// <param name="Error">The reason the file was left unchanged, or <see langword="null" /> when the registration succeeded.</param>
public sealed record GrokPluginRegistrationResult(
    string ConfigPath,
    bool Changed,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed,
    string? Error);

/// <summary>
/// Edits <c>[plugins].paths</c> in Grok's <c>config.toml</c> as text, so comments, ordering and every other setting stay as they
/// are. Only the <c>paths</c> value is rewritten, and only when the registration changes it.
/// </summary>
public static class GrokPluginPathRegistry
{
    private static readonly object FileLock = new();

    /// <summary>
    /// Resolves the configuration file Grok reads: <c>$GROK_HOME/config.toml</c>, or <c>~/.grok/config.toml</c> when
    /// <c>GROK_HOME</c> is not set.
    /// </summary>
    /// <param name="environment">The environment the CLI starts with. A missing or empty <c>GROK_HOME</c> falls back to the process environment.</param>
    /// <returns>The full path of the configuration file.</returns>
    public static string ResolveConfigPath(IReadOnlyDictionary<string, string?>? environment)
    {
        string? home = null;
        if (environment is not null && environment.TryGetValue("GROK_HOME", out var configured))
        {
            home = configured;
        }

        home = string.IsNullOrWhiteSpace(home) ? Environment.GetEnvironmentVariable("GROK_HOME") : home;
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");
        }

        return Path.Combine(Path.GetFullPath(home), "config.toml");
    }

    /// <summary>
    /// Registers the plugin directories in the configuration file and removes owned paths whose directory is gone. The file is not
    /// written when nothing changes. A failure to read or write it is returned in the result and never thrown.
    /// </summary>
    /// <param name="configPath">The configuration file.</param>
    /// <param name="plugins">The registration.</param>
    /// <returns>The outcome.</returns>
    public static GrokPluginRegistrationResult Register(string configPath, GrokManagedPlugins plugins)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        ArgumentNullException.ThrowIfNull(plugins);

        try
        {
            lock (FileLock)
            {
                var current = File.Exists(configPath) ? File.ReadAllText(configPath) : string.Empty;
                var ownedRoot = EnsureTrailingSeparator(Path.GetFullPath(plugins.OwnedRoot));
                var desired = plugins.Directories
                    .Where(directory => !string.IsNullOrWhiteSpace(directory))
                    .Select(Path.GetFullPath)
                    .ToList();

                var edit = Apply(
                    current,
                    desired,
                    path => IsUnder(path, ownedRoot) && !Directory.Exists(path));
                if (edit.Error is not null || edit.Text == current)
                {
                    return new GrokPluginRegistrationResult(configPath, false, edit.Added, edit.Removed, edit.Error);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
                var temporaryPath = $"{configPath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(temporaryPath, edit.Text, new UTF8Encoding(false));
                    File.Move(temporaryPath, configPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }

                return new GrokPluginRegistrationResult(configPath, true, edit.Added, edit.Removed, null);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new GrokPluginRegistrationResult(configPath, false, [], [], exception.Message);
        }
    }

    /// <summary>
    /// Applies the registration to the text of a configuration file. It is a pure function, so it can be tested without a file.
    /// </summary>
    /// <param name="toml">The current text.</param>
    /// <param name="add">The paths that must be present.</param>
    /// <param name="shouldRemove">Decides whether an existing path is removed.</param>
    /// <returns>The new text, the paths added and removed, and an error when the file has a shape that is not edited.</returns>
    internal static (string Text, IReadOnlyList<string> Added, IReadOnlyList<string> Removed, string? Error) Apply(
        string toml,
        IReadOnlyList<string> add,
        Func<string, bool> shouldRemove)
    {
        var newline = toml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = toml.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        if (toml.Length > 0 && toml.EndsWith('\n'))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

        if (lines.Any(IsUnsupportedPluginsForm))
        {
            return (toml, [], [], "[plugins] is not written as a table, so its paths are left as they are.");
        }

        var headerIndex = lines.FindIndex(IsPluginsHeader);
        var existing = new List<string>();
        var pathsStart = -1;
        var pathsEnd = -1;
        if (headerIndex >= 0)
        {
            var sectionEnd = lines.FindIndex(headerIndex + 1, IsAnyHeader);
            sectionEnd = sectionEnd < 0 ? lines.Count : sectionEnd;
            for (var index = headerIndex + 1; index < sectionEnd; index++)
            {
                if (!IsPathsKey(lines[index]))
                {
                    continue;
                }

                pathsStart = index;
                var literal = new StringBuilder(lines[index][(lines[index].IndexOf('=') + 1)..]);
                pathsEnd = index;
                while (!ArrayIsClosed(literal.ToString()) && pathsEnd + 1 < sectionEnd)
                {
                    pathsEnd++;
                    literal.Append('\n').Append(lines[pathsEnd]);
                }

                if (!ArrayIsClosed(literal.ToString()) || !TryReadStrings(literal.ToString(), out existing))
                {
                    return (toml, [], [], "[plugins].paths is not a list of strings, so it is left as it is.");
                }

                break;
            }
        }

        var removed = existing.Where(shouldRemove).ToList();
        var kept = existing.Where(path => !removed.Contains(path, comparer)).ToList();
        var added = new List<string>();
        foreach (var path in add)
        {
            if (!kept.Contains(path, comparer))
            {
                kept.Add(path);
                added.Add(path);
            }
        }

        if (removed.Count == 0 && added.Count == 0)
        {
            return (toml, [], [], null);
        }

        var replacement = kept.Count == 0 ? [] : new List<string> { $"paths = [{string.Join(", ", kept.Select(Quote))}]" };
        if (pathsStart >= 0)
        {
            lines.RemoveRange(pathsStart, pathsEnd - pathsStart + 1);
            lines.InsertRange(pathsStart, replacement);
        }
        else if (headerIndex >= 0)
        {
            lines.InsertRange(headerIndex + 1, replacement);
        }
        else
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0)
            {
                lines.Add(string.Empty);
            }

            lines.Add("[plugins]");
            lines.AddRange(replacement);
        }

        return (string.Join(newline, lines) + newline, added, removed, null);
    }

    private static bool IsUnder(string path, string ownedRootWithSeparator)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.StartsWith(ownedRootWithSeparator, comparison);
    }

    private static string EnsureTrailingSeparator(string path)
    {
        return path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;
    }

    private static string Quote(string value)
    {
        return $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
    }

    private static string StripComment(string line)
    {
        var inBasic = false;
        var inLiteral = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (inBasic)
            {
                if (character == '\\')
                {
                    index++;
                }
                else if (character == '"')
                {
                    inBasic = false;
                }
            }
            else if (inLiteral)
            {
                inLiteral = character != '\'';
            }
            else if (character == '"')
            {
                inBasic = true;
            }
            else if (character == '\'')
            {
                inLiteral = true;
            }
            else if (character == '#')
            {
                return line[..index];
            }
        }

        return line;
    }

    private static bool IsPluginsHeader(string line)
    {
        return StripComment(line).Trim() is "[plugins]";
    }

    private static bool IsAnyHeader(string line)
    {
        return StripComment(line).TrimStart().StartsWith('[');
    }

    private static bool IsPathsKey(string line)
    {
        var text = StripComment(line).TrimStart();
        return text.StartsWith("paths", StringComparison.Ordinal) && text["paths".Length..].TrimStart().StartsWith('=');
    }

    /// <summary>A <c>plugins.paths = ...</c> dotted key or a <c>plugins = { ... }</c> inline table is not edited as text.</summary>
    private static bool IsUnsupportedPluginsForm(string line)
    {
        var text = StripComment(line).TrimStart();
        if (!text.StartsWith("plugins", StringComparison.Ordinal))
        {
            return false;
        }

        var rest = text["plugins".Length..].TrimStart();
        return rest.StartsWith('.') || rest.StartsWith('=');
    }

    private static bool ArrayIsClosed(string text)
    {
        var depth = 0;
        var started = false;
        var inBasic = false;
        var inLiteral = false;
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (inBasic)
            {
                if (character == '\\')
                {
                    index++;
                }
                else if (character == '"')
                {
                    inBasic = false;
                }
            }
            else if (inLiteral)
            {
                inLiteral = character != '\'';
            }
            else if (character == '"')
            {
                inBasic = true;
            }
            else if (character == '\'')
            {
                inLiteral = true;
            }
            else if (character == '#')
            {
                while (index < text.Length && text[index] != '\n')
                {
                    index++;
                }
            }
            else if (character == '[')
            {
                depth++;
                started = true;
            }
            else if (character == ']')
            {
                depth--;
            }
        }

        return started && depth == 0;
    }

    private static bool TryReadStrings(string array, out List<string> values)
    {
        values = [];
        var text = array.Trim();
        if (!text.StartsWith('[') || !text.EndsWith(']'))
        {
            return false;
        }

        for (var index = 1; index < text.Length - 1; index++)
        {
            var character = text[index];
            if (char.IsWhiteSpace(character) || character == ',')
            {
                continue;
            }

            if (character == '#')
            {
                while (index < text.Length - 1 && text[index] != '\n')
                {
                    index++;
                }

                continue;
            }

            if (character == '\'')
            {
                var end = text.IndexOf('\'', index + 1);
                if (end < 0)
                {
                    return false;
                }

                values.Add(text[(index + 1)..end]);
                index = end;
                continue;
            }

            if (character != '"')
            {
                return false;
            }

            var value = new StringBuilder();
            var closed = false;
            for (index++; index < text.Length - 1; index++)
            {
                var inner = text[index];
                if (inner == '\\' && index + 1 < text.Length - 1)
                {
                    index++;
                    value.Append(text[index] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', var other => other });
                    continue;
                }

                if (inner == '"')
                {
                    closed = true;
                    break;
                }

                value.Append(inner);
            }

            if (!closed)
            {
                return false;
            }

            values.Add(value.ToString());
        }

        return true;
    }
}
