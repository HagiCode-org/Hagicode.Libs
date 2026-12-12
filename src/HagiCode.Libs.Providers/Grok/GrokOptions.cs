using HagiCode.Libs.Core.Acp;

namespace HagiCode.Libs.Providers.Grok;

/// <summary>
/// Describes a Grok Build ACP CLI invocation (<c>grok agent stdio</c>).
/// </summary>
public sealed record GrokOptions
{
    /// <summary>
    /// Gets or sets the custom Grok executable path.
    /// </summary>
    public string? ExecutablePath { get; init; }

    /// <summary>
    /// Gets or sets the working directory bound to the ACP session.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Gets or sets the optional Grok model override, in the form the CLI reports it. The provider does not apply a default model.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// Gets or sets the session identifier to resume with <c>session/load</c>.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Gets a value indicating whether session reuse was requested.
    /// </summary>
    public bool ReuseSession => !string.IsNullOrWhiteSpace(SessionId);

    /// <summary>
    /// Gets or sets the ACP bootstrap timeout.
    /// </summary>
    public TimeSpan? StartupTimeout { get; init; }

    /// <summary>
    /// Gets or sets environment variables injected into the Grok process.
    /// </summary>
    public IReadOnlyDictionary<string, string?> EnvironmentVariables { get; init; } = new Dictionary<string, string?>();

    /// <summary>
    /// Gets or sets a prepared plugin directory (<c>skills/&lt;name&gt;/SKILL.md</c>, optional <c>plugin.json</c>). When set, the
    /// process starts as <c>grok agent --plugin-dir &lt;dir&gt; stdio</c>.
    /// </summary>
    public string? PluginDirectory { get; init; }

    /// <summary>
    /// Gets or sets the decision channel for permission requests. The chosen option is sent back. When it is not set, or it does
    /// not choose an option, the provider rejects the request. It never auto-allows a tool.
    /// </summary>
    public AcpPermissionRequestHandler? PermissionDecisionHandler { get; init; }

    /// <summary>
    /// Gets or sets the decision channel for <c>_x.ai/ask_user_question</c>. It returns the answer, or <see langword="null" />
    /// to decline. When it is not set, the question is declined; the request is never answered with <c>-32601</c>.
    /// </summary>
    public Func<GrokUserQuestionRequest, CancellationToken, Task<GrokUserQuestionResponse?>>? AskUserQuestionHandler { get; init; }

    /// <summary>
    /// Gets or sets the images sent with the prompt as inline ACP image blocks, in order. The run fails when the agent does not
    /// advertise image prompts.
    /// </summary>
    public IReadOnlyList<GrokImageAttachment> ImageAttachments { get; init; } = [];

    /// <summary>
    /// Gets or sets the steering channel. Attach a new channel per execution; it accepts a follow-up only while a prompt runs.
    /// </summary>
    public GrokRunSteering? Steering { get; init; }

    /// <summary>
    /// Gets or sets additional raw CLI arguments placed before the managed <c>stdio</c> argument.
    /// Whitespace-only tokens are ignored, and duplicate <c>agent</c> or <c>stdio</c> tokens are skipped.
    /// </summary>
    public IReadOnlyList<string> ExtraArguments { get; init; } = [];
}
