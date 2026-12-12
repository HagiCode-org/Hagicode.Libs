using HagiCode.Libs.Providers.Grok;
using Shouldly;

namespace HagiCode.Libs.Providers.Tests;

/// <summary>
/// Hermetic tests of the <c>[plugins].paths</c> registration in Grok's <c>config.toml</c>. They use a temporary Grok home and
/// never read the real one.
/// </summary>
public sealed class GrokPluginPathRegistryTests
{
    private static readonly string OwnedRoot = Path.Combine(Path.GetTempPath(), "hagicode-registry-owned");

    [Test]
    public async Task Apply_creates_the_plugins_table_when_the_file_has_none()
    {
        var edit = GrokPluginPathRegistry.Apply("[cli]\nchannel = \"stable\"\n", ["/p/kit-a"], _ => false);

        edit.Error.ShouldBeNull();
        edit.Text.ShouldBe("[cli]\nchannel = \"stable\"\n\n[plugins]\npaths = [\"/p/kit-a\"]\n");
        edit.Added.ShouldBe(["/p/kit-a"]);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Apply_adds_paths_to_an_existing_table_and_keeps_other_keys_and_comments()
    {
        const string toml = "[plugins]\n# keep me\nenabled = [\"tokeneconomizer\"]\n\n[models]\ndefault = \"grok-4\"\n";

        var edit = GrokPluginPathRegistry.Apply(toml, ["/p/kit-a"], _ => false);

        edit.Text.ShouldBe("[plugins]\npaths = [\"/p/kit-a\"]\n# keep me\nenabled = [\"tokeneconomizer\"]\n\n[models]\ndefault = \"grok-4\"\n");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Apply_keeps_foreign_paths_and_does_not_duplicate_a_registered_one()
    {
        const string toml = "[plugins]\npaths = [\"/user/own\", \"/p/kit-a\"]\n";

        var edit = GrokPluginPathRegistry.Apply(toml, ["/p/kit-a", "/p/kit-b"], _ => false);

        edit.Text.ShouldBe("[plugins]\npaths = [\"/user/own\", \"/p/kit-a\", \"/p/kit-b\"]\n");
        edit.Added.ShouldBe(["/p/kit-b"]);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Apply_reads_a_multi_line_array_with_comments()
    {
        const string toml = "[plugins]\npaths = [\n  \"/user/own\", # mine\n  '/lit/eral',\n]\nenabled = []\n";

        var edit = GrokPluginPathRegistry.Apply(toml, ["/p/kit-a"], _ => false);

        edit.Text.ShouldBe("[plugins]\npaths = [\"/user/own\", \"/lit/eral\", \"/p/kit-a\"]\nenabled = []\n");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Apply_removes_owned_paths_that_the_caller_marks_and_drops_an_empty_key()
    {
        const string toml = "[plugins]\npaths = [\"/p/gone\"]\nenabled = []\n";

        var edit = GrokPluginPathRegistry.Apply(toml, [], path => path == "/p/gone");

        edit.Text.ShouldBe("[plugins]\nenabled = []\n");
        edit.Removed.ShouldBe(["/p/gone"]);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Apply_escapes_backslashes_and_keeps_windows_line_endings()
    {
        var edit = GrokPluginPathRegistry.Apply("[cli]\r\nchannel = \"x\"\r\n", [@"C:\Users\me\kit"], _ => false);

        edit.Text.ShouldBe("[cli]\r\nchannel = \"x\"\r\n\r\n[plugins]\r\npaths = [\"C:\\\\Users\\\\me\\\\kit\"]\r\n");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Apply_leaves_a_dotted_plugins_key_and_a_non_string_list_unchanged()
    {
        var dotted = GrokPluginPathRegistry.Apply("plugins.paths = [\"/x\"]\n", ["/p"], _ => false);
        var numbers = GrokPluginPathRegistry.Apply("[plugins]\npaths = [1, 2]\n", ["/p"], _ => false);

        dotted.Error.ShouldNotBeNull();
        dotted.Text.ShouldBe("plugins.paths = [\"/x\"]\n");
        numbers.Error.ShouldNotBeNull();
        numbers.Text.ShouldBe("[plugins]\npaths = [1, 2]\n");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Register_writes_the_file_once_and_is_idempotent()
    {
        var home = Path.Combine(Path.GetTempPath(), "hagicode-registry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            var configPath = GrokPluginPathRegistry.ResolveConfigPath(new Dictionary<string, string?> { ["GROK_HOME"] = home });
            var kit = Path.Combine(OwnedRoot, "kit-a");
            var plugins = new GrokManagedPlugins(OwnedRoot, [kit]);

            var first = GrokPluginPathRegistry.Register(configPath, plugins);
            var second = GrokPluginPathRegistry.Register(configPath, plugins);

            configPath.ShouldBe(Path.Combine(home, "config.toml"));
            first.Changed.ShouldBeTrue();
            first.Error.ShouldBeNull();
            second.Changed.ShouldBeFalse();
            (await File.ReadAllTextAsync(configPath)).ShouldContain(kit);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    [Test]
    public async Task Register_prunes_an_owned_path_whose_directory_is_gone_and_never_a_foreign_one()
    {
        var home = Path.Combine(Path.GetTempPath(), "hagicode-registry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(home);
        try
        {
            var configPath = Path.Combine(home, "config.toml");
            var gone = Path.Combine(OwnedRoot, "kit-gone");
            var foreign = Path.Combine(Path.GetTempPath(), "hagicode-registry-foreign-missing");
            await File.WriteAllTextAsync(configPath, $"[plugins]\npaths = [\"{gone}\", \"{foreign}\"]\n");

            var result = GrokPluginPathRegistry.Register(configPath, new GrokManagedPlugins(OwnedRoot, []));

            result.Removed.ShouldBe([gone]);
            var text = await File.ReadAllTextAsync(configPath);
            text.ShouldNotContain(gone);
            text.ShouldContain(foreign);
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }
}
