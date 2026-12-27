# HagiCode.Libs.Providers

`HagiCode.Libs.Providers` builds on `HagiCode.Libs.Core` and adds reusable provider abstractions plus built-in integrations for Claude Code, Copilot, Codex, DeepAgents, CodeBuddy, Antigravity, Grok Build, Junie, Hermes, Dsh, Kimi, Kiro, OpenCode, Pi, OMP, and QoderCLI.

## What is included

- The `ICliProvider` and `ICliProvider<TOptions>` contracts for provider-oriented integrations
- Built-in provider implementations for the supported HagiCode CLI backends
- `AddHagiCodeLibs()` for dependency injection registration
- A provider registry for resolving providers by name or alias
- Registration of the shared `ICliExecutionFacade` for provider-side probes or adapters
- Registration of the shared `CliProviderPoolCoordinator`, Hermes pool defaults, and ACP/runtime reuse backends
- Single-attempt provider primitives that preserve native thread or session context for upstream retry orchestration

## Install

```bash
dotnet add package HagiCode.Libs.Providers
```

If your application uses dependency injection, also reference `Microsoft.Extensions.DependencyInjection`.

## Dependency injection entry point

```csharp
using HagiCode.Libs.Core.Execution;
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.Codebuddy;
using HagiCode.Libs.Providers.Copilot;
using HagiCode.Libs.Providers.Codex;
using HagiCode.Libs.Providers.DeepAgents;
using HagiCode.Libs.Providers.Dsh;
using HagiCode.Libs.Providers.Junie;
using HagiCode.Libs.Providers.Hermes;
using HagiCode.Libs.Providers.Kimi;
using HagiCode.Libs.Providers.Kiro;
using HagiCode.Libs.Providers.OpenCode;
using HagiCode.Libs.Providers.Omp;
using HagiCode.Libs.Providers.Pi;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddHagiCodeLibs();

await using var serviceProvider = services.BuildServiceProvider();
var executionFacade = serviceProvider.GetRequiredService<ICliExecutionFacade>();
var codebuddy = serviceProvider.GetRequiredService<ICliProvider<CodebuddyOptions>>();
var copilot = serviceProvider.GetRequiredService<ICliProvider<CopilotOptions>>();
var codex = serviceProvider.GetRequiredService<ICodexProvider>();
var deepAgents = serviceProvider.GetRequiredService<ICliProvider<DeepAgentsOptions>>();
var dsh = serviceProvider.GetRequiredService<ICliProvider<DshOptions>>();
var junie = serviceProvider.GetRequiredService<ICliProvider<JunieOptions>>();
var hermes = serviceProvider.GetRequiredService<ICliProvider<HermesOptions>>();
var kimi = serviceProvider.GetRequiredService<ICliProvider<KimiOptions>>();
var kiro = serviceProvider.GetRequiredService<ICliProvider<KiroOptions>>();
var openCode = serviceProvider.GetRequiredService<ICliProvider<OpenCodeOptions>>();
var pi = serviceProvider.GetRequiredService<ICliProvider<PiOptions>>();
var omp = serviceProvider.GetRequiredService<ICliProvider<OmpOptions>>();
```

The same DI graph also exposes the shared pool services for Hermes diagnostics or explicit cleanup:

```csharp
using HagiCode.Libs.Providers.Pooling;

var poolCoordinator = serviceProvider.GetRequiredService<CliProviderPoolCoordinator>();
var poolDefaults = serviceProvider.GetRequiredService<CliProviderPoolConfigurationRegistry>();
```

## Shared adapter parity

`Claude Code`、`CodeBuddy`、`Hermes` 现在与 `hagicode-core` 的对应 provider 薄适配层共享同一套 libs-backed 实现。重点是：

