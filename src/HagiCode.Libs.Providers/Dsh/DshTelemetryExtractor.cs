using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Dsh;

/// <summary>
/// Extracts session telemetry from the Dsh ACP message stream. See <see cref="AcpToolStreamTelemetryExtractorBase" /> for what is collected.
/// </summary>
public sealed class DshTelemetryExtractor : AcpToolStreamTelemetryExtractorBase
{
    /// <inheritdoc />
    public override string ProviderName => DshTelemetryExtractorFactory.Name;
}

/// <summary>
/// Creates Dsh telemetry extractors. Discovered by the provider assembly scan.
/// </summary>
public sealed class DshTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    internal const string Name = "dsh";

    /// <inheritdoc />
    public override string ProviderName => Name;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => new DshTelemetryExtractor().Capabilities;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new DshTelemetryExtractor();
}
