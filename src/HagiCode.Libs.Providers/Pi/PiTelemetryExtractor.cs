using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Pi;

/// <summary>
/// Extracts session telemetry from the mapped Pi JSON event stream. Shared with Omp, whose mapper emits the same message shapes.
/// <para>
/// Token usage comes from complete assistant messages and from the terminal message. Pi's incremental wire format
/// carries usage on assistant messages only at their end, which the mapper does not forward as messages. The mapper
/// (<c>PiJsonEventMapper</c>) therefore sums the usage of every model call of a run into the terminal message, so a run with
/// tool calls is counted in full. Tokens stays declared partial: cost and cache fields depend on what the model provider
/// reports. A usage object identical to the one counted just before is not counted twice.
/// </para>
/// </summary>
internal class PiTelemetryExtractor(string providerName, TelemetryCompleteness capabilities) : BatchCTelemetryExtractorBase(providerName, capabilities)
{
    private string? _lastUsageRaw;

    public PiTelemetryExtractor()
        : this(PiTelemetryExtractorFactory.Name, PiTelemetryExtractorFactory.Declared)
    {
    }

    protected override bool IsStreamingIncrement(JsonElement content) =>
        content.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.True;

    protected override string? ResolveRawToolName(JsonElement content, JsonElement update) => GetString(content, "tool_name");

    protected override string? ReadModel(JsonElement content) => GetString(content, "model") ?? GetString(content, "response_model");

    protected override SessionTelemetryDelta ReadUsage(string type, JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object || !content.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return SessionTelemetryDelta.Empty;
        }

        var raw = usage.GetRawText();
        if (string.Equals(raw, _lastUsageRaw, StringComparison.Ordinal))
        {
            return SessionTelemetryDelta.Empty;
        }

        _lastUsageRaw = raw;
        var entry = CreateUsage(
            ReadModel(content),
            BatchCUsageReader.Long(usage, "input"),
            BatchCUsageReader.Long(usage, "output"),
            BatchCUsageReader.Long(usage, "cacheRead"),
            BatchCUsageReader.Long(usage, "cacheWrite"),
            BatchCUsageReader.Decimal(usage, "cost", "total"));
        return new SessionTelemetryDelta { Models = [entry] };
    }
}

/// <summary>Creates <see cref="PiTelemetryExtractor" /> instances.</summary>
public sealed class PiTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    internal const string Name = "pi";

    internal static readonly TelemetryCompleteness Declared = new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
    {
        [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.NotCollected,
        [TelemetryMetricGroup.ToolCalls] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EditedFiles] = TelemetryCollectionState.Collected,
        [TelemetryMetricGroup.InformationVolume] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.Tokens] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.Turns] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EndStatus] = TelemetryCollectionState.Collected,
    });

    /// <inheritdoc />
    public override string ProviderName => Name;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => Declared;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new PiTelemetryExtractor();
}