- `Claude Code` 继续保留 raw stream / resume 语义，但 `ClaudeCodeProvider` 现在固定按次启动并回收本地 CLI 进程，不再做 warm transport reuse
- `ClaudeCodeOptions.UserInputHandler`（默认 `null`，此时行为不变）让代理在运行中向用户提问：设置后 provider 会给 CLI 追加 `--permission-prompt-tool stdio`，CLI 因此注册 `AskUserQuestion` 并把权限询问以 `control_request` 发给宿主。`AskUserQuestion` 请求（`ClaudeUserInputRequest`）在后台任务里交给 handler，等待回答期间流不会被阻塞；handler 返回每个问题文本对应的选项 label 或自由文本，provider 写回 `control_response`（`allow` + `updatedInput` = 原输入加 `answers`，多选用逗号加空格拼成一个字符串）。handler 返回 `null`、抛异常、超过 `QuestionTimeout`（默认 30 分钟）都会以 `deny` 加说明回复，CLI 把该调用记入 `permission_denials`，运行仍正常结束；调用方取消则尽力发送 `deny` 后以 `OperationCanceledException` 结束。提问挂起期间，`PromptStartTimeout`、`SubagentBackgroundWorkTimeout` 与监视器截止时间加 `BackgroundWorkGracePeriod` 不会结束运行，问题解决后重新生效。其他 `can_use_tool` 请求不经过 handler，立即以固定文案 `deny`，与 CLI 不批准该工具时的结果一致；CLI 对宿主 `control_response` 的回显会被丢弃。提问按工具名识别（CLI 2.1.159 不带 `requires_user_interaction`，2.1.292 带）。交互请求同时以 `control_request` 流消息、按到达位置交给调用方（`ClaudeUserInputRequest.TryFromCliMessage` 可读回），与 `agent_work_snapshot` 一样，持久化或解析整条流的调用方必须识别并跳过或处理它；provider 自行回复的请求不会向外传递。是否设置 `UserInputHandler` 由宿主按每次运行决定，Libs 不施加自己的策略。
- `PiOptions.UserInputHandler`（默认 `null`，此时命令行、关闭的 stdin、按进程退出结束的行为与扩展都保持不变）让 Pi 代理向用户提问：设置后（且未设置 `DisableAllTools`，否则忽略 handler）provider 改用 `pi --mode rpc`，通过 `-e` 加载内置的 `ask_user_question` 扩展，prompt 作为 RPC `prompt` 命令发送，其余选项含义不变；会话 id 由 `get_state` 取得，以 `agent_settled` 而非进程退出作为运行结束，其余事件仍交给同一个 `PiJsonEventMapper`。问题经一个带版本标记 `hagicode:ask_user_question:v1` 的 `input` 对话框传递（标题 = 标记 + 换行 + JSON，回答 = 值里的 JSON），在后台任务交给 handler；多选用逗号加空格拼成一个字符串。handler 返回 `null`、抛异常或超过 `QuestionTimeout`（默认 30 分钟）都以取消回复该对话框，代理得知用户拒绝回答，运行仍正常结束；其他扩展的对话框一律回复取消，纯通知类请求忽略。调用方取消会先取消未决对话框、发送 `abort`、关闭 stdin，超时仍未退出则终止进程，随后以 `OperationCanceledException` 结束。用户扩展同样注册了 `ask_user_question` 时 Pi 会启动失败（退出码 1、无输出），provider 识别后记录警告并回退到 JSON print 模式（无提问）。问题同时以 `extension_ui_request` 流消息按到达位置交给调用方（`PiUserInputRequest.TryFromCliMessage` 可读回），提问工具自身的调用与结果仍是普通 `tool.*` 消息，由调用方决定是否隐藏。详见根目录 README 的 Pi provider 一节。
- `OmpOptions.UserInputHandler`（默认 `null`，此时命令行、关闭的 stdin、按进程退出结束的行为都保持不变）让 OMP 代理通过 OMP 内置的 `ask` 工具向用户提问：设置后（且未设置 `DisableAllTools`，否则忽略 handler）provider 改用 `omp --mode rpc-ui`（不加 `--no-ui`、不加扩展；非空的 `AllowedTools` 会追加 `ask`），其余选项含义不变；先发送 `set_ask_dialog`（OMP 每个进程默认关闭结构化提问），成功后用 `get_state` 取会话 id，再以 RPC `prompt` 命令发送提示词；运行以 `session_settled` 而非进程退出结束（`prompt_result` 之后后台任务仍可能唤醒代理），结果按 `prompt_result.status` 判定，其余事件仍交给同一个 `OmpJsonEventMapper`（`rpc-ui` 附在 `message_update` 上、序列化时已包含后续增量的消息快照会先去掉，文本与思考事件与 JSON 模式完全一致；工具调用事件保留 `partial`，因此首条 `tool.call` 就带有真实的调用 id 与工具名）。每个 `ask` 请求在后台任务交给 handler，回答按问题顺序写成 `{id, selectedOptions, customInput?}`：单选只有文本等于某个选项 label 时才选中该项，多选只有文本能按逗号加空格拆成互不重复的选项 label（优先匹配最长 label）时才选中，其余一律作为 `customInput`，从不发送 OMP 会拒绝的形状。handler 返回 `null`、缺少某个问题的回答、抛异常或超过 `QuestionTimeout`（默认 30 分钟）都回复 `{cancelled:true}`；**与 Claude、Pi 不同，OMP 随即以 `aborted` 结束本次运行**，provider 把它当作正常结束（`terminal.completed`，`stop_reason: "aborted"`）；不发送 `timedOut` 标记（OMP 会替用户自动选推荐项并继续）。其他扩展的对话框一律回复取消，纯通知类请求忽略；OMP 自己发来的 `cancel` 帧会取消对应 handler 且不回复。调用方取消只发送 `abort`（不为未决问题单独回复），等 OMP 结束并 settle 后关闭 stdin，超时仍未退出则终止进程，随后以 `OperationCanceledException` 结束。OMP 拒绝 `set_ask_dialog`（没有该命令的旧版本）时不发送提示词，provider 记录带版本的警告并回退到 JSON print 模式（无提问）。问题同时以 `extension_ui_request` 流消息按到达位置交给调用方（`OmpUserInputRequest.TryFromCliMessage` 可读回），`ask` 工具自身的调用与结果仍是普通 `tool.*` 消息。已在 omp 18.10.4 上验证；详见根目录 README 的 OMP provider 一节。
- 调用方取消（`CancellationToken`）会以 `OperationCanceledException` 结束流，不会被当作正常的流结束；只有子代理等待计时器触发的静默停止会被吞掉。取消后 transport 会被释放，进程随之回收
- `CodeBuddy` 的 tool update 归一化与 permission-mode 映射统一落在 `CodebuddyProvider`
- `Hermes` 的 ACP session reuse、fallback 文本聚合与 lifecycle 诊断统一落在 `HermesProvider`
- `HagiCode.Libs.Providers` 只负责单次执行并保留 provider-native 会话上下文；如果上层需要重试，必须在 provider 调用边界之外显式编排

`ProviderRegistry` 的规范名称与兼容别名也已统一：

- `claude-code` -> `claude`, `claudecode`, `anthropic-claude`
- `codebuddy` -> `codebuddy-cli`
- `hermes` -> `hermes-cli`
- `pi` -> `pi-cli`

### Copilot tool calls

The `tool.started` message includes `tool_call_id`, `tool_name`, and `arguments`. `arguments` carries the JSON from the SDK's tool-start event, or `null` when the SDK does not supply it. Match the subsequent `tool.completed` message by `tool_call_id` to update the call's status and show its result.

### Copilot Fusion compatibility

The provider uses `Microsoft.Copilot.SDK` `2.0.16` with Copilot CLI protocol v4. Copilot CLI `1.0.128` is the pinned runtime version (it reports protocol v4). The native Fusion field for create and resume is `GitHub.Capi.FusionTier`. The official [Copilot CLI model-selection guide](https://docs.github.com/en/copilot/how-tos/copilot-cli/use-copilot-cli/choose-a-model) documents `fusion` with `--fusion-tier standard|high|max`.

CLI `1.0.128` omits `--fusion-tier` from help and validates it in the argument parser. When help omits it, preflight passes an intentionally invalid tier and requires the parser's rejection to list `standard, high, max`. Probes use the same executable and environment as the SDK.

Before any Fusion prompt, the SDK adapter reads the session's model catalog and current configuration. The runtime reports Fusion under canonical model id `auto`. The adapter resolves the actual tier from `fusionTier` or the catalog entry for the committed routing preference (the account's declared default when no preference is committed), and requires an exact match for explicit tiers. A substituted single model, missing tier metadata, failed verification or different tier is a terminal compatibility failure, not a reason to retry or fall back to a fresh session. The provider never rewrites the requested model to `auto` or uses a raw CLI prompt fallback.

`CopilotOptions.FusionTier` is optional (`Standard`, `High`, or `Max`), with lowercase JSON wire values. An omitted tier stays omitted: the runtime chooses its create default or retains native resume state. No tier is guessed or persisted by the provider. `FusionTier = null` is not an explicit reset; `FusionTierIsExplicitlyUnset` remains unsupported and fails before a session operation.

Run the no-prompt native check from this repository with `HAGICODE_REAL_CLI_COPILOT_SESSION_TESTS=1 dotnet test tests/HagiCode.Libs.Providers.Tests/HagiCode.Libs.Providers.Tests.csproj --filter FullyQualifiedName~Real_cli_applies_fusion_without_sending_a_prompt`. It checks preflight and native session configuration for omitted, standard, high and max tiers without sending a model prompt.

## Provider usage

