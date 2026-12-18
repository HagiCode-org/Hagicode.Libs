using HagiCode.Libs.Core.Telemetry;

namespace HagiCode.Libs.Core.Tests.Telemetry;

public sealed class TelemetryExtensionTests
{
    [Test]
    public void Valid_counter_and_label_are_accepted()
    {
        new TelemetryExtension("kit-loading", "loaded_but_unused", 3).TryValidate(TelemetryExtensionLimits.Default, out var reason).ShouldBeTrue();
        reason.ShouldBeNull();
        new TelemetryExtension("kit-loading", "mode", Label: "dynamic").TryValidate(TelemetryExtensionLimits.Default, out _).ShouldBeTrue();
    }

    [Test]
    public void Oversized_values_are_rejected_not_truncated()
    {
        var limits = new TelemetryExtensionLimits(MaxNamespaceLength: 8, MaxKeyLength: 8, MaxLabelLength: 8);
        new TelemetryExtension("namespace-too-long", "k", 1).TryValidate(limits, out _).ShouldBeFalse();
        new TelemetryExtension("ns", "key-too-long", 1).TryValidate(limits, out _).ShouldBeFalse();
        var label = new TelemetryExtension("ns", "k", Label: "label-too-long");
        label.TryValidate(limits, out var reason).ShouldBeFalse();
        reason!.ShouldNotContain("label-too-long");
        label.Label.ShouldBe("label-too-long"); // never mutated
    }

    [TestCase("has space")]
    [TestCase("/home/user/secret.txt ")]
    [TestCase("line\nbreak")]
    [TestCase("")]
    public void Sensitive_or_free_text_shapes_are_rejected(string value)
    {
        new TelemetryExtension("ns", "k", Label: value).TryValidate(TelemetryExtensionLimits.Default, out _).ShouldBeFalse();
    }

    [Test]
    public void Exactly_one_of_counter_and_label_is_required()
    {
        new TelemetryExtension("ns", "k").TryValidate(TelemetryExtensionLimits.Default, out _).ShouldBeFalse();
        new TelemetryExtension("ns", "k", 1, "x").TryValidate(TelemetryExtensionLimits.Default, out _).ShouldBeFalse();
    }
}
