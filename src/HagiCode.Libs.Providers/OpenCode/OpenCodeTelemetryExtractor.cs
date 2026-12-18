using System.Text.Json;
using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.OpenCode;

/// <summary>
/// Extracts session telemetry from the mapped OpenCode ACP message stream: chunks, tool calls with outcome,
/// the <c>skill</c> tool, edits (by extension and domain) and the usage of <c>terminal.completed</c>.
/// OpenCode reports no model per usage, no cache write tokens and no tool timing.
/// </summary>
internal sealed class OpenCodeTelemetryExtractor() : BatchCTelemetryExtractorBase(OpenCodeTelemetryExtractorFactory.Name, OpenCodeTelemetryExtractorFactory.Declared)
{
    protected override bool IsStreamingIncrement(JsonElement content) => true;

    protected override string? ResolveRawToolName(JsonElement content, JsonElement update) => GetString(update, "name");

    protected override bool IsSkillTool(string tool) => string.Equals(tool, "skill", StringComparison.OrdinalIgnoreCase);

    protected override SessionTelemetryDelta ReadUsage(string type, JsonElement content)
    {
        if (!type.StartsWith("terminal.", StringComparison.Ordinal) || content.ValueKind != JsonValueKind.Object
            || !content.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return SessionTelemetryDelta.Empty;
        }

        var input = BatchCUsageReader.Long(usage, "input_tokens", "inputTokens");
        var output = BatchCUsageReader.Long(usage, "output_tokens", "outputTokens");
        var cacheRead = BatchCUsageReader.Long(usage, "cached_read_tokens", "cachedReadTokens");
        return new SessionTelemetryDelta { Models = [CreateUsage(null, input, output, cacheRead, null, null)] };
    }
}

/// <summary>Creates <see cref="OpenCodeTelemetryExtractor" /> instances.</summary>
public sealed class OpenCodeTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    internal const string Name = "opencode";

    internal static readonly TelemetryCompleteness Declared = new(new Dictionary<TelemetryMetricGroup, TelemetryCollectionState>
    {
        [TelemetryMetricGroup.StartupLoad] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.SkillInvocations] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.ToolCalls] = TelemetryCollectionState.Partial,
        [TelemetryMetricGroup.EditedFiles] = TelemetryCollectionState.Partial,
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
    public override ISessionTelemetryExtractor Create() => new OpenCodeTelemetryExtractor();
}