```csharp
using HagiCode.Libs.Providers.Copilot;
using HagiCode.Libs.Providers.Codex;
using HagiCode.Libs.Providers.Codebuddy;
using HagiCode.Libs.Providers.DeepAgents;
using HagiCode.Libs.Providers.Hermes;
using HagiCode.Libs.Providers.Kimi;
using HagiCode.Libs.Providers.Kiro;
using HagiCode.Libs.Providers.Omp;
using HagiCode.Libs.Providers.Pi;

var codebuddyOptions = new CodebuddyOptions
{
    WorkingDirectory = "/path/to/repo",
    SessionId = "codebuddy-session-123",
    ModeId = "plan",
    Model = "glm-4.7"
};

await foreach (var message in codebuddy.ExecuteAsync(codebuddyOptions, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}

var hermesOptions = new HermesOptions
{
    WorkingDirectory = "/path/to/repo",
    SessionId = "hermes-session-123",
    ModeId = "bypassPermissions",
    Model = "hermes/default",
    Arguments = ["acp"]
};

await foreach (var message in hermes.ExecuteAsync(hermesOptions, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}

var copilotOptions = new CopilotOptions
{
    WorkingDirectory = "/path/to/repo",
    Model = "claude-sonnet-4.5",
    SessionId = "copilot-session-123",
    Permissions = new CopilotPermissionOptions
    {
        AllowAllTools = true,
        AllowedPaths = ["/path/to/repo"]
    },
    AdditionalArgs = ["--config-dir", "/path/to/.copilot"]
};

await foreach (var message in copilot.ExecuteAsync(copilotOptions, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}

// Copilot tool-call turns always terminate with either a "result" or "error"
// message so upstream Orleans/session UIs can leave the running state deterministically.

// Reuse a persisted provider-native Copilot conversation on the next call.
var resumedOptions = copilotOptions with { SessionId = "copilot-session-123" };

// Without SessionId, Copilot requests stay anonymous; WorkingDirectory and permission
// flags only shape the compatibility fingerprint and do not preserve prior runtime state on their own.

var codexOptions = new CodexSessionOptions
{
    ThreadOptions = new ThreadOptions
    {
        WorkingDirectory = "/path/to/repo",
        Model = "gpt-5-codex",
        SandboxMode = SandboxMode.WorkspaceWrite,
        ApprovalPolicy = ApprovalMode.Never,
        AdditionalDirectories = ["/path/to/repo"],
        SkipGitRepoCheck = true,
    }
};

await using var codexSession = await codex.CreateSessionAsync(codexOptions);
var codexResult = await codexSession.Thread.RunAsync("Reply with exactly the word 'pong'");
Console.WriteLine(codexResult.FinalResponse);

var deepAgentsOptions = new DeepAgentsOptions
{
    Model = "glm-5.1",
    WorkspaceRoot = "/path/to/repo",
    ModeId = "bypassPermissions",
    AgentName = "coding-assistant",
    AgentDescription = "Repo-aware DeepAgents ACP runner",
    SkillsDirectories = ["/path/to/skills"],
    ExtraArguments = ["--debug"]
};

await foreach (var message in deepAgents.ExecuteAsync(deepAgentsOptions, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}

// ModeId is the authoritative ACP session-mode contract for DeepAgents.
// Compatibility flags such as --auto-approve may still be forwarded, but cross-call
// resume depends on provider-native session/load support.

// Reuse the same Codex thread id to continue a previous conversation by setting
// CodexSessionOptions.ThreadId before calling CreateSessionAsync.

var kimiOptions = new KimiOptions
{
    WorkingDirectory = "/path/to/repo",
    Model = "kimi-k2.5",
    AuthenticationMethod = "token",
    AuthenticationToken = "<token>",
    ExtraArguments = ["--profile", "smoke"]
};

await foreach (var message in kimi.ExecuteAsync(kimiOptions, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}

var kiroOptions = new KiroOptions
{
    WorkingDirectory = "/path/to/repo",
    Model = "kiro-default",
    AuthenticationMethod = "token",
    AuthenticationToken = "<token>",
    ExtraArguments = ["--profile", "smoke"]
};

await foreach (var message in kiro.ExecuteAsync(kiroOptions, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}

var piOptions = new PiOptions
{
    WorkingDirectory = "/path/to/repo",
    Provider = "anthropic",
    Model = "claude-haiku-4-5-20251001",
    DisableAllTools = true,
    NoSession = true,
    EnvironmentVariables = new Dictionary<string, string?>
    {
        ["PI_OFFLINE"] = "1"
    }
};

await foreach (var message in pi.ExecuteAsync(piOptions, "Plan a two-day Chongqing trip in three short bullet points."))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}

```

## Images in a steer

Every `*RunSteering` handle (Claude Code, Codex, Pi, OMP, CodeBuddy, Copilot, OpenCode, Antigravity, Grok) also has a steer overload that takes images, typed as the images of that provider's first prompt:

```csharp
var result = await steering.SteerAsync("steer-1", "compare with this", images, cancellationToken);
```

The text is still required. With an empty list the message written to the CLI is the text-only steer. The overload returns `NotSteerable`, writing nothing, when an image cannot be sent, so an image is not dropped silently.

| Provider | How the images travel |
| --- | --- |
| Claude Code | content blocks in the `user` message |
| Codex | data-URL image items in the `turn/steer` input |
| Pi, OMP | the `images` array of the `steer` command |
| Copilot | blob attachments on the `immediate` message |
| CodeBuddy, Antigravity | inline blocks when the CLI advertises image input, otherwise the path manifest in the text, as for the first prompt |
| OpenCode | inline blocks when the agent advertises image input, retried as text if the model refuses them; otherwise text only, so keep the path manifest in the text |
| Grok | image blocks on the steered prompt; `NotSteerable`, without cancelling the turn, when the agent does not advertise image input |

## Claude Code run steering

`ClaudeCodeOptions.Steering` (default `null`, nothing changes) lets the host send follow-up user messages to an execution that is already running. Create one `ClaudeRunSteering` per run and pass it in the options; `SteerAsync` is only meaningful while `ExecuteAsync` is being iterated:

```csharp
var steering = new ClaudeRunSteering();
steering.OutcomeObserved += (_, args) => RecordOutcome(args.SteerId, args.Outcome);

var options = new ClaudeCodeOptions
{
    Steering = steering,
    SteerDeliveryTimeout = TimeSpan.FromSeconds(30) // default; must be positive
};

// While the stream is being read:
var result = await steering.SteerAsync("steer-1", "switch to lakes"); // Sent or NotSteerable
```

- The steer is written as a `user` message whose `uuid` is the steer id and whose priority is `next`. The CLI injects it at the next tool boundary, or starts a follow-up turn for it when it was written during text-only generation. The CLI echoes the steer, and the echo is swallowed: it is not yielded as conversation and it does not count as the start of the main prompt.
- `Sent` means the line was written. Whether the CLI consumed it is reported later through `OutcomeObserved`, exactly once per accepted steer: `Consumed` when the echo arrives, `NotConsumed` when the run ends first. A run ends first on a timeout, on cancellation, when the CLI exits, or when an error result ends it.
- A `result` does not end the run while an accepted steer is unconsumed. The run waits up to `SteerDeliveryTimeout` for the echo and then ends with the steer reported as `NotConsumed`.
- `SteerAsync` returns `NotSteerable` and writes nothing when the handle is not attached (the CLI is not connected yet, or the run has ended), a steer with the same id is still outstanding, or the write fails.
- Priority `now` is not offered for Claude Code. Pi steering is described in the next section.

## Pi run steering

`PiOptions.Steering` (default `null`, nothing changes) lets the host send follow-up messages to a Pi run that is already executing. Create one `PiRunSteering` per run and pass it in the options. `SteerAsync` is meaningful only while `ExecuteAsync` is being iterated, so drive the stream on its own task:

