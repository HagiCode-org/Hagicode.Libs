namespace HagiCode.Libs.Skills.Discovery;

/// <summary>Bounds applied while discovering skills in a folder.</summary>
public static class SkillFolderLimits
{
    /// <summary>The most bytes read from the start of <c>SKILL.md</c> while looking for front matter.</summary>
    public const int MaxFrontMatterBytes = 32 * 1024;

    /// <summary>The most files one skill folder may hold before it is reported as too large.</summary>
    public const int MaxFilesPerSkill = 500;

    /// <summary>The most bytes one skill folder may hold before it is reported as too large.</summary>
    public const long MaxBytesPerSkill = 20L * 1024 * 1024;

    /// <summary>The most skills returned for one scanned folder.</summary>
    public const int MaxSkillsPerFolder = 200;

    /// <summary>
    /// Folder names that are never part of a skill: installed dependencies, build output, caches and version-control data. A walk below a
    /// skill does not enter them, so their files are neither counted against the limits nor included in the fingerprint.
    /// Matched exactly and case-insensitively, at any depth.
    /// </summary>
    public static readonly IReadOnlyList<string> IgnoredFolderNames =
    [
        "node_modules",
        "bower_components",
        "__pycache__",
        "site-packages",
        "venv",
        ".venv",
        ".git",
        "dist",
        "build",
        "target",
        "bin",
        "obj",
        "coverage",
    ];

    /// <summary>The pattern a skill slug must match in full.</summary>
    public const string SlugPattern = @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$";
}
