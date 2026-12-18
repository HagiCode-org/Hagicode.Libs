namespace HagiCode.Libs.Core.Telemetry;

/// <summary>
/// The schema and collector versions a telemetry record was written with.
/// </summary>
/// <param name="SchemaVersion">The version of the record layout.</param>
/// <param name="CollectorVersion">The version of the collector and extractors that produced the data.</param>
public sealed record SessionTelemetryVersions(int SchemaVersion, string CollectorVersion)
{
    /// <summary>The current record layout version.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The current collector version.</summary>
    public const string CurrentCollectorVersion = "1.0.0";

    /// <summary>Gets the versions written by this build.</summary>
    public static SessionTelemetryVersions Current { get; } = new(CurrentSchemaVersion, CurrentCollectorVersion);
}
