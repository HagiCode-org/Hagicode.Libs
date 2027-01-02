using HagiCode.Libs.Skills.Global;

namespace HagiCode.Libs.Skills.Tests;

public sealed class GlobalSkillListerTests
{
    private static readonly GlobalSkillLister Lister = new();

    [Test]
    public void Name_comes_from_the_front_matter()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".codex/skills/my-folder/SKILL.md", TempSkillFolder.SkillWith("release-notes", "Writes notes"));

        var entry = List(home).Single();

        entry.Name.ShouldBe("release-notes");
        entry.Path.ShouldBe(home.Combine(".codex", "skills", "my-folder"));
        entry.Scope.ShouldBe(GlobalSkillEntry.GlobalScope);
        entry.Scope.ShouldBe("global");
        entry.Agents.ShouldBe(["Codex"]);
    }

    [Test]
    [TestCase("---\ndescription: no name\n---\n")]
    [TestCase("# No front matter at all\n")]
    [TestCase("---\nname: [unclosed\n")]
    public void Name_falls_back_to_the_folder_name(string content)
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".claude/skills/fallback/SKILL.md", content);

        var entry = List(home).Single();

        entry.Name.ShouldBe("fallback");
        entry.Agents.ShouldBe(["Claude Code"]);
    }

    [Test]
    public void Skills_with_non_link_problems_are_still_listed()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".claude/skills/no-description/SKILL.md", "---\nname: no-description\n---\n");
        home.WriteFile(".claude/skills/bad slug!/SKILL.md", TempSkillFolder.SkillWith("odd", "Odd folder name"));

        List(home).Select(static entry => entry.Name).ShouldBe(["no-description", "odd"]);
    }

    [Test]
    public void Hidden_folders_and_folders_without_SKILL_md_are_skipped()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".codex/skills/.system/hidden/SKILL.md", TempSkillFolder.SkillWith("hidden", "Hidden"));
        home.WriteFile(".codex/skills/.dot/SKILL.md", TempSkillFolder.SkillWith("dot", "Dot"));
        home.WriteFile(".codex/skills/notes/README.md", "not a skill");
        home.WriteFile(".codex/skills/group/nested/SKILL.md", TempSkillFolder.SkillWith("nested", "Nested"));
        home.WriteFile(".codex/skills/visible/SKILL.md", TempSkillFolder.SkillWith("visible", "Visible"));

        List(home).Select(static entry => entry.Name).ShouldBe(["visible"]);
    }

    [Test]
    [TestCase(null)]
    [TestCase("{\"version\":3,\"skills\":{\"plan\":{\"source\":\"x\"}}}")]
    [TestCase("{ this is not json")]
    public void Lock_files_do_not_change_the_inventory(string? lockContent)
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".agents/skills/plan/SKILL.md", TempSkillFolder.SkillWith("plan", "Plans"));
        if (lockContent is not null)
        {
            home.WriteFile(".agents/.skill-lock.json", lockContent);
            home.WriteFile(".agents/skills/.skill-lock.json", lockContent);
            home.WriteFile(".agents/skills/skills-lock.json", lockContent);
        }

        var entry = List(home).Single();

        entry.Name.ShouldBe("plan");
        entry.Path.ShouldBe(home.Combine(".agents", "skills", "plan"));
    }

    [Test]
    public void Shared_folder_entries_are_attributed_to_the_agents_that_read_it()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".agents/skills/plan/SKILL.md", TempSkillFolder.SkillWith("plan", "Plans"));

        var entry = List(home).Single();

        entry.Agents.ShouldBe(["Codex", "Deep Agents", "GitHub Copilot", "Kimi Code CLI", "OpenCode", "Pi", "Qwen Code"]);
    }

    [Test]
    public void Folders_of_unsupported_agents_are_not_scanned()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".cursor/skills/other/SKILL.md", TempSkillFolder.SkillWith("other", "Other"));
        home.WriteFile(".windsurf/skills/other2/SKILL.md", TempSkillFolder.SkillWith("other2", "Other"));

        List(home).ShouldBeEmpty();
    }

    [Test]
    public async Task ListAsync_uses_the_home_variables_of_the_given_environment()
    {
        using var home = new TempSkillFolder();
        using var codexHome = new TempSkillFolder();
        codexHome.WriteFile("skills/lint/SKILL.md", TempSkillFolder.SkillWith("lint", "Lints"));
        home.WriteFile(".codex/skills/default-only/SKILL.md", TempSkillFolder.SkillWith("default-only", "Not scanned"));

        var environment = IsolatedEnvironment(home);
        environment["CODEX_HOME"] = codexHome.Root;

        var entries = await Lister.ListAsync(environment);

        var entry = entries.Single();
        entry.Name.ShouldBe("lint");
        entry.Agents.ShouldBe(["Codex"]);
        entry.Path.ShouldBe(codexHome.Combine("skills", "lint"));
    }

    [Test]
    public void Same_skill_in_two_agent_folders_is_one_entry_with_both_agents()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".claude/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));
        home.WriteFile(".codex/skills/Review/SKILL.md", TempSkillFolder.SkillWith("Review", "Reviews"));

        var entry = List(home).Single();

        entry.Name.ShouldBe("review");
        entry.Agents.ShouldBe(["Claude Code", "Codex"]);
        entry.Path.ShouldBe(home.Combine(".claude", "skills", "review"));
    }

    [Test]
    public void Shared_copy_wins_the_path()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".claude/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));
        home.WriteFile(".agents/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));

        var entry = List(home).Single();

        entry.Path.ShouldBe(home.Combine(".agents", "skills", "review"));
        entry.Agents.ShouldContain("Claude Code");
        entry.Agents.ShouldContain("Codex");
    }

    [Test]
    public void Output_is_sorted_by_name()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".claude/skills/zeta/SKILL.md", TempSkillFolder.SkillWith("zeta", "Z"));
        home.WriteFile(".codex/skills/Alpha/SKILL.md", TempSkillFolder.SkillWith("Alpha", "A"));
        home.WriteFile(".agents/skills/mid/SKILL.md", TempSkillFolder.SkillWith("mid", "M"));

        List(home).Select(static entry => entry.Name).ShouldBe(["Alpha", "mid", "zeta"]);
    }

    [Test]
    public void No_covered_folder_gives_an_empty_list()
    {
        using var home = new TempSkillFolder();

        List(home).ShouldBeEmpty();
    }

    [Test]
    public void A_covered_path_that_is_a_file_is_skipped()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".codex/skills", "a file, not a folder");
        home.WriteFile(".claude/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));

        List(home).Select(static entry => entry.Name).ShouldBe(["review"]);
    }

    [Test]
    public void An_unreadable_folder_is_skipped_and_the_others_are_listed()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix permissions are needed to make a folder unreadable.");
        }

        using var home = new TempSkillFolder();
        home.WriteFile(".codex/skills/hidden-away/SKILL.md", TempSkillFolder.SkillWith("hidden-away", "Unreadable"));
        home.WriteFile(".claude/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));
        var codexSkills = home.Combine(".codex", "skills");
        File.SetUnixFileMode(codexSkills, UnixFileMode.None);
        try
        {
            var names = List(home).Select(static entry => entry.Name).ToList();

            names.ShouldContain("review");
            if (!CanList(codexSkills))
            {
                names.ShouldNotContain("hidden-away");
            }
        }
        finally
        {
            File.SetUnixFileMode(codexSkills, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task Cancellation_propagates()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".claude/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Should.Throw<OperationCanceledException>(() => Lister.List(Roots(home), cancellation.Token));
        await Should.ThrowAsync<OperationCanceledException>(() => Lister.ListAsync(IsolatedEnvironment(home), cancellation.Token));
    }

    [Test]
    public void Agent_folder_link_into_the_shared_folder_is_one_entry_with_the_real_path()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".agents/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));
        Directory.CreateDirectory(home.Combine(".claude", "skills"));
        CreateLink(home.Combine(".claude", "skills", "review"), home.Combine(".agents", "skills", "review"));

        var entry = List(home).Single();

        entry.Name.ShouldBe("review");
        entry.Path.ShouldBe(home.Combine(".agents", "skills", "review"));
        entry.Agents.ShouldContain("Claude Code");
    }

    [Test]
    public void Link_with_another_folder_name_is_attributed_to_the_target_skill()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".codex/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));
        Directory.CreateDirectory(home.Combine(".claude", "skills"));
        CreateLink(home.Combine(".claude", "skills", "my-review"), home.Combine(".codex", "skills", "review"));

        var entry = List(home).Single();

        entry.Name.ShouldBe("review");
        entry.Path.ShouldBe(home.Combine(".codex", "skills", "review"));
        entry.Agents.ShouldBe(["Claude Code", "Codex"]);
    }

    [Test]
    public void Link_to_a_folder_outside_the_covered_folders_reads_only_SKILL_md()
    {
        using var home = new TempSkillFolder();
        using var work = new TempSkillFolder();
        work.WriteFile("dev-skill/SKILL.md", TempSkillFolder.SkillWith("dev-skill", "In development"));
        work.WriteFile("dev-skill/notes.md", "private notes");
        Directory.CreateDirectory(home.Combine(".claude", "skills"));
        CreateLink(home.Combine(".claude", "skills", "dev-skill"), work.Combine("dev-skill"));

        var entry = List(home).Single();

        entry.Name.ShouldBe("dev-skill");
        entry.Path.ShouldBe(home.Combine(".claude", "skills", "dev-skill"));
        entry.Agents.ShouldBe(["Claude Code"]);
    }

    [Test]
    public void Files_next_to_an_external_SKILL_md_are_never_opened()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix permissions are needed to make the external folder unlistable.");
        }

        using var home = new TempSkillFolder();
        using var work = new TempSkillFolder();
        work.WriteFile("dev-skill/SKILL.md", TempSkillFolder.SkillWith("external-name", "In development"));
        var secret = work.WriteFile("dev-skill/secret.txt", "must not be read");
        var external = work.Combine("dev-skill");
        Directory.CreateDirectory(home.Combine(".claude", "skills"));
        CreateLink(home.Combine(".claude", "skills", "dev-skill"), external);

        // Without read permission on the folder nothing can be listed below it, and the sibling file cannot be opened at all.
        // Only a reader that already knows the name SKILL.md can reach it.
        File.SetUnixFileMode(secret, UnixFileMode.None);
        File.SetUnixFileMode(external, UnixFileMode.UserExecute);
        try
        {
            if (CanList(external))
            {
                Assert.Ignore("The account bypasses file permissions, so the check cannot be made.");
            }

            var entry = List(home).Single();

            entry.Name.ShouldBe("external-name");
            entry.Path.ShouldBe(home.Combine(".claude", "skills", "dev-skill"));
        }
        finally
        {
            File.SetUnixFileMode(external, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(secret, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Test]
    public void External_link_without_SKILL_md_is_skipped()
    {
        using var home = new TempSkillFolder();
        using var work = new TempSkillFolder();
        work.WriteFile("not-a-skill/README.md", "nothing here");
        Directory.CreateDirectory(home.Combine(".claude", "skills"));
        CreateLink(home.Combine(".claude", "skills", "not-a-skill"), work.Combine("not-a-skill"));

        List(home).ShouldBeEmpty();
    }

    [Test]
    public void Broken_and_looping_links_are_skipped_and_other_skills_are_listed()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".claude/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));
        CreateLink(home.Combine(".claude", "skills", "broken"), home.Combine("missing-target"));
        CreateLink(home.Combine(".claude", "skills", "loop"), home.Combine(".claude", "skills", "loop"));
        CreateLink(home.Combine(".claude", "skills", "ping"), home.Combine(".claude", "skills", "pong"));
        CreateLink(home.Combine(".claude", "skills", "pong"), home.Combine(".claude", "skills", "ping"));

        List(home).Select(static entry => entry.Name).ShouldBe(["review"]);
    }

    [Test]
    public void Listing_does_not_change_the_folders()
    {
        using var home = new TempSkillFolder();
        home.WriteFile(".claude/skills/review/SKILL.md", TempSkillFolder.SkillWith("review", "Reviews"));
        home.WriteFile(".agents/skills/plan/SKILL.md", TempSkillFolder.SkillWith("plan", "Plans"));
        var before = Snapshot(home.Root);

        List(home);

        Snapshot(home.Root).ShouldBe(before);
    }

    internal static Dictionary<string, string?> IsolatedEnvironment(TempSkillFolder home)
    {
        // Every variable is set, so nothing falls back to the machine running the tests.
        var environment = GlobalSkillAgentDirectories.EnvironmentVariables.ToDictionary(static name => name, static _ => (string?)"relative-unused");
        environment["HOME"] = home.Root;
        environment["USERPROFILE"] = home.Root;
        environment["XDG_CONFIG_HOME"] = home.Combine(".config");
        return environment;
    }

    private static IReadOnlyList<GlobalSkillRoot> Roots(TempSkillFolder home) =>
        GlobalSkillAgentDirectoriesTests.Resolve(new() { ["HOME"] = home.Root, ["USERPROFILE"] = home.Root });

    private static IReadOnlyList<GlobalSkillEntry> List(TempSkillFolder home) => Lister.List(Roots(home));

    private static void CreateLink(string link, string target) => SkillFolderScannerLinkAndFingerprintTests.CreateLink(link, target);

    private static bool CanList(string folder)
    {
        try
        {
            _ = Directory.EnumerateFileSystemEntries(folder).ToList();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<string> Snapshot(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => $"{Path.GetRelativePath(root, path)}|{(File.Exists(path) ? new FileInfo(path).Length : -1)}|{File.GetLastWriteTimeUtc(path).Ticks}")
            .Order(StringComparer.Ordinal)
            .ToList();
}
