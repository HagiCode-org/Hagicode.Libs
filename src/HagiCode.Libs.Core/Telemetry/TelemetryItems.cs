namespace HagiCode.Libs.Core.Telemetry;

/// <summary>How a session ended. Moves forward only: Running, then one terminal state.</summary>
public enum SessionTelemetryEndStatus
{
    /// <summary>Still running, or no end was observed.</summary>
    Running = 0,

    /// <summary>Stopped by the user before completion.</summary>
    Interrupted = 1,

    /// <summary>Ended with an error.</summary>
    Failed = 2,

    /// <summary>Finished normally.</summary>
    Completed = 3,
}

/// <summary>The startup facts of a session. Only labels and names, no free text.</summary>
/// <param name="Hero">Hero name or identifier.</param>
/// <param name="AgentCli">The Agent CLI provider name.</param>
/// <param name="Model">The model at startup.</param>
/// <param name="ScenarioKey">The <c>hagiTaskScriptKey</c> or empty.</param>
/// <param name="Phase">The proposal phase or empty.</param>
public sealed record TelemetryStartupFacts(string? Hero = null, string? AgentCli = null, string? Model = null, string? ScenarioKey = null, string? Phase = null);

/// <summary>A skill loaded at startup. Identity is the whole record.</summary>
/// <param name="Name">The skill name.</param>
/// <param name="Source">The source label: own, global, dynamic, built-in, or another declared source.</param>
/// <param name="Kit">The Kit it came from, or empty.</param>
public sealed record TelemetryLoadedSkill(string Name, string Source, string Kit = "");

/// <summary>A skill invoked during the session. Identity is (Name, Phase).</summary>
/// <param name="Name">The skill name.</param>
/// <param name="Phase">The phase of the invocation, or empty.</param>
/// <param name="Count">The invocation count.</param>
/// <param name="FirstAtUtc">First invocation time.</param>
/// <param name="LastAtUtc">Latest invocation time.</param>
public sealed record TelemetrySkillInvocation(string Name, string Phase, long Count, DateTimeOffset? FirstAtUtc = null, DateTimeOffset? LastAtUtc = null);

/// <summary>Aggregated tool usage. Identity is (Tool, Toolkit).</summary>
/// <param name="Tool">The tool name.</param>
/// <param name="Toolkit">The toolkit or MCP service the tool belongs to, or empty.</param>
/// <param name="CallCount">Invocations.</param>
/// <param name="SuccessCount">Successful calls.</param>
/// <param name="FailureCount">Failed calls.</param>
/// <param name="TotalElapsedMs">Total elapsed time, or <see langword="null" /> when the CLI does not report timing.</param>
/// <param name="MaxElapsedMs">Longest call, or <see langword="null" /> when the CLI does not report timing.</param>
/// <param name="InputBytes">Input information volume in bytes (or characters when only that is known).</param>
/// <param name="OutputBytes">Output information volume in bytes (or characters when only that is known).</param>
public sealed record TelemetryToolStat(
    string Tool,
    string Toolkit,
    long CallCount,
    long SuccessCount,
    long FailureCount,
    long? TotalElapsedMs = null,
    long? MaxElapsedMs = null,
    long InputBytes = 0,
    long OutputBytes = 0);

/// <summary>Edited files bucketed by extension and domain. Identity is (Extension, Domain).</summary>
/// <param name="Extension">Lowercase extension with the leading dot, or empty.</param>
/// <param name="Domain">The domain label, see <see cref="EditedFileDomains" />.</param>
/// <param name="Count">Edited file count.</param>
public sealed record TelemetryEditedFileStat(string Extension, string Domain, long Count);

/// <summary>Tokens and cost per model. Identity is the model. A <see langword="null" /> field was not collected, it is not zero.</summary>
/// <param name="Model">The model name.</param>
/// <param name="InputTokens">Input tokens.</param>
/// <param name="OutputTokens">Output tokens.</param>
/// <param name="CacheReadTokens">Cache read tokens.</param>
/// <param name="CacheWriteTokens">Cache write tokens.</param>
/// <param name="EstimatedCostUsd">Estimated cost in USD.</param>
public sealed record TelemetryModelUsage(
    string Model,
    long? InputTokens = null,
    long? OutputTokens = null,
    long? CacheReadTokens = null,
    long? CacheWriteTokens = null,
    decimal? EstimatedCostUsd = null);

/// <summary>Information volume of the exchanged messages.</summary>
/// <param name="MessageCount">Complete messages.</param>
/// <param name="StreamingIncrementCount">Streaming increments.</param>
/// <param name="TotalBytes">Total bytes of the exchanged messages.</param>
public sealed record TelemetryInformationVolume(long MessageCount = 0, long StreamingIncrementCount = 0, long TotalBytes = 0);

/// <summary>Process metrics of a session.</summary>
/// <param name="TurnCount">Turns.</param>
/// <param name="ElapsedMs">Elapsed running time.</param>
/// <param name="UserCorrections">Number of user corrections.</param>
public sealed record TelemetryProcessMetrics(long? TurnCount = null, long? ElapsedMs = null, long? UserCorrections = null);

/// <summary>The domain labels used for edited-file classification.</summary>
public static class EditedFileDomains
{
    /// <summary>Backend code.</summary>
    public const string Backend = "backend";

    /// <summary>Frontend code.</summary>
    public const string Frontend = "frontend";

    /// <summary>Localization resources.</summary>
    public const string Localization = "localization";

    /// <summary>Documentation.</summary>
    public const string Docs = "docs";

    /// <summary>Tests.</summary>
    public const string Test = "test";

    /// <summary>Configuration.</summary>
    public const string Config = "config";

    /// <summary>Explicit unclassified bucket.</summary>
    public const string Other = "other";

    /// <summary>All domain labels.</summary>
    public static IReadOnlyList<string> All { get; } = [Backend, Frontend, Localization, Docs, Test, Config, Other];
}
