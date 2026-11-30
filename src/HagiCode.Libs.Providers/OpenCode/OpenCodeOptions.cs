using HagiCode.Libs.Core.Acp;

namespace HagiCode.Libs.Providers.OpenCode;

/// <summary>
/// Describes one OpenCode execution over <c>opencode acp</c>: the child process, the session and the turn.
/// </summary>
public sealed record OpenCodeOptions
{
    /// <summary>
    /// Gets or sets the custom OpenCode executable path. When unset, <c>opencode</c> is resolved from the environment.
    /// </summary>
    public string? ExecutablePath { get; init; }

    /// <summary>
    /// Gets or sets the working directory of the session. It is passed as <c>cwd</c> and becomes the process working directory.
    /// It must be an absolute path. When unset, the current directory is used.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Gets or sets extra directories the session may read, passed as <c>additionalDirectories</c>. Each must be an absolute path
    /// without glob characters, or the execution fails before the prompt is sent.
    /// </summary>
    public IReadOnlyList<string> AdditionalDirectories { get; init; } = [];

    /// <summary>
    /// Gets or sets the model, in the form <c>&lt;provider&gt;/&lt;model&gt;</c> as the process offers it. It is selected through
    /// <c>session/set_config_option</c>, never through a command-line flag. Null keeps the OpenCode default.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// Gets or sets the reasoning effort (the <c>thought_level</c> configuration option). Null keeps the OpenCode default.
    /// </summary>
    public string? Effort { get; init; }

    /// <summary>
    /// Gets or sets the agent mode (the <c>mode</c> configuration option), for example <c>build</c> or <c>plan</c>. Null keeps the
    /// OpenCode default.
    /// </summary>
    public string? Mode { get; init; }

    /// <summary>
    /// Gets or sets the session identifier to resume. The session is resumed in a new process with <c>session/resume</c>. When it
    /// cannot be resumed, a new session is created and the lifecycle message reports it as restarted.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets or sets the environment variables for the child process. A null value removes the variable. They win over the resolved
    /// runtime environment and <see cref="RunEnvironmentVariables"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string?> EnvironmentVariables { get; init; } = new Dictionary<string, string?>();

    /// <summary>
    /// Gets or sets environment values injected for this run only, such as the HagiCode session and project variables. They sit
    /// below the resolved environment and <see cref="EnvironmentVariables"/> in precedence. A null value is dropped.
    /// </summary>
    public IReadOnlyDictionary<string, string?> RunEnvironmentVariables { get; init; } = new Dictionary<string, string?>();

    /// <summary>
    /// Gets or sets skill directories added to <c>skills.paths</c> of the inline configuration (<c>OPENCODE_CONFIG_CONTENT</c>) of the
    /// child process. A value already in <see cref="EnvironmentVariables"/>, or else in this process's environment, is extended, never
    /// replaced.
    /// </summary>
    public IReadOnlyList<string> SkillPaths { get; init; } = [];

    /// <summary>
    /// Gets or sets the image attachments sent as ACP image content blocks after the prompt text. They are sent only when the agent
    /// reports image prompt support in its handshake. Otherwise they are not sent, and the caller delivers them another way.
    /// </summary>
    public IReadOnlyList<AcpImageBlock> Images { get; init; } = [];

    /// <summary>
    /// Gets or sets how long the process may take to answer the handshake and session creation. Configuration uses RequestTimeout. The default is 15
    /// seconds.
    /// </summary>
    public TimeSpan? StartupTimeout { get; init; }

    /// <summary>
    /// Gets or sets how long a non-prompt request (such as a configuration change or a steer) may take. The prompt itself is not
    /// bounded by this value.
    /// </summary>
    public TimeSpan? RequestTimeout { get; init; }

    /// <summary>
    /// Gets or sets the callback that decides each <c>session/request_permission</c> request. Null keeps the default answer, which
    /// selects the one-time allow option. <c>always</c> is never selected on the provider's own.
    /// </summary>
    public AcpPermissionRequestHandler? PermissionHandler { get; init; }

