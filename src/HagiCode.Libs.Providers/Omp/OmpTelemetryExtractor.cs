using HagiCode.Libs.Core.Telemetry;
using HagiCode.Libs.Providers.Pi;
using HagiCode.Libs.Providers.Telemetry;

namespace HagiCode.Libs.Providers.Omp;

/// <summary>
/// Extracts session telemetry from the mapped Omp JSON event stream. Omp's mapper emits the same message shapes as Pi,
/// so the Pi extractor logic is reused under the Omp provider name.
/// </summary>
internal sealed class OmpTelemetryExtractor() : PiTelemetryExtractor(OmpTelemetryExtractorFactory.Name, OmpTelemetryExtractorFactory.Declared);

/// <summary>Creates <see cref="OmpTelemetryExtractor" /> instances.</summary>
public sealed class OmpTelemetryExtractorFactory : SessionTelemetryExtractorFactoryBase
{
    internal const string Name = "omp";

    internal static readonly TelemetryCompleteness Declared = PiTelemetryExtractorFactory.Declared;

    /// <inheritdoc />
    public override string ProviderName => Name;

    /// <inheritdoc />
    public override TelemetryCompleteness Capabilities => Declared;

    /// <inheritdoc />
    public override ISessionTelemetryExtractor Create() => new OmpTelemetryExtractor();
}