```csharp
var steering = new PiRunSteering();
steering.OutcomeObserved += (_, args) => RecordOutcome(args.SteerId, args.Outcome);

var options = new PiOptions
{
    UserInputHandler = (request, cancellationToken) => Task.FromResult<PiUserInputResponse?>(null), // selects RPC mode
    Steering = steering,
    SteerDeliveryTimeout = TimeSpan.FromSeconds(30) // default; must be positive
};

var run = Task.Run(async () =>
{
    await foreach (var message in provider.ExecuteAsync(options, "Refactor the parser", cancellationToken))
    {
        Handle(message);
    }
});

var result = await steering.SteerAsync("steer-1", "also update the tests"); // Sent or NotSteerable
```

- Steering needs RPC mode, which a `UserInputHandler` selects. A JSON print run (no handler, or every tool disabled) never attaches the channel: `SteerAsync` returns `NotSteerable` and writes nothing. The Pi command line is the same with or without the channel.
- `Sent` means Pi acknowledged the steer as queued (or handled it). Pi injects queued steers one per turn, after the current turn's tool calls and before its next model call. Each accepted steer gets exactly one outcome through `OutcomeObserved`: `Consumed` when Pi injects it, `NotConsumed` when the run ends first, by cancellation, when Pi exits, or when Pi settles with the steer still pending.
- `SteerDeliveryTimeout` bounds only the wait for Pi's reply to a steer; Pi answered in 3 to 30 ms when recorded. A reply that does not arrive in time makes the steer `NotSteerable`. Consumption is never timed, so a long tool call does not produce `NotConsumed`. The value must be positive for every RPC run; zero or negative is rejected before any process starts.
- `NotSteerable` (nothing was written) covers: no attached run (before the prompt started, after the run ended, or after the enumeration was abandoned), a prompt that Pi handled or rejected, an empty or whitespace message (Pi would run it as an empty turn), a steer after Pi reported `agent_end`, an id that an earlier steer of the same run already used, and a steer Pi refused (for example a missing message). The caller then sends the message as an ordinary follow-up.

## OMP run steering

`OmpOptions.Steering` (default `null`, nothing changes) lets the host send follow-up messages to an OMP run that is already executing, through the same `rpc-ui` process. Create one `OmpRunSteering` per run and pass it in the options. `SteerAsync` is meaningful only while `ExecuteAsync` is being iterated, so drive the stream on its own task:

```csharp
var steering = new OmpRunSteering();
steering.OutcomeObserved += (_, args) => RecordOutcome(args.SteerId, args.Outcome);

var options = new OmpOptions
{
    UserInputHandler = (request, cancellationToken) => Task.FromResult<OmpUserInputResponse?>(null), // selects RPC mode
    Steering = steering,
    SteerDeliveryTimeout = TimeSpan.FromSeconds(30) // default; must be positive
};

var run = Task.Run(async () =>
{
    await foreach (var message in provider.ExecuteAsync(options, "Refactor the parser", cancellationToken))
    {
        Handle(message);
    }
});

var result = await steering.SteerAsync("steer-1", "also update the tests"); // Sent or NotSteerable
```

- Steering needs RPC mode, which a `UserInputHandler` selects. A JSON print run never attaches the channel, and the OMP command line is the same with or without it.
- When a channel is attached, the provider sets OMP's interrupt mode to `wait` before the prompt. The default `immediate` mode backgrounds a running tool call when a steer arrives and replaces its result; `wait` keeps the real result, and the steer is taken into the run after the tool call finishes.
- `Sent` means OMP answered the steer command with success. OMP takes queued steers into the run one per turn, in order. Each accepted steer gets exactly one outcome through `OutcomeObserved`: `Consumed` when OMP's output shows the message entering the run, `NotConsumed` when the run ends first, by cancellation, when OMP exits, or when OMP settles with the steer still pending.
- The accepting window closes at the first `agent_end` of the run. A steer after it is `NotSteerable` and is never written, even while background work could wake the agent again; send it as an ordinary follow-up.
- `NotSteerable` (nothing written) covers: no attached run (before the agent started, after the run ended, or after the enumeration was abandoned), an empty or whitespace message (OMP would accept and drop it), an id that an earlier steer of the same run already used, a steer OMP refused (for example a missing message), a steer whose reply did not arrive within `SteerDeliveryTimeout`, and a build that refused the interrupt mode (the channel is then never attached).
- `SteerDeliveryTimeout` bounds only the wait for OMP's reply. Recorded replies came back in about 1 ms during a run and 11 to 18 ms right after a settle. Consumption is never timed, so a long tool call does not produce `NotConsumed`. The value must be positive for every RPC run that has a channel; zero or negative is rejected before any process starts.
- A steer sent while an `ask` question is open does not answer or cancel it; the steer is taken into the run after the answer's tool result.
- The wire facts come from `omp` 18.10.4 captures in `Fixtures/Omp/steer-*.jsonl`, with the findings in `tests/HagiCode.Libs.Providers.Tests/OmpRpcCapture.cs`. Replay tests over those captures are in `OmpSteeringTests` and `OmpProviderSteeringTests`.

## CodeBuddy run steering

`CodebuddyOptions.Steering` (default `null`, nothing changes) lets the host send a follow-up message to a CodeBuddy run that is already executing, through the same ACP process. Create one `CodebuddyRunSteering` per run and pass it in the options. `SteerAsync` is meaningful only while `ExecuteAsync` is being iterated, so drive the stream on its own task:

```csharp
var steering = new CodebuddyRunSteering();
steering.OutcomeObserved += (_, args) => RecordOutcome(args.SteerId, args.Outcome);

var options = new CodebuddyOptions
{
    Steering = steering,
    SteerDeliveryTimeout = TimeSpan.FromSeconds(30) // default; must be positive when Steering is set
};

var run = Task.Run(async () =>
{
    await foreach (var message in provider.ExecuteAsync(options, "Refactor the parser", cancellationToken))
    {
        Handle(message);
    }
});

var result = await steering.SteerAsync("steer-1", "also update the tests"); // Sent or NotSteerable
```

- The steer is sent as `session/steer` over the existing ACP connection while `session/prompt` is pending, with `clientUserMessageId` set to the steer id. Requests are serialized, so the steer never interleaves with another write.
- `Sent` means CodeBuddy answered `{ steered: true }`. Each accepted steer gets exactly one outcome through `OutcomeObserved`. `Consumed` is reported when CodeBuddy emits a `user_message_chunk` whose `codebuddy.ai/messageId` equals the steer id. Without that frame the outcome is `NotConsumed`. The echo arrives at the injection point: after a tool call completes, or at the next model request during plain text generation.
- The accepting window closes at the run's terminal message. Outcomes are reported after the CLI process is disposed, so a held steer is never run again after the caller has been told `NotConsumed`.
- `NotSteerable` (nothing written) covers: no attached run (before the run started, after it ended, or after the enumeration was abandoned), an empty or whitespace message, an id this run already used, a steer CodeBuddy refused (an idle session answers `{ steered: false, reason: "idle" }`), a steer whose acknowledgement did not arrive within `SteerDeliveryTimeout`, and a CodeBuddy CLI older than the minimum below, where the channel is never attached.
- The minimum verified CLI version is `2.146.0` (the internal constant `CodebuddyProvider.MinimumSteerCliVersion`). Versions 2.140.0 to 2.145.0 acknowledge the steer, and some echo its text, but none echo the steer id, so the channel stays detached on them. The version is read with `codebuddy --version`, once per provider and executable path, because the ACP `initialize` result does not carry it. A version that cannot be read leaves the channel detached.
- Consumption is never timed. `SteerDeliveryTimeout` bounds only the wait for the acknowledgement.
- Known gap: a steer that CodeBuddy holds across a process teardown followed by a session resume has not been verified. Within one process, a steer accepted during a tool call and then cancelled was not run afterwards. The recorded captures use `--no-session-persistence`, so there was no session to resume.
- The wire facts come from CodeBuddy 2.169.0 captures in `Fixtures/Codebuddy/steer-*.jsonl`, with the findings and the gate in `tests/HagiCode.Libs.Providers.Tests/CodebuddySteerCapture.cs`. Replay tests over those captures are in `CodebuddyProviderSteeringTests`, and the rules are covered by `CodebuddySteerTrackerTests` and `CodebuddySteeringTests`.

