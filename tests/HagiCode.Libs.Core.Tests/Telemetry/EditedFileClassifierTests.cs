using HagiCode.Libs.Core.Telemetry;

namespace HagiCode.Libs.Core.Tests.Telemetry;

public sealed class EditedFileClassifierTests
{
    [TestCase("/repo/src/PCode.Application/Foo.cs", ".cs", "backend")]
    [TestCase("C:\\work\\web\\src\\App.tsx", ".tsx", "frontend")]
    [TestCase("web/src/i18n/zh-CN/common.yaml", ".yaml", "localization")]
    [TestCase("docs/guide/readme.md", ".md", "docs")]
    [TestCase("README.md", ".md", "docs")]
    [TestCase("tests/PCode.Tests/FooTests.cs", ".cs", "test")]
    [TestCase("web/src/app.test.ts", ".ts", "test")]
    [TestCase("package.json", ".json", "config")]
    [TestCase("Strings.resx", ".resx", "localization")]
    [TestCase("assets/logo.png", ".png", "other")]
    [TestCase("Makefile", "", "other")]
    public void Classifies_extension_and_domain(string path, string extension, string domain)
    {
        var result = EditedFileClassifier.Classify(path);
        result.Extension.ShouldBe(extension);
        result.Domain.ShouldBe(domain);
    }

    [Test]
    public void No_path_text_survives()
    {
        var path = "/home/alice/secret-project/src/CustomerPasswords.cs";
        var delta = EditedFileClassifier.ToDelta(path);
        var text = string.Join('|', delta.EditedFiles);
        text.ShouldNotContain("alice");
        text.ShouldNotContain("secret");
        text.ShouldNotContain("Customer");
        delta.EditedFiles.ShouldBe([new TelemetryEditedFileStat(".cs", "backend", 1)]);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void Empty_input_goes_to_other(string? path)
    {
        EditedFileClassifier.Classify(path).ShouldBe(new EditedFileClassification(string.Empty, EditedFileDomains.Other));
    }

    [Test]
    public void Odd_extension_is_not_kept_as_a_label()
    {
        EditedFileClassifier.Classify("notes.this-is-not-a-real-extension-at-all").Extension.ShouldBe(string.Empty);
        EditedFileClassifier.Classify("a.b$c").Extension.ShouldBe(string.Empty);
    }
}
