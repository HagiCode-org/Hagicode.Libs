using HagiCode.Libs.Core.Acp;

namespace HagiCode.Libs.Providers.Qwen;

/// <summary>
/// Describes one Qwen Code execution over <c>qwen --acp</c>: the child process, the session and the turn. Authentication and
/// the model endpoint come from the Qwen Code user configuration (<c>~/.qwen</c>) or the environment.
/// </summary>
public sealed record QwenOptions
{
    /// <summary>
    /// Gets the images of the prompt, sent as ACP image blocks after the text. The caller applies <see cref="AcpImageInputLimits" />.
    /// The execution fails when the agent does not advertise <c>promptCapabilities.image</c>.
    /// </summary>
    public IReadOnlyList<AcpImageBlock> Images { get; init; } = [];

    /// <summary>Gets the executable path. When unset, <c>qwen</c> is resolved from the environment.</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>Gets the working directory of the session and the process. The current directory is used when unset.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Gets the model, passed as <c>--model</c>. Null keeps the configured model.</summary>
    public string? Model { get; init; }

    /// <summary>
    /// Gets the approval mode, passed as <c>--approval-mode</c>: <c>plan</c>, <c>default</c>, <c>auto-edit</c>, <c>auto</c> or
    /// <c>yolo</c>. Null keeps the configured mode.
    /// </summary>
    public string? ApprovalMode { get; init; }

    /// <summary>
    /// Gets the reasoning level of the session, set as the ACP option <c>reasoning_effort</c>: <c>low</c>, <c>medium</c>,
    /// <c>high</c>, <c>xhigh</c> or <c>max</c>. Null keeps the model's default. The execution fails when the model has no
    /// reasoning control.
    /// </summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="Model" /> must be a model that a <c>modelProviders</c> entry registers. Set it for a
    /// model routed through a gateway: without the entry, Qwen Code would send the request to the endpoint of its environment.
    /// </summary>
    public bool RequireRegisteredModel { get; init; }

    /// <summary>
    /// Gets the session to resume with <c>session/resume</c>. When it cannot be resumed, a new session is created and the
    /// lifecycle message reports it as restarted.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>Gets additional command-line arguments, appended after the provider's own.</summary>
    public IReadOnlyList<string> ExtraArguments { get; init; } = [];

    /// <summary>Gets the environment variables of the child process. A null value removes the variable.</summary>
    public IReadOnlyDictionary<string, string?> EnvironmentVariables { get; init; } = new Dictionary<string, string?>();

    /// <summary>Gets environment values injected for this run only. They have the lowest precedence.</summary>
    public IReadOnlyDictionary<string, string?> RunEnvironmentVariables { get; init; } = new Dictionary<string, string?>();

    /// <summary>Gets how long the handshake and the session creation may take each. The default is 60 seconds.</summary>
    public TimeSpan? StartupTimeout { get; init; }

    /// <summary>
    /// Gets the callback that decides each <c>session/request_permission</c> request. Null selects the one-time allow option.
    /// </summary>
    public AcpPermissionRequestHandler? PermissionHandler { get; init; }

    /// <summary>
    /// Gets the callback that answers the <c>ask_user_question</c> tool (<c>elicitation/create</c>). Null declines each question.
    /// </summary>
    public Func<QwenUserInputRequest, CancellationToken, Task<QwenUserInputResponse?>>? UserInputHandler { get; init; }

    /// <summary>Gets how long a question may stay unanswered before it is declined. The default is 30 minutes.</summary>
    public TimeSpan QuestionTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Gets the handle that queues follow-up text for the running turn. Create a new handle for each run.</summary>
    public QwenRunSteering? Steering { get; init; }

    /// <summary>Formats the options for diagnostics. Environment values and arguments are not printed.</summary>
    public override string ToString()
    {
        return $"QwenOptions {{ ExecutablePath = {ExecutablePath}, WorkingDirectory = {WorkingDirectory}, Model = {Model}, ApprovalMode = {ApprovalMode}, ReasoningEffort = {ReasoningEffort}, SessionId = {SessionId} }}";
    }
}