## Pi interactive questions

Set `PiOptions.UserInputHandler` and the Pi agent can ask the user multiple-choice questions with the bundled `ask_user_question` tool (the input schema of Claude's `AskUserQuestion`). Without a handler Pi runs as before in `--mode json --print`; with one the provider runs `pi --mode rpc` and loads the extension from an embedded resource, so there is nothing to install.

```csharp
var options = new PiOptions
{
    WorkingDirectory = "/path/to/repo",
    Model = "claude-haiku-4-5-20251001",
    QuestionTimeout = TimeSpan.FromMinutes(10), // default 30 minutes, Timeout.InfiniteTimeSpan for no limit
    UserInputHandler = async (request, cancellationToken) =>
    {
        // request.ToolCallId identifies the agent's tool call; each question has Header, MultiSelect and Options.
        var answers = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var question in request.Questions)
        {
            // Labels of the chosen options, or free text. A multi-select answer is sent as "A, B".
            answers[question.Question] = [await AskTheUserAsync(question, cancellationToken)];
        }

        return new PiUserInputResponse(answers); // null declines the question; the agent is told the user declined
    }
};

await foreach (var message in pi.ExecuteAsync(options, "Ask me which database to use, then set it up."))
{
    if (message.Type == PiUserInputRequest.MessageType &&
        PiUserInputRequest.TryFromCliMessage(message, out var question))
    {
        // The question as it arrived in the stream (the handler is already running); show it, or ignore it.
    }
}
```

The handler runs in a background task per question, so the stream keeps flowing while the user thinks. Dialogs of other Pi extensions are answered cancelled and never reach it. Cancelling the call aborts the run and ends the Pi process. See the repository README (Pi provider) for the wire contract, the failure cases and the opt-in real-CLI tests.

## OMP interactive questions

Set `OmpOptions.UserInputHandler` and the OMP agent can ask the user questions with OMP's built-in `ask` tool (header, option descriptions, multi-select and free text). Without a handler OMP runs as before in `--mode json --print`; with one the provider runs `omp --mode rpc-ui` and enables OMP's structured ask dialog with `set_ask_dialog` before it sends the prompt. Nothing is installed or loaded. Verified against omp 18.10.4; a build that rejects `set_ask_dialog` runs the request in JSON print mode without questions and logs a warning.

```csharp
var options = new OmpOptions
{
    WorkingDirectory = "/path/to/repo", // not the home directory: omp switches to a temp dir there
    QuestionTimeout = TimeSpan.FromMinutes(10), // default 30 minutes, Timeout.InfiniteTimeSpan for no limit
    UserInputHandler = async (request, cancellationToken) =>
    {
        // request.RequestId identifies the ask call; each question has Id, Header, MultiSelect and Options.
        var answers = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var question in request.Questions)
        {
            // Offered labels select options (several for a multi-select question); any other text is sent as free text.
            answers[question.Question] = await AskTheUserAsync(question, cancellationToken);
        }

        return new OmpUserInputResponse(answers); // null declines: OMP then ends the run as aborted (a normal end)
    }
};

await foreach (var message in omp.ExecuteAsync(options, "Ask me which database to use, then set it up."))
{
    if (message.Type == OmpUserInputRequest.MessageType &&
        OmpUserInputRequest.TryFromCliMessage(message, out var question))
    {
        // The question as it arrived in the stream (the handler is already running); show it, or ignore it.
    }
}
```

A declined, unanswered or expired question ends the OMP run (`terminal.completed` with `stop_reason: "aborted"`), unlike Claude and Pi, whose agents continue; continue the session with a normal next message (`SessionId`). Dialogs of OMP extensions are answered cancelled and never reach the handler. Cancelling the call sends `abort`, lets OMP close the open question itself and ends the OMP process. See the repository README (OMP provider) for the wire contract, the answer mapping, the failure cases and the opt-in real-CLI tests.

## Copilot interactive questions

Copilot's built-in `ask_user` tool can ask the user a question during a run. Set `CopilotOptions.UserInputHandler` to answer those questions; when it is `null` (the default) the provider is unchanged: the derived `--no-ask-user` flag stays and the agent cannot ask.

```csharp
var options = new CopilotOptions
{
    QuestionTimeout = TimeSpan.FromMinutes(30), // default; Timeout.InfiniteTimeSpan waits without a limit
    UserInputHandler = async (question, cancellationToken) =>
    {
        // question.RequestId, question.Question, question.Choices and question.AllowFreeform describe the question.
        var answer = await AskTheUserAsync(question, cancellationToken);
        return new CopilotUserInputResponse(new Dictionary<string, IReadOnlyList<string>>
        {
            [question.Question] = [answer]
        });
    }
};

await foreach (var message in copilot.ExecuteAsync(options, "Ask me which color, then reply with it."))
{
    if (message.Type == CopilotUserInputRequest.MessageType &&
        CopilotUserInputRequest.TryFromCliMessage(message, out var asked))
    {
        // The question is also yielded here, in stream order, for callers that show it themselves.
    }
}
```

- **Stream messages:** each question is one `question.request` message (`request_id`, `question`, `choices`, `allow_freeform`) in the position it arrived. When Copilot completes a pending question itself, a `question.closed` message (`request_id`) follows. A declined question adds a `diagnostic` message that names the question id and the reason.
- **Limits:** one question per request, string choices without descriptions, no multi-select and exactly one string answer. A question without choices accepts any one non-empty value. An answer is refused (and the question declined) when it is empty, has more than one value, or is not an offered choice while `AllowFreeform` is `false`.
- **Question id:** the `ToolCallId` of the matching `user_input.requested` event, else its `RequestId`, else `copilot-input-{sessionId}-{n}`.
- **Decline:** a `null` response, a refused answer, a timeout, or a throwing handler declines the question (the handler's own exception is not rethrown). The SDK callback then fails for that question, which is how Copilot is told the user gave no answer; the run continues with its own result. The encoding is gate G2 below and is unverified. A session error that Copilot reports after a decline is not yet normalized by the provider and is reported as before.
- **Deadlines:** while a question is pending, the idle timeout and the request timeout do not run. The request deadline counts only the time with no pending question (a stall still ends with `[idle_timeout]`, a long run with `[request_timeout]`). With a handler the SDK wait has no limit of its own, so the request deadline is enforced by the provider.
- **Flags:** with a handler, `--no-ask-user` is never passed. An `AdditionalArgs` entry for it is dropped with a diagnostic. Tool approvals are unchanged and never reach the handler.
- **Stop:** cancelling the caller cancels a pending question and ends the run through the normal cancellation path; nothing is recorded as declined.
- **Options:** `CopilotOptions.ToString()` does not print `GitHubToken`.

**Verification status (recorded on SDK `GitHub.Copilot.SDK` 1.0.0-beta.10 and Copilot CLI 1.0.92; the SDK pin is now 1.0.30-preview.1 and these gates were not re-run after the upgrade):**

- The live probe did not run: no Copilot credentials were exported to the environment (`COPILOT_GITHUB_TOKEN`, `GH_TOKEN` and `GITHUB_TOKEN` are unset), and the user's stored login was not copied into a scratch home. Gates G1, G2, G4 and G5 are **unverified**. Export one of the variables and run the opt-in tests below to settle them.
- G1 (callback and `user_input.requested` order, and whether the question text matches): unverified. The matching queue and the fallback id cover either order.
- G2 (decline encoding): unverified. The callback fails with an internal `CopilotUserInputDeclinedException` (see `CopilotUserInput.cs`); switching to an empty answer changes only that one place.
- G3 (infinite timeout): `SendAndWaitAsync` accepts `Timeout.InfiniteTimeSpan`. Checked from the SDK's IL: the timeout is only passed to `CancellationTokenSource.CancelAfter`, with no range check. Whether the CLI caps a long-waiting callback is unverified, so answers after 60 seconds and after several minutes are unverified.
- G4 (tool name in `ToolExecution*` events): `copilot --help` in CLI 1.0.92 describes `--no-ask-user` as "Disable the ask_user tool", so `ask_user` is the tool name. The event shape is unverified.
- G5 (resume with an unanswered `ask_user`): unverified.

**Opt-in real-CLI tests:** `ExecuteAsync_real_cli_asks_and_answers_one_question_when_opted_in` and `ExecuteAsync_real_cli_declines_one_question_and_completes_when_opted_in` in `tests/HagiCode.Libs.Providers.Tests/CopilotUserInputTests.cs` run only with `HAGICODE_REAL_CLI_TESTS=1` and `HAGICODE_REAL_CLI_COPILOT_USER_INPUT_TESTS=1` and a logged-in or token-authenticated Copilot CLI. They have not been run.


## OpenCode over ACP

`OpenCodeProvider` runs `opencode acp`, the Agent Client Protocol over stdio, and does not start or attach to an HTTP server. Each execution starts one process, which closes when the turn ends. Nothing is shared or left running.

Per execution the provider:

1. sends `initialize`, advertising `clientCapabilities.elicitation.form` (so the agent can ask questions) and no file-system capability;
2. resumes `OpenCodeOptions.SessionId` with `session/resume`, or creates a session with `session/new` when none is given. When OpenCode no longer knows the id, the provider creates a new session, and the lifecycle message reports `resumeMode` `restarted` with the requested id;
3. selects the model, effort (`thought_level`) and mode by their config option categories with `session/set_config_option`. A value the agent rejects, such as `model not found`, fails the run at the `configuration` stage before any prompt is sent;
4. sends `session/prompt` and maps the `session/update` notifications to messages.

Failures carry the stage in `OpenCodeExecutionException.Stage`: `handshake`, `session`, `configuration` or `prompt`.

- **Permission.** `session/request_permission` goes to `OpenCodeOptions.PermissionHandler`. The default answer prefers a one-time allow; a permanent allow is chosen only when the agent offers no one-time option.
- **Steering.** `OpenCodeOptions.Steering` sends `_session/steering` during a running turn. `injected` reports the steer as consumed; `noRunningTurn` reports it as not steerable.
- **Cancellation.** Cancelling the caller's token sends `session/cancel`. The turn ends with stop reason `cancelled` after at most 10 seconds of waiting for OpenCode to answer.
- **Images.** `OpenCodeOptions.Images` are sent as ACP image blocks only when the agent advertises `promptCapabilities.image`. When the agent rejects an image prompt, the prompt is sent once more as text only, which can repeat output if the agent failed partway through the turn.
- **Probe.** `ProbeAsync` runs the handshake and session creation with no prompt, then waits a short bounded time for the model options. Failures are returned with `FailureStage`. `PingAsync` uses the probe.

The wire behaviour is exercised by `HagiCode.Libs.OpenCode.StdioFixture`, a scripted stand-in for `opencode acp` under `tools/`. The fixture replays the shapes in the replace-opencode-server-integration-with-acp-cli design, not recordings from a real CLI; a live check against `opencode acp` is still pending.


## OpenCode interactive questions

OpenCode's `question` tool reaches the provider as an ACP `elicitation/create` form with one field per question, named `q0`, `q1` and so on. A single-choice question is a `string` with its options in `oneOf`; a multi-select question is an `array` with its options in `items.anyOf`. Each option's `const` is the value OpenCode expects back. A run that supplies a handler gets each question as a `question` message; a run without one declines the question at once.

**Handler.** Set `OpenCodeOptions.UserInputHandler` to a `Func<OpenCodeUserInputRequest, CancellationToken, Task<OpenCodeUserInputResponse?>>`. The request carries `RequestId` (the JSON-RPC id of the form request), `SessionId`, `ToolCallId` and `Questions`. Each `OpenCodeUserQuestion` has `Question` (the text, which is also the answer key), `Header`, `MultiSelect` and `Options` (`OpenCodeUserQuestionOption` with `Label` and `Description`). The `Label` of an option is its `const` value. Answer with an `OpenCodeUserInputResponse` whose `Answers` map each question text to the chosen labels or to free text. Return `null` to decline.

**Stream.** `OpenCodeProvider.ExecuteAsync` yields one `question` message (`OpenCodeUserInputRequest.MessageType`) per question, in the order the agent asked, before the assistant and terminal messages. The lifecycle message comes first. Without a handler, no question message is yielded.

**Answer encoding.** A chosen label is sent as its field's value: a single-choice question takes one string, a multi-select question takes a list. Free text that matches no label is sent in the `q<N>_custom` field as a string, with several values joined by `, `. A question with no answer is left out of the reply, so the agent sees it as unanswered.

**Declines.** A declined form, from a handler that returns `null`, throws, or times out, or from a run without a handler, is answered with the ACP `decline` action. The question tool then fails, and the turn ends with stop reason `cancelled`.

**Timeouts.** `OpenCodeOptions.QuestionTimeout` defaults to `OpenCodeOptions.DefaultQuestionTimeout` (30 minutes). `Timeout.InfiniteTimeSpan` waits without a limit. Any other value that is not positive is rejected with an `ArgumentOutOfRangeException` before a process starts.

**Stop.** When the caller cancels, a pending question is declined and `session/cancel` is sent.

**Tests.** `OpenCodeStdioScenarioTests` covers a single choice, a multi-select, a decline and a run without a handler against the stdio fixture.


## OpenCode agent work

An OpenCode run reports the subagents the agent starts as agent work. A subagent is announced by a tool call titled `subagent` (or with `rawInput.subagent_type`) whose `rawOutput.metadata.sessionID` names the child session. Each child is one `subagent` item with the id `opencode:<childSessionId>`.

- **Child updates.** The updates of a child session are tagged with `_meta["opencode/child-session"]`, on the update or on the notification params. They are observed for the agent work and never enter the assistant text of the run.
- **Completion.** After the prompt completes, an untagged `agent_message_chunk` of the prompted session is the late result of the active children. It completes them, and its text becomes their summary. Before the prompt completes, untagged text does not complete a child.
- **Hold-open rule.** When the prompt completes while a child is still active, the turn stays open. It returns once no child is active and the prompted session has been idle for the settle interval, or when the wait timeout passes.

| Option | Default | Effect |
| --- | --- | --- |
| `AgentWorkWaitTimeout` | 10 minutes | Bounds the hold. When it passes, the items still running are reported `stopped`. `Timeout.InfiniteTimeSpan` waits without a limit. Zero or negative values are rejected before a process starts. |
| `AgentWorkSettleInterval` | 2 seconds | How long the prompted session must stay idle, with no child active, before the held turn returns. Zero returns at once; negative or infinite values are rejected. |
| `EmitAgentWorkSnapshots` | `true` | Set to `false` to skip child tracking. The run then returns at the prompted session's own result and emits no snapshot. |

A parent failure or cancellation while children run ends the turn at once and reports the still-active items `stopped`.

**Message type.** When snapshots are on, the provider yields an `agent_work_snapshot` message (`AgentWorkSnapshot.MessageType`) in stream order, before the terminal message. A snapshot is yielded only when the list changes, and a run without child sessions yields none. Consumers that persist or parse the whole stream must skip or handle it.

**Known gap.** A background shell that finishes after the prompted session reported success can also start a follow-up turn. The hold tracks subagents only, so that follow-up is not awaited.

**Verification.** These rules come from the design and are covered by the stdio fixture and the tracker tests. A live check against `opencode acp` is still pending.

## Codex skill roots

Set `CodexSessionOptions.SkillRoots` to absolute directories to load their skills for one run, on top of the skills Codex finds itself. A directory is one skill folder or holds skill folders, and a plugin manifest in it prefixes the names with the plugin name.

- The run uses `codex app-server`, which receives the directories through `skills/extraRoots/set` before the thread starts or resumes. The CLI's configuration is not written, and the directories end with the process.
- The run turns `omit_skill_descriptions` off, so the model sees each skill's description, not only its name.
- When the app-server cannot be used (the CLI is older than the minimum version, or the handshake fails), the run uses `codex exec` and loads none of these skills. A warning says so.

## Codex agent work

A Codex run reports the subagents it starts as agent work. Each subagent is one `subagent` item with the id `codex:<threadId>`, `blocksCompletion` `false`, and no monitor items. The host does not keep a Codex run open for subagents.

The run emits a `CodexAgentWorkSnapshotEvent` (`EventType` `agent_work_snapshot`) in its event stream, at the position where the change was observed. The event carries the complete `AgentWorkSnapshot` and no raw provider JSON. It is emitted only when the list changes, and an empty list is never the first snapshot, so a run without subagents emits none. `RunAsync` and the other consumers ignore it, so their results are unchanged.

Both transports produce snapshots, with different detail:

- **App-server (interactive) transport:** subagents are reported from `subAgentActivity` items, from the subagent's own thread (its turns and token usage, and its completed tool-like items), and from `collabAgentToolCall` items when the Codex version sends them. Child-thread notifications update the snapshot only; they never add transcript text, tool calls or statistics.
- **Exec transport (`codex exec --json`):** subagents are reported only from the agent states carried by `collab_tool_call` items. Exec items carry no `usage`.

Limits: notifications that arrive after the main turn's terminal event are not delivered, so the final snapshot shows the last observed state, and the host marks a subagent still running at the end of the run as `stopped`. Titles come from the spawn prompt when the stream carries one; codex-cli 0.163.0 does not, so the title falls back to the subagent's agent path.

## Vendored Codex SDK notice

The Codex integration vendors source from `ManagedCode.CodexSharpSDK` under `Codex/Vendored/`.
The upstream MIT license is preserved in source control at `Codex/Vendored/LICENSE.ManagedCode.CodexSharpSDK.txt` and is included in the NuGet package under `vendor/codex/`.

## Hermes pool controls

`Hermes` is the only built-in provider that still exposes `PoolSettings`:

```csharp
var hermesPoolOptions = new HermesOptions
{
    SessionId = "demo-session",
    WorkingDirectory = "/path/to/repo",
    PoolSettings = new CliPoolSettings
    {
        Enabled = true,
        IdleTimeout = TimeSpan.FromMinutes(10),
        MaxActiveSessions = 50,
        KeepAnonymousSessions = false
    }
};
```

Practical boundaries:

- `Hermes` pools live ACP sessions.
- `Hermes` includes `ModeId` in its reuse fingerprint and re-applies it after `session/new` or warm reuse.
- Setting `HermesOptions.PoolSettings.Enabled = false` falls back to the one-shot path without changing message semantics.
- Non-Hermes providers now execute as one-shot transports or processes. `SessionId` remains a provider-native continuity hint only where that backend supports it.
- Idle eviction is lazy and deterministic; if a lease faults, the coordinator disposes that entry immediately rather than returning it to the warm set.


## Run-scoped environment (OpenCode)

`OpenCodeOptions.RunEnvironmentVariables` carries environment values for one run only, such as a HagiCode session ID and project facts. They are merged into the `opencode acp` environment in this order, lowest first:

1. `RunEnvironmentVariables` (injected by the caller for this run; a null or blank value is dropped);
2. the resolved runtime environment;
3. `EnvironmentVariables` (the user's configuration).

A user-set value therefore wins over an injected one, and a resolved runtime value wins over an injected one too. The merge helper is `HagiCode.Libs.Core.Environment.RunEnvironment.Merge`. The precedence is covered by `Environment_precedence_is_run_values_then_runtime_then_configured_values`.

Skill paths (`OpenCodeOptions.SkillPaths`) are written into the `skills.paths` entry of `OPENCODE_CONFIG_CONTENT`, merged with any configuration the caller already set.

```csharp
var options = new OpenCodeOptions
{
    ExecutablePath = "/usr/local/bin/opencode",
    WorkingDirectory = "/work/demo",
    RunEnvironmentVariables = new Dictionary<string, string?>
    {
        ["HAGI_SESSION_ID"] = "session-a",
        ["HAGI_PROJECT_NAME"] = "Demo",
    },
    EnvironmentVariables = new Dictionary<string, string?> { ["HAGI_PROJECT_NAME"] = "Configured" },
};
// The launched process sees HAGI_SESSION_ID=session-a and HAGI_PROJECT_NAME=Configured.
```

## Antigravity CLI probe (2026-11-25)

Findings from the installed Antigravity CLI, used to choose the transport for `AntigravityProvider`:

- Executable: `agy`. Observed at `/home/newbe36524/.local/bin/agy` on Linux (a native ELF binary, not an npm package). `agy --version` prints `1.5.17` and exits 0. The install route is not attributed, and Windows and macOS have not been examined.
- ACP support: yes. `agy acp` starts "the Agent Client Protocol (ACP) stdio server", and `--stdio` selects the JSON-RPC stdio transport, which is the default.
- `initialize` (protocol version 1) answers with `agentInfo` `Antigravity ACP Server` `1.5.17`, `loadSession: true`, session capabilities `resume`, `load`, `close`, `list` and `additionalDirectories`, and prompt capabilities `image: true` and `embeddedContext: true`.
- Advertised `authMethods`: `oauth-personal` (Log in with Google), `oauth-business` (Gemini Enterprise), `gemini-api-key` and `agent-platform`.
- Not signed in, `session/new` fails with JSON-RPC error `-32000` "Authentication required". `agy models` fails with "Please sign in to view available models". The CLI has no headless sign-in on the ACP path; `agy acp --login` is the interactive Google sign-in.

**Chosen transport (design D1, first branch):** ACP over stdio. The provider runs `agy acp --stdio` on the shared ACP session layer (`HagiCode.Libs.Core.Acp`), the same way Junie and Kiro do. Only the `acp --stdio` launch arguments are managed, and caller extra arguments follow them.

Behaviour that follows from the probe:

- `ProviderRegistry` accepts `antigravity-cli` as an alias. The only executable candidate is `agy`. `antigravity` is not a candidate, because that name is a likely launcher for the Antigravity IDE, which this probe did not check.
- The provider never starts an interactive sign-in by itself. `authenticate` runs only when `AntigravityOptions.AuthenticationMethod` names a method that `initialize` advertised. A session refused with "Authentication required" raises an error that tells the operator to run `agy acp --login`.
- `PingAsync` checks only `initialize`. It does not prove the account is signed in, because the ACP `initialize` result carries no authentication flag.
- No model option is forwarded. The CLI exposes no model list while signed out, so Hero configuration uses the default model.
- The shared ACP message mapper fixture under `Fixtures/ToolCalls/antigravity/` is synthetic, following the repository's existing ACP fixture convention. It is not recorded from `agy`. Real-CLI verdicts are recorded in `docs/antigravity-feature-matrix.md`.

## Grok Build

`GrokProvider` runs `grok agent stdio` (ACP over stdio) with one process per run. The verdicts behind it are in `docs/grok-feature-matrix.md`; the points a caller needs are:

- Options: `GrokOptions` takes the model, `SessionId` for resume (`session/load`, refused with `NotSupportedException` when the agent does not advertise `loadSession`), `PluginDirectory` (passed as `--plugin-dir` before `stdio`), `ImageAttachments` (inline ACP blocks; refused when `promptCapabilities.image` is not advertised), `Steering` and the two decision channels below.
- `AskUserQuestionHandler` answers `_x.ai/ask_user_question`. Without a handler, or when the handler returns `null` or throws, the question is declined with `cancelled`. The request is never answered with `-32601`.
- `PermissionDecisionHandler` chooses the option for `session/request_permission`. Without a decision, the request is rejected, and a rejection ends the turn as `terminal.cancelled` with the reason `permission_rejected`.
- `GrokRunSteering.SteerAsync` cancels a turn that is streaming text and sends the text as the next prompt. A steer during a tool call is queued by Grok. `OutcomeObserved` reports `Consumed` or `NotConsumed`.
- A user cancel sends `session/cancel` and reports `terminal.cancelled` with the reason `user_cancelled`.
- A JSON-RPC error on `session/prompt` becomes `terminal.failed` with `code`, `message` and `http_status` when the error carries one.
- The run uses the real environment: no `--trust` and no `HOME` or `GROK_HOME` override, so Grok's own skills and MCP servers are visible to it. The tool permission policy is the protection.
- `PingAsync` checks only `initialize`; its result says that account access is not checked.
- Tests: hermetic provider tests in `GrokProviderTests`, stdio tests against `tools/HagiCode.Libs.Grok.StdioFixture` in `GrokStdioScenarioTests`, replays of recorded frames in `GrokRecordedFrameTests` (`Fixtures/Grok/`), and real-CLI tests in `GrokRealCliTests` that need `HAGICODE_REAL_CLI_TESTS=1`. The console is `src/HagiCode.Libs.Grok.Console`.

## Adoption boundaries

- Interactive provider transports still use `CliProcessManager` directly because they need open stdio sessions.
- The new execution facade is intended for provider-facing adapters, diagnostics, and one-shot probes such as version checks.
- Provider callers should continue passing structured option models; the new facade is additive and does not replace provider-specific option records.
- `junie` is the canonical built-in provider name; `ProviderRegistry` also accepts `junie-cli` as an alias and boots ACP through `junie --acp=true`.
- `antigravity` is the canonical built-in provider name; `ProviderRegistry` also accepts `antigravity-cli` as an alias and boots ACP through `agy acp --stdio`. See the Antigravity CLI probe above for the sign-in rules.
- `dsh` is the canonical built-in provider name; `ProviderRegistry` also accepts `dsh-cli` as an alias and boots ACP through `dsh --profile acp`. Caller-supplied `--profile` arguments are rejected. Before any ACP start, the `dsh --help` banner (`DeepSeek Harness`) is checked so an unrelated distributed-shell `dsh` is not driven as an agent.
- `deepagents` is the canonical built-in provider name, and the managed runtime boots ACP through `deepagents --acp`.
- `kimi` is the canonical built-in provider name; `ProviderRegistry` and the dedicated console also accept `kimi-cli` as an alias.
- `kiro-cli` is the canonical built-in provider name across the shared provider registry and the dedicated console.
- `pi` is the canonical built-in provider name; `ProviderRegistry` also accepts `pi-cli` as a compatibility alias and the built-in provider runs Pi through `--mode json --print` one-shot execution, or through `--mode rpc` when `PiOptions.UserInputHandler` is set.
- `omp` is the canonical built-in provider name; `ProviderRegistry` also accepts `omp-cli` as a compatibility alias and the built-in provider runs OMP through `--mode json --print` one-shot execution, or through `--mode rpc-ui` when `OmpOptions.UserInputHandler` is set.
- Resume uses `session/resume` when `initialize` advertises `sessionCapabilities.resume`, which restores the session without replaying history. Otherwise `session/load` is used, and the replayed history is filtered out of the turn output by message shape.
- An unknown session id fails with `failure_kind` `unknown_session`. `EnableYolo` maps to `session/set_config_option` with `tool_approval=yolo` when the session advertises that option; a missing option or a failed call is logged and the turn still runs.
- Kiro discovery is strict: the shared provider only supports `kiro-cli` executables. Generic `kiro` launchers are not accepted for implicit discovery, explicit `ExecutablePath`, or readiness checks.
- `CliInstallRegistry` now treats DeepAgents as local-only validation metadata because the managed runtime expects a `deepagents` executable (or `uvx --from deepagents-cli deepagents --acp`) rather than the legacy `deepagents-acp` npm package.