    /// <summary>
    /// Gets or sets the callback that answers the questions the agent asks (<c>elicitation/create</c> form requests).
    /// It is <see langword="null" /> by default: a question is then declined at once, so the agent is never left waiting.
    /// </summary>
    /// <remarks>
    /// The handler runs as a background task per question, so the stream keeps flowing while a user thinks. It receives a token
    /// that is cancelled when <see cref="QuestionTimeout"/> passes, the run ends, or the caller cancels. Returning <see langword="null"/>,
    /// timing out, or throwing declines the question. A value that is not one of the offered labels is sent as custom text.
    /// </remarks>
    public Func<OpenCodeUserInputRequest, CancellationToken, Task<OpenCodeUserInputResponse?>>? UserInputHandler { get; init; }

    /// <summary>
    /// Gets or sets how long an interactive question may stay unanswered. When it passes, the question is declined and the run goes
    /// on to its normal result. The default is 30 minutes. Use <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> to wait without
    /// a limit. A value that is neither positive nor infinite is rejected with an <see cref="ArgumentException"/> before any request
    /// is sent, when <see cref="UserInputHandler"/> is set.
    /// </summary>
    public TimeSpan QuestionTimeout { get; init; } = DefaultQuestionTimeout;

    /// <summary>
    /// The default value of <see cref="QuestionTimeout"/>.
    /// </summary>
    public static readonly TimeSpan DefaultQuestionTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets or sets the handle that sends follow-up text into this run's running turn through <c>_session/steering</c>. It is
    /// <see langword="null"/> by default. Create a new handle for each run.
    /// </summary>
    public OpenCodeRunSteering? Steering { get; init; }

    /// <summary>
    /// Gets or sets how long an accepted steer may wait for the steering answer before it is reported as not steerable. The default
    /// is 5 minutes. A value that is not positive and finite is rejected with an <see cref="ArgumentOutOfRangeException"/> before any
    /// request is sent, when <see cref="Steering"/> is set.
    /// </summary>
    public TimeSpan SteerDeliveryTimeout { get; init; } = DefaultSteerDeliveryTimeout;

    /// <summary>
    /// The default value of <see cref="SteerDeliveryTimeout"/>.
    /// </summary>
    public static readonly TimeSpan DefaultSteerDeliveryTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets or sets whether the provider reports the agent work of the run (subagents the agent started) as
    /// <c>agent_work_snapshot</c> messages. The default is <see langword="true"/>. When <see langword="false"/>, subagent updates are
    /// not tracked, and a turn ends as soon as the prompt completes.
    /// </summary>
    public bool EmitAgentWorkSnapshots { get; init; } = true;

    /// <summary>
    /// Gets or sets how long a turn stays open after the prompt completed while a subagent item is still running. The default is 10
    /// minutes. When it passes, the still-active items are reported as <c>stopped</c>. Use
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> to wait without a limit. A value that is neither positive nor infinite
    /// is rejected with an <see cref="ArgumentException"/> before any request is sent.
    /// </summary>
    public TimeSpan AgentWorkWaitTimeout { get; init; } = DefaultAgentWorkWaitTimeout;

    /// <summary>
    /// Gets or sets how long the turn waits, once no subagent is active, for more updates before it returns. The default is 2
    /// seconds. Zero returns at once. A negative or infinite value is rejected with an <see cref="ArgumentException"/>.
    /// </summary>
    public TimeSpan AgentWorkSettleInterval { get; init; } = DefaultAgentWorkSettleInterval;

    /// <summary>
    /// The default value of <see cref="AgentWorkWaitTimeout"/>.
    /// </summary>
    public static readonly TimeSpan DefaultAgentWorkWaitTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The default value of <see cref="AgentWorkSettleInterval"/>.
    /// </summary>
    public static readonly TimeSpan DefaultAgentWorkSettleInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Formats the options for diagnostics. Environment values are not printed.
    /// </summary>
    public override string ToString()
    {
        return $"OpenCodeOptions {{ ExecutablePath = {ExecutablePath}, WorkingDirectory = {WorkingDirectory}, Model = {Model}, Effort = {Effort}, Mode = {Mode}, SessionId = {SessionId}, UserInputHandler = {(UserInputHandler is null ? "null" : "set")}, QuestionTimeout = {QuestionTimeout} }}";
    }
}
