using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Codebuddy;

/// <summary>
/// Extracts session telemetry from the Codebuddy ACP message stream. See <see cref="AcpToolStreamTelemetryExtractorBase" /> for what is collected.
/// </summary>
public sealed class CodebuddyTelemetryExtractor : AcpToolStreamTelemetryExtractorBase
{
    /// <inheritdoc />
    public override string ProviderName => CodebuddyTelemetryExtractorFactory.Name;
}

/// <summary>
/// Creates Codebuddy telemetry extractors. Discovered by the provider assembly scan.
/// </summary>
public sealed class CodebuddyTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    internal const string Name = "codebuddy";

    /// <inheritdoc />
    public override string ProviderName => Name;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => new CodebuddyTelemetryExtractor().Capabilities;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new CodebuddyTelemetryExtractor();
}
