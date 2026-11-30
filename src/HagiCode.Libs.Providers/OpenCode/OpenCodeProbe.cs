using System.Text.Json;

namespace HagiCode.Libs.Providers.OpenCode;

/// <summary>
/// One value of a model configuration option offered by <c>opencode acp</c>.
/// </summary>
/// <param name="Value">The value sent back with <c>session/set_config_option</c>, in the form <c>&lt;provider&gt;/&lt;model&gt;</c>.</param>
/// <param name="Name">The display name the process gave the model.</param>
public sealed record OpenCodeModelOption(string Value, string Name);

/// <summary>
/// The result of a probe: a short-lived <c>opencode acp</c> process that completes the handshake and creates a session, without a
/// prompt. It carries the facts a caller needs to show the agent state and to offer models.
/// </summary>
public sealed record OpenCodeProbeResult
{
    /// <summary>Gets whether the handshake and the session creation succeeded.</summary>
    public bool Success { get; init; }

    /// <summary>Gets the stage that failed (for example <c>handshake</c>, <c>session</c> or <c>configuration</c>), or null on success.</summary>
    public string? FailureStage { get; init; }

    /// <summary>Gets the failure message, or null on success.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Gets the agent name the process reported.</summary>
    public string? AgentName { get; init; }

    /// <summary>Gets the agent version the process reported.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>Gets the first authentication method the agent names, such as <c>opencode-login</c>, or null when none was named.</summary>
    public string? AuthenticationMethod { get; init; }

    /// <summary>Gets whether the agent accepts image prompt blocks.</summary>
    public bool ImagesSupported { get; init; }

    /// <summary>Gets the identifier of the probe session.</summary>
    public string? SessionId { get; init; }

    /// <summary>Gets the model options of the session, after the first model update or a short bounded wait.</summary>
    public IReadOnlyList<OpenCodeModelOption> Models { get; init; } = [];

    /// <summary>Gets the model the process selected by default, or null when it reported none.</summary>
    public string? DefaultModel { get; init; }
}

/// <summary>
/// An OpenCode execution or probe failed at a named stage: process start, handshake, session, configuration or prompt.
/// </summary>
public sealed class OpenCodeExecutionException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="OpenCodeExecutionException" /> class.
    /// </summary>
    /// <param name="stage">The stage that failed.</param>
    /// <param name="message">The failure message.</param>
    /// <param name="innerException">The underlying exception, when there is one.</param>
    public OpenCodeExecutionException(string stage, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Stage = stage;
    }

    /// <summary>Gets the stage that failed.</summary>
    public string Stage { get; }
}
