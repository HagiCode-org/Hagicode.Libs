using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.DeepAgents;

/// <summary>
/// Extracts session telemetry from the DeepAgents ACP message stream. See <see cref="AcpToolStreamTelemetryExtractorBase" /> for what is collected.
/// </summary>
public sealed class DeepAgentsTelemetryExtractor : AcpToolStreamTelemetryExtractorBase
{
    /// <inheritdoc />
    public override string ProviderName => DeepAgentsTelemetryExtractorFactory.Name;
}

/// <summary>
/// Creates DeepAgents telemetry extractors. Discovered by the provider assembly scan.
/// </summary>
public sealed class DeepAgentsTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    internal const string Name = "deepagents";

    /// <inheritdoc />
    public override string ProviderName => Name;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => new DeepAgentsTelemetryExtractor().Capabilities;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new DeepAgentsTelemetryExtractor();
}
