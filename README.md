# HagiCode.Libs

[![license](https://img.shields.io/badge/license-MIT-ffd43b)](./LICENSE)
[![.NET](https://img.shields.io/badge/.NET-11.0-512bd4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![NuGet Core](https://img.shields.io/nuget/v/HagiCode.Libs.Core?logo=nuget&label=Libs.Core)](https://www.nuget.org/packages/HagiCode.Libs.Core)
[![NuGet Providers](https://img.shields.io/nuget/v/HagiCode.Libs.Providers?logo=nuget&label=Libs.Providers)](https://www.nuget.org/packages/HagiCode.Libs.Providers)
[![NuGet publish](https://img.shields.io/github/actions/workflow/status/HagiCode-org/Hagicode.Libs/nuget-publish.yml?branch=main&label=NuGet%20publish)](https://github.com/HagiCode-org/Hagicode.Libs/actions/workflows/nuget-publish.yml)

`HagiCode.Libs` is a lightweight .NET 11 library workspace for reusable HagiCode CLI integrations and repository exploration.

## Projects

- `src/HagiCode.Libs.Core` - transport, process management, executable discovery, runtime environment resolution, and the agent-agnostic session telemetry model (`Telemetry/`, see `docs/session-telemetry.md`).
- `src/HagiCode.Libs.Prompts` - file-backed Handlebars prompt catalog loading, override merging, locale fallback, diagnostics, and rendering.
- `src/HagiCode.Libs.Providers` - provider abstractions, the Claude Code/Copilot/Codex/DeepAgents/Dsh/CodeBuddy/Antigravity/Grok Build/Hermes/Junie/Kimi/Kiro/OpenCode/Omp/Pi/QoderCLI providers, and optional DI registration.
- `src/HagiCode.Libs.Skills` - skills-oriented infrastructure. Its first shipped capability is a typed online API client for search, well-known discovery, audit, telemetry, and GitHub metadata/tree requests.
- `src/HagiCode.Libs.Imaging` - in-process AVIF conversion (PNG, JPEG, WebP and GIF first frame to AVIF) with bundled libvips native libraries. No `ffmpeg`, `avifenc` or other tool is used or looked up. Tests: `tests/HagiCode.Libs.Imaging.Tests`. Backend integration guide: `docs/avif-backend-integration-guide.md`.
- `src/HagiCode.Libs.Git` - typed Git client (`IGitClient`) for repository discovery and state inspection. Backend integration guide: `docs/git-backend-integration-guide.md`.
- `src/HagiCode.Libs.ConsoleTesting` - shared harness for the per-provider `src/HagiCode.Libs.<Provider>.Console` runner projects.
- `src/HagiCode.Libs.CiSetup.Console` - installs and verifies the agent CLIs used by the CI discovery lanes.
- `tests/*` - NUnit coverage for each project. Shared test settings, the NUnit and Shouldly packages and the global usings live in `tests/Directory.Build.props`; each test project lists only its own references.

## Getting started

```bash
dotnet build HagiCode.Libs.slnx
dotnet test HagiCode.Libs.slnx
dotnet test HagiCode.Libs.slnx -p:TestProfile=unit  # hermetic: no Integration, External or Slow
dotnet test tests/HagiCode.Libs.Imaging.Tests/HagiCode.Libs.Imaging.Tests.csproj  # AVIF suite; native tests fail on supported platforms when the runtime cannot load
```

Test profiles (`critical`, `unit`, `regression`, `full`), tier markers and switch variables such as `HAGICODE_REAL_CLI_TESTS` are described in `docs/testing-tiers.md`.

## Skills package usage

`HagiCode.Libs.Skills` is intentionally broader than the initial HTTP wrapper so future non-HTTP skills capabilities can ship in the same package without a rename. For now, the `OnlineApi` module is the delivered surface.

Register the package through DI:

```csharp
using HagiCode.Libs.Skills;
using HagiCode.Libs.Skills.OnlineApi;
using HagiCode.Libs.Skills.OnlineApi.Models;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddHagiCodeSkills(options =>
{
    options.DisableTelemetry = true;
    options.GitHubToken = "<token>";
});

await using var provider = services.BuildServiceProvider();
var onlineApiClient = provider.GetRequiredService<IOnlineApiClient>();
```

Search and well-known discovery use typed request/response models:

```csharp
var searchResponse = await onlineApiClient.SearchAsync(new SearchSkillsRequest
{
    Query = "codex",
    Limit = 10,
});

var discoveryResponse = await onlineApiClient.DiscoverWellKnownAsync(new WellKnownDiscoveryRequest
{
    SourceUrl = "https://example.com/docs",
});
```

The endpoint profile is provider-driven, so consumers can replace `IOnlineApiEndpointProvider` or override base URIs without changing the public client contract.

## Provider usage

The DI registration path now exposes all built-in providers:

```csharp
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.ClaudeCode;
using HagiCode.Libs.Providers.Codebuddy;
using HagiCode.Libs.Providers.Copilot;
using HagiCode.Libs.Providers.Codex;
using HagiCode.Libs.Providers.DeepAgents;
using HagiCode.Libs.Providers.Hermes;
using HagiCode.Libs.Providers.Kimi;
using HagiCode.Libs.Providers.Kiro;
using HagiCode.Libs.Providers.OpenCode;
using HagiCode.Libs.Providers.QoderCli;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddHagiCodeLibs();

await using var provider = services.BuildServiceProvider();
var claude = provider.GetRequiredService<ICliProvider<ClaudeCodeOptions>>();
var codebuddy = provider.GetRequiredService<ICliProvider<CodebuddyOptions>>();
var copilot = provider.GetRequiredService<ICliProvider<CopilotOptions>>();
var codex = provider.GetRequiredService<ICodexProvider>();
var deepAgents = provider.GetRequiredService<ICliProvider<DeepAgentsOptions>>();
var hermes = provider.GetRequiredService<ICliProvider<HermesOptions>>();
var kimi = provider.GetRequiredService<ICliProvider<KimiOptions>>();
var kiro = provider.GetRequiredService<ICliProvider<KiroOptions>>();
var opencode = provider.GetRequiredService<ICliProvider<OpenCodeOptions>>();
var qoderCli = provider.GetRequiredService<ICliProvider<QoderCliOptions>>();
```

OpenCode runs over ACP. Each execution starts one `opencode acp` process and closes it when the turn ends; nothing is attached or left running:

```csharp
await foreach (var message in opencode.ExecuteAsync(
                   new OpenCodeOptions
                   {
                       WorkingDirectory = "/path/to/repo",
                       Model = "anthropic/claude-sonnet-4",
                   },
                   "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}
```

`ProviderRegistry` also exposes compatibility aliases so tests and higher-level factories share one naming surface:

- `claude-code` -> `claude`, `claudecode`, `anthropic-claude`
- `codebuddy` -> `codebuddy-cli`
- `hermes` -> `hermes-cli`
- `opencode` -> `open-code`, `opencode-cli`

## Provider quota

`ProviderQuotaService` (registered by `AddHagiCodeLibs`) reads the plan limits and reset times of the accounts that Claude Code, Codex, Copilot, Grok and Antigravity are signed in to, each through the CLI's own channel (`claude /usage`, `codex app-server`, the Copilot SDK, `grok usage --json`, `agy usage --json`). Claude Code's and Codex's limit resets go into `Details` as `resetCredits.*`; Claude's come from a read-only request to Claude's OAuth usage endpoint, because `/usage` does not print them. See [`docs/provider-quota-probes.md`](docs/provider-quota-probes.md).

## CLI install metadata

### CLI install registry

All CLI metadata is centralized in `HagiCode.Libs.Core.Discovery.CliInstallRegistry`. A repository test (`CliInstallRegistryTests`) fails when a package or pinned version in this table differs from the registry.

| Provider | npm Package | Pinned Version | CI-Covered |
|----------|-------------|----------------|------------|
| Claude Code | `@anthropic-ai/claude-code` | 2.1.350 | Yes |
| Copilot | `@github/copilot` | 1.0.128 | Yes |
| Codex | `@openai/codex` | 0.178.0 | Yes |
| OpenCode | `@opencode/cli` | 2.5.1 | No |
| CodeBuddy | (private) | — | No |
| Hermes | (private) | — | No |
| Kimi | (local / explicit validation) | — | No |
| Qwen | `@qwen-code/qwen-code` | 0.36.1 | No |
| Grok | (local / explicit validation, signed-in account) | — | No |
| Pi | `@earendil-works/pi-coding-agent` (local / explicit validation, Node >=22.19.0) | — | No |
| QoderCLI | (private) | — | No |

## OpenCode install metadata

`CliInstallRegistry` now tracks OpenCode as a publicly installable CLI descriptor:

- npm package: `@opencode/cli@2.5.1` (OpenCode 2.x; see "OpenCode ACP runtime")
- executable candidates: `opencode`
- public installability: `true`

The descriptor follows the OpenCode 2 install guidance (`npm install -g @opencode/cli`). The 1.x line stayed on the `opencode-ai` package name and is not supported.

## Qwen Code ACP runtime

`QwenProvider` starts one `qwen --acp` process per execution. The model endpoint and the API key come from the Qwen Code user configuration (`~/.qwen`) or the environment; the provider never reads or writes them.

- Resume uses `session/resume`. An unknown session is replaced by a new one and the lifecycle message says `restarted`.
- `ApprovalMode` is passed as `--approval-mode`. Permission requests get the one-time allow option unless `PermissionHandler` is set.
- Questions (`ask_user_question`) arrive as `elicitation/create` forms and are answered through `UserInputHandler`. They are asked even in `yolo` mode.
- Steering is pulled by the agent (`craft/drainMidTurnQueue`) after a tool call. A message queued when no further tool call follows is reported as `NotConsumed`.
- Images in `QwenOptions.Images` are sent as ACP image blocks. The run fails when the agent does not advertise `promptCapabilities.image`. A model without image input cannot read them.
- `QwenOptions.ReasoningEffort` (`low` to `max`) is set as the session option `reasoning_effort`. Unset keeps the default of the model. The run fails when the model has no reasoning control; Qwen Code takes that from the model configuration.
- `QwenOptions.Model` is also set on the session, because a resumed session keeps its first model. With `QwenOptions.RequireRegisteredModel`, a model that no `modelProviders` entry registers fails the run.
- Not offered: subscription quota.

## OpenCode ACP runtime

`HagiCode.Libs.Providers` runs OpenCode through `opencode acp`, the Agent Client Protocol over stdio. The HTTP server mode, attach mode, server passwords and the HTTP client were removed.

- **Process per execution.** Each `ExecuteAsync` starts one `opencode acp` process, with the process working directory set to `WorkingDirectory`. The process is closed when the turn ends.
- **Session and configuration.** `SessionId` is resumed with `session/resume`; an unknown id starts a new session, reported as `restarted`. Model, effort and mode are set with `session/set_config_option`. A rejected model fails the run before any prompt is sent.
- **Probe.** `ProbeAsync` and `PingAsync` run the handshake and session creation without a prompt. Failures name the stage (`handshake`, `session`, `configuration`).
- **Images.** Image blocks are sent only when the agent advertises image input.
- **Steering and cancellation.** Steering uses the `_session/steering` extension; cancellation sends `session/cancel`.
- **Questions and subagents.** Questions arrive as `elicitation/create` forms; subagents are tracked as agent work. The provider README has the details.

Sign-in is handled by the CLI itself (`opencode auth login`); the provider reports an authentication failure and does not manage credentials.

> Note: the `CliInstallRegistry` descriptor pins `@opencode/cli@2.5.1` (see "OpenCode install metadata" above). The ACP wire in this change was specified against OpenCode 2.4.2; the pin is newer, so the real-CLI check should confirm the wire still holds.

## Claude Code thinking display

`ClaudeCodeOptions.ThinkingDisplay` is forwarded to the CLI as `--thinking-display <mode>`. Supported modes are `summarized`, `omitted`, and `highlights` (case-insensitive, surrounding whitespace ignored); any other value throws `ArgumentException` before a process starts. When unset or empty no flag is sent, so the CLI and model default applies. Current Claude models then stream thinking blocks with empty text, and `summarized` is what makes the text come back. Display only changes visibility; summaries cost the same tokens as omitted thinking.

`--thinking-display` is hidden from `claude --help`. If a CLI exits at launch with an unknown-option error for exactly that flag, before any stream message, the provider starts one replacement process with the same arguments minus the flag, and remembers the executable as unsupported until the host process restarts. Any other failure, and any failure after the first message, is surfaced once with no retry. The `--settings` argument is never inspected or rewritten: `showThinkingSummaries` is ignored by the CLI in `--print` / stream-json mode.

Verified with Claude Code 2.1.292 and 2.1.295: `--thinking-display summarized` returns thinking text and omitting the flag returns empty thinking text. Older builds are covered only by the fake-CLI fallback tests.

## Pi provider

`PiProvider` runs `pi --mode json --print` and normalizes its JSONL stream into the shared `CliMessage` types. A request that sets `PiOptions.UserInputHandler` runs in Pi's RPC mode instead, so the agent can ask the user questions (see **Interactive questions** below).

- **Package and runtime:** the npm package is `@earendil-works/pi-coding-agent`, which requires Node `>=22.19.0`. The `CliInstallRegistry` entry records the package name but stays local-only (`IsPubliclyInstallable = false`, no pinned version).
- **Verified release:** the JSON and RPC integration was verified against Pi 1.7.0, with each reported 1.6.0 to 1.7.0 change and its outcome in [docs/pi-provider-notes.md](docs/pi-provider-notes.md).
- **Thinking levels:** `PiOptions.Thinking` accepts `off`, `minimal`, `low`, `medium`, `high`, `xhigh` and `max` (case-insensitive) and forwards the value as `--thinking`. Any other value throws `ArgumentException` before a process starts, and the message lists the valid values.
- **A provider needs a model:** setting `PiOptions.Provider` without `PiOptions.Model` (empty or whitespace counts as none) is a configuration error for every provider name. No process is started and the stream carries a single `terminal.failed` that names the provider, because Pi 1.x would exit with `--provider requires --model`.
- **Provider and model pass through as given:** no gateway-specific prefix is added, stripped or defaulted. A selector saved for a retired gateway (for example `<gateway>/<id>`) reaches the CLI unchanged and fails with the CLI's own error. Correct it by choosing a provider and model that the CLI already has configured; credentials from another provider setup are not copied.
- **Streaming formats:** Pi 0.84 and later emit `message_update` events that carry only the new fragment; earlier releases (0.78.x) carry a full `message` / `partial` snapshot. The provider recognizes the format per event, with no version probing. Incremental `assistant` and `assistant.thought` messages carry `delta: true` and contain only the new fragment, so a consumer appends them as they are: a whitespace-only fragment, or one equal to earlier text such as `The`, is real content. Messages from the snapshot format carry no `delta` marker and are still reconciled against earlier text. Tool input arrives as `tool.call` when Pi announces the call and as `tool.update` with the complete arguments; partial argument JSON is never forwarded.
- **New or resumed session:** the `session` header's `timestamp` is compared with the time the process was started. A header created by this run gives `session.started` with `resumeMode: "started"`, an older one gives `session.resumed`, and an id different from the requested one gives `restarted`. When the timestamp is missing or unreadable the provider falls back to comparing the returned id with the requested one.
- **Environment variables:** nothing is set by default. To avoid network activity at startup pass `PI_OFFLINE=1`, `PI_SKIP_VERSION_CHECK=1` and `PI_TELEMETRY=0` through `PiOptions.EnvironmentVariables`.
- **Inline images (`PiOptions.Images`):** the default is empty, which changes nothing. A run that carries any image starts `pi --mode rpc` whether or not a `UserInputHandler` is set, with the same model, session, thinking and tool options as the print command, and sends each image in the `images` array of the RPC `prompt` command as `{ type: image, data: <base64>, mimeType }`, in the order given. Image bytes stay in memory and never appear on the command line, in a file or in `ToString()` / JSON output (those show the media type and byte length). Without a handler the bundled question extension is not loaded and the question tool is not added to the allowlist; a dialog a user extension raises is declined. With every tool disabled (`DisableAllTools`) the run still uses RPC and sends the images, without the extension. A rejected `prompt` ends the run with Pi's diagnostic text; the provider does not retry without the images. If Pi refuses to start with the bundled extension because another extension registers `ask_user_question`, a run that carries images continues in RPC mode without the extension, because print mode cannot carry images. Recorded frames from pi 1.4.0 are in `tests/HagiCode.Libs.Providers.Tests/Fixtures/Pi/rpc-image-*.jsonl`.
- **Interactive questions (`PiOptions.UserInputHandler`):** the handler is `null` by default and then nothing changes: the command line, the closed standard input, the completion on process exit and the absence of any extension are exactly what they were. JSON print mode has no UI, so a Pi that can ask must run in RPC mode. When a handler is set (and `DisableAllTools` is off; with every tool disabled the handler is ignored and the print path runs) the provider starts `pi --mode rpc` with the same model, prompt, session, thinking and tool options, adds the bundled `ask_user_question` extension with `-e` (and adds the tool to a non-empty `AllowedTools` allowlist), and sends the prompt as an RPC `prompt` command instead of an argument. Because RPC output has no session header, the session id is read with `get_state` and reported as the same `session.started` / `session.resumed` message the print path produces (RPC cannot tell a session it just created under a requested id from an existing one, so a requested id that Pi reports back is `session.resumed`); the run ends on Pi's `agent_settled` event rather than on process exit, after which standard input is closed and the process is given 5 seconds to exit. Every other Pi event goes through the same `PiJsonEventMapper`, so text, thinking, tool and usage messages are identical on both paths. A prompt that Pi rejects (`prompt` reply with `success: false`) or an exit before `agent_settled` ends the stream with a `terminal.failed` that keeps Pi's error text, exit code and standard error.
  The extension is an embedded resource of `HagiCode.Libs.Providers`, written once to `<temp>/hagicode-libs/pi-extensions/<content hash>/ask-user-question.ts` (temporary file, then move; an intact file is reused, so concurrent runs and upgrades agree) and needs no installation. It registers `ask_user_question` with the input schema of Claude's `AskUserQuestion` (`questions[]` with `question`, `header`, `multiSelect` and `options[]` of `label` / `description`). Pi's own dialogs cannot carry a header, option descriptions or a multi-select flag (`select` takes plain strings, `ctx.ui.custom()` is TUI only), so the whole question travels in one `input` dialog: the title is the wire marker `hagicode:ask_user_question:v1`, a newline and the JSON `{ "toolCallId": "...", "questions": [ ... ] }`; the answer is the JSON `{ "answers": { "<question text>": "<answer>" } }` in the dialog value, where a multi-select answer is one string with the values joined by a comma and a space and free text is passed through unchanged. A dialog with another marker version is not a question. When the dialog is cancelled, or the run is aborted (the extension hands Pi's abort signal to the dialog), the tool tells the agent that the user declined.
  The handler receives a `PiUserInputRequest` (the dialog `RequestId`, the agent's `ToolCallId` and the questions with header, `MultiSelect` and option labels and descriptions) and returns a `PiUserInputResponse` with the chosen labels or free text per question text. It runs in a background task, so the stream keeps flowing while a person thinks. Returning `null`, throwing, or `PiOptions.QuestionTimeout` (default 30 minutes, `Timeout.InfiniteTimeSpan` for no limit; any other non-positive value throws `ArgumentOutOfRangeException` before a process starts) passing answers the dialog as cancelled, the agent is told the user declined and the run goes on to its normal result. Every dialog gets one response. Dialogs of other extensions (`select`, `confirm`, `editor`, an `input` without the marker) are answered cancelled and never reach the handler; fire-and-forget UI requests (`notify`, `setStatus`, `setWidget`, `setTitle`, `set_editor_text`) are ignored. Pi has no tool timeout: an answer after more than 60 seconds worked end to end.
  The question is also yielded to the caller as an `extension_ui_request` stream message, in the position it arrived, and `PiUserInputRequest.TryFromCliMessage` reads it back; the call and result of the question tool are ordinary `tool.call` / `tool.update` / `tool.completed` messages, so a consumer that shows the question another way hides them (`PiUserInputRequest.QuestionToolName`). Callers that persist or parse every message of the stream must recognize the `extension_ui_request` type.
  Cancelling the call dismisses every open dialog, sends Pi an `abort`, closes standard input and, when Pi does not exit within the bound, stops the process; the call ends with `OperationCanceledException` and no Pi process outlives it. Pi refuses to start (exit code 1, no output) when a user extension registers `ask_user_question` as well; the provider recognizes that, logs a warning through its optional `ILogger<PiProvider>` and runs the request in JSON print mode without questions.

## OMP provider

`OmpProvider` runs `omp --mode json --print` and normalizes its JSONL stream into the shared `CliMessage` types. A request that sets `OmpOptions.UserInputHandler` runs in OMP's `rpc-ui` mode instead, so the agent can ask the user questions through OMP's built-in `ask` tool. Verified against omp 18.10.4.

- **Interactive questions (`OmpOptions.UserInputHandler`):** the handler is `null` by default and then nothing changes: the command line, the closed standard input and the completion on process exit are exactly what they were. When a handler is set (and `DisableAllTools` is off; with every tool disabled the handler is ignored and the print path runs) the provider starts `omp --mode rpc-ui` with the same model, system prompts, thinking, `--resume` / `--no-session`, tool and extra options, adds `ask` to a non-empty `AllowedTools` allowlist, and never passes `--no-ui`, `--print`, an extension or a positional prompt. Plain `--mode rpc` has no `ask` tool. Before the prompt it runs a sequential handshake: `{"type":"set_ask_dialog","enabled":true}` (OMP's structured ask dialog is off by default for every process), then `get_state`, whose `data.sessionId` is reported as the same `session.started` / `session.resumed` message the print path produces, and only then the RPC `prompt` command. OMP answers a run with `prompt_result` and ends it with `session_settled`; background work (an async `bash` job) can wake the agent after a `prompt_result` whose `sessionSettled` is false, so the provider keeps streaming until `session_settled`, then closes standard input and gives the process 5 seconds to exit. `prompt_result.status` decides the terminal message: `completed` gives the print path's completion, `error` a `terminal.failed` with `error.message` (and `provider`, `model`, `http_status`, `retryable`), `aborted` is described below. A prompt that OMP rejects, an exit before `session_settled` and output that is not JSON end the stream with a `terminal.failed` that keeps the diagnostic text. Every other event goes through the same `OmpJsonEventMapper`. `rpc-ui` attaches a message snapshot (`message`, `assistantMessageEvent.partial`) to `message_update` events that `--mode json` does not send, serialized after later deltas already reached it, so fed as it is the mapper would repeat text; the provider removes it from text and thinking events (they reach the mapper exactly as on the print path) and keeps only the `partial` of tool-call events, which gives the call its real id and tool name from its first `tool.call` (the print path's delta-only stream starts with a `tool_call` placeholder until `toolcall_end`). `ready`, `available_commands_update` and widget frames are ignored.
  An `ask` request (`extension_ui_request` with `method: "ask"`) becomes an `OmpUserInputRequest`: `RequestId` is the frame id (unique per `ask` call, stable for the run), and every question carries its OMP `Id`, text, `Header`, `MultiSelect` and option labels and descriptions; OMP's `preview`, `recommended` and the frame's `timeout` are not passed on. The handler returns an `OmpUserInputResponse` with the chosen labels or free text per question text, and the provider answers with one `{id, selectedOptions, customInput?}` per question, in request order. OMP rejects more than one option on a single-select question, an unknown label and a label selected twice (the `ask` tool then fails), so a single-select answer selects a label only when the text equals an offered label (case-sensitive), a multi-select answer only when the text splits on `", "` into distinct offered labels (the longest label is tried first, so a label may contain a comma), and anything else is sent as `customInput` with no selected option.
  The handler runs in a background task, so the stream keeps flowing while a person thinks. Returning `null`, leaving a question without an answer, throwing, or `OmpOptions.QuestionTimeout` (default 30 minutes, `Timeout.InfiniteTimeSpan` for no limit; any other non-positive value throws `ArgumentOutOfRangeException` before a process starts) passing answers the request `{"cancelled":true}`. **Unlike Claude and Pi, OMP then ends the run**: the tool reports `Ask tool was cancelled by the user` and `prompt_result.status` is `aborted`, which the provider reports as a normal `terminal.completed` with `stop_reason: "aborted"`, not as a failure; an aborted run the host did not cause (neither a cancelled answer nor a caller cancellation) is a `terminal.failed` saying OMP aborted the run. The `timedOut` marker of OMP's schema is never sent, because OMP answers a timed-out `ask` with the recommended (or first) options and lets the agent continue as if the user had chosen them. OMP has no ask timeout of its own (`ask.timeout` defaults to 0): an answer after more than 60 seconds worked end to end. Dialogs of extensions (`select`, `confirm`, `input`, `editor`) are answered cancelled and never reach the handler (they resolve to `undefined` / `false` and the run goes on); fire-and-forget requests (`notify`, `setStatus`, `setWidget`, `setTitle`, `set_editor_text`, `open_url`) are ignored. Every dialog gets at most one response.
  The question is also yielded to the caller as an `extension_ui_request` stream message, in the position it arrived, and `OmpUserInputRequest.TryFromCliMessage` reads it back; the call and result of the `ask` tool are ordinary `tool.call` / `tool.update` / `tool.completed` messages, so a consumer that shows the question another way hides them (`OmpUserInputRequest.QuestionToolName`). Cancelling the call sends OMP `abort` and nothing for an open question: OMP closes it with its own `{"method":"cancel","targetId":...}` frame (the provider cancels the handler's token and writes nothing), ends the run `aborted` and settles; the provider then closes standard input and stops the process when it does not exit within the bound, and the call ends with `OperationCanceledException`, so no OMP process outlives it. A build that answers `set_ask_dialog` with a failure (one without the command) gets no prompt: the provider logs a warning with the `omp --version` output through its optional `ILogger<OmpProvider>`, stops that process and runs the request in JSON print mode without questions.
- **Inline images (`OmpOptions.Images`):** the default is empty, which changes nothing. A run that carries any image always starts `omp --mode rpc-ui` (with or without a handler). The images go on the RPC `prompt` command as `images: [{"type":"image","data":<base64>,"mimeType":<media type>}]`, in order, and never on the command line or in a file. Without a handler (or with `DisableAllTools`) no `set_ask_dialog` is sent and `ask` is not added to the allowlist; the handshake starts at `get_state`, and an `ask` the agent still raises is answered cancelled (the run ends `aborted`, a normal completion). A run with images whose `set_ask_dialog` is rejected is not moved to JSON print mode, because that would drop the images: the same `rpc-ui` command is started again without a handler and the images are sent. A rejected `prompt` ends the run as a `terminal.failed` with OMP's diagnostic text. `OmpImageAttachment` prints and serializes its media type and byte length only.

## Shared pooling

Built-in providers now participate in a shared pooling architecture:

- ACP providers (`CodeBuddy`, `Hermes`, `Kimi`, `Kiro`, `QoderCLI`) lease warm ACP sessions from the shared `CliProviderPoolCoordinator`.
- `Claude Code` keeps native `SessionId` / `Resume` continuity but always starts a fresh local CLI transport for each invocation and disposes it after the terminal message. A `result` is terminal only once no background subagent is still running and every started turn has produced its `result`; the turn that launches a background subagent ends with its own `result`, and the subagent's output plus the follow-up turn keep streaming afterwards. A subagent can also finish its turn while a background command or monitor it started (a task with a `parent_task_id`) is still running; the CLI resumes that subagent when the task ends, so the run stays open for it, bounded by `ClaudeCodeOptions.SubagentBackgroundWorkTimeout` (default 20 minutes, `Timeout.InfiniteTimeSpan` for no limit). Background work the main agent armed with a declared timeout is awaited too: a `Monitor` (`timeout_ms`) or a `Bash` command run in the background with an explicit `timeout`. The agent ends its turn to wait for their events or exit, and closing the stream would kill them, so the run stays open until the task's own timeout plus `ClaudeCodeOptions.BackgroundWorkGracePeriod` (default 1 minute) has passed, which the CLI enforces by ending the task. Both appear as plain `local_bash` tasks and are recognised by their tool call. A background `Bash` command with no `timeout` is awaited as well, because an agent that starts a build this way and ends its turn to wait for it would otherwise lose the build and its notification when the stream closes; the CLI has no limit for such a command, so the bound is the host's, `ClaudeCodeOptions.UntimedBackgroundCommandTimeout` (default 30 minutes, counted from the command's start, without the grace period; `Timeout.InfiniteTimeSpan` for no limit, `TimeSpan.Zero` to never await it). A command meant to run for good, such as a dev server, therefore keeps the run open until that limit passes or the run is stopped. A subagent or background command that finishes while the main agent is still writing its final answer is reported mid-turn, but the CLI can only hand it to the agent by starting another turn right after the `result` (it attaches notifications to the request after a tool result, and there is none left); the run therefore waits for that follow-up turn to start, bounded by `ClaudeCodeOptions.NotificationTurnTimeout` (default 10 seconds), instead of closing the stream first. A notification that was already handed over (a tool result of the main agent follows it, or the CLI replayed it with `origin.kind` `task-notification`) needs no follow-up turn. That replay is a `user` message holding `<task-notification>` text the CLI wrote for the agent, so it is not passed on to the caller; the `task_notification` system message carries the task's status.
  While a run waits, `ClaudeCodeProvider` also yields synthetic `agent_work_snapshot` messages (`HagiCode.Libs.Core.AgentWork.AgentWorkSnapshot`, read back with `AgentWorkSnapshot.TryFromCliMessage`) that tell the caller what the host is waiting on. Each snapshot is the complete item list: a `subagent` for every `local_agent` task, and a `monitor` for a `Monitor`, a timed background `Bash` command, or any task a subagent owns (nested under its subagent through `parentId`). An item carries its title, a truncated command, its start and `deadlineAt`, the subagent's final summary, and `blocksCompletion`, which is true exactly while the completion tracker keeps the run open for it. A snapshot is placed right after the CLI message that changed it, at most one per message and only on change; it holds no raw CLI JSON and never alters when the run completes. Status events for a task that never started in the run (a resumed session replays stopped notifications of its old tasks) create no item. Callers that persist or parse every message of the stream must recognize the type and skip it.
  `ClaudeCodeOptions.UserInputHandler` lets the agent ask the user questions during a run. It is `null` by default and then nothing changes. When it is set, the provider adds `--permission-prompt-tool stdio` to the CLI arguments, which makes the CLI register `AskUserQuestion` and send its permission prompts to the host as `control_request` messages. An `AskUserQuestion` request (`ClaudeUserInputRequest`: request and tool-use ids, questions with header, options and `multiSelect`, and the original input) is passed to the handler in a background task, so the stream keeps flowing while the question is pending. The handler returns a `ClaudeUserInputResponse` with the chosen option labels or free text for each question text; the provider writes `control_response` `allow` with `updatedInput` equal to the original input plus an `answers` object, and joins the values of a multi-select question with a comma and a space. Returning `null`, a handler that throws, `ClaudeCodeOptions.QuestionTimeout` (default 30 minutes, `Timeout.InfiniteTimeSpan` for no limit) passing, or a caller cancellation answer `deny` with a message, so the CLI reports the call under `permission_denials` and the run still reaches its normal result (a cancellation ends the stream with `OperationCanceledException` as before, after a best-effort deny). While a question is pending the other wait bounds (`PromptStartTimeout`, `SubagentBackgroundWorkTimeout`, the monitor deadline plus `BackgroundWorkGracePeriod`) do not end the run; they apply again once it is resolved. Every other `can_use_tool` request is denied at once with a fixed message and never reaches the handler, which is what the CLI does today for a tool its permission mode does not approve. The CLI echoes the host's own `control_response` on stdout; the provider drops that echo. The request is identified by the tool name because CLI 2.1.159 does not send `requires_user_interaction`, which 2.1.292 does. The interactive request is also yielded to the caller as a `control_request` stream message, in the position it arrived and after the output that preceded it, and `ClaudeUserInputRequest.TryFromCliMessage` reads it back. Like `agent_work_snapshot`, callers that persist or parse every message of the stream must recognize the type and skip or handle it; requests the provider answers itself are not passed on.
- `Codex` runs each request in a fresh local CLI process. Resume continuity depends on an explicit `ThreadId`; there is no Codex-specific runtime pooling.
- `Copilot` does not participate in the shared runtime pool. Each invocation creates a fresh SDK runtime, and continuity depends only on provider-native `SessionId` resume semantics.

Providers that actually participate in pooling expose `PoolSettings` so callers can disable pooling or tune provider-level behavior. `ClaudeCodeOptions` intentionally does not expose provider-level pool controls anymore:

```csharp
var options = new CodebuddyOptions
{
    SessionId = "demo-session",
    WorkingDirectory = "/path/to/repo",
    PoolSettings = new CliPoolSettings
    {
        Enabled = true,
        IdleTimeout = TimeSpan.FromMinutes(15),
        MaxActiveSessions = 50,
        KeepAnonymousSessions = false
    }
};
```

Operational notes:

- Warm reuse only occurs when the logical session key and compatibility fingerprint still match.
- Each pooled entry executes one prompt at a time through an execution lock.
- Idle entries are reaped before capacity failures are reported; if a provider is still full after TTL cleanup, the oldest idle entry is evicted next.
- Faulted transports and broken ACP sessions are removed immediately instead of being returned to the pool.
- `CliAcpSessionPool.GetDiagnosticsSnapshot()` now reports global plus provider-scoped hit/miss/evict/fault counters, along with the latest eviction/fault reason; the pool also emits structured logs and `System.Diagnostics.Metrics` counters for monitoring hooks.
- Default ACP idle TTL baselines remain provider-specific: `codebuddy/deepagents/kimi/kiro/qodercli=10m` and `hermes=24h`. `claude-code`, `codex`, `copilot`, and `opencode` do not register shared local-runtime TTL entries.
- Hosts can enable `CliProcessOwnershipOptions` to persist managed subprocess PID ownership. The ledger, snapshots, termination and Windows containment built on it are described in [Process ownership, snapshots and termination](#process-ownership-snapshots-and-termination).

CodeBuddy execution options cover the ACP-specific runtime settings without forcing raw command lines:

```csharp
var options = new CodebuddyOptions
{
    Model = "glm-4.7",
    WorkingDirectory = "/path/to/repo",
    SessionId = "codebuddy-session-123",
    ModeId = "plan",
    EnvironmentVariables = new Dictionary<string, string?>
    {
        ["CODEBUDDY_TOKEN"] = "<token>"
    }
};

await foreach (var message in codebuddy.ExecuteAsync(options, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}
```

`SessionId` hits a compatible session in the shared ACP pool; `ModeId` is sent again after `session/new` or warm reuse so the permission and execution mode stay aligned with the caller's request.

Copilot execution options cover SDK-managed session startup without exposing raw prompt-mode wiring. Unsupported startup flags are filtered before launch, while compatible flags remain available through `AdditionalArgs`:

```csharp
var options = new CopilotOptions
{
    Model = "claude-sonnet-4.5",
    WorkingDirectory = "/path/to/repo",
    SessionId = "copilot-session-123",
    Permissions = new CopilotPermissionOptions
    {
        AllowAllTools = true,
        AllowedPaths = ["/path/to/repo"]
    },
    AdditionalArgs = ["--config-dir", "/path/to/.copilot"]
};

await foreach (var message in copilot.ExecuteAsync(options, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}
```

Set `SessionId` when you want provider-native Copilot resume semantics. The provider first attempts SDK resume for that id, falls back to creating a new session pinned to the requested id when nothing persisted yet, and emits `session.started` or `session.resumed` messages accordingly. Requests without `SessionId` stay anonymous and still create a fresh SDK runtime on every attempt. Legacy `PoolSettings` values are ignored for compatibility.

Copilot launch environments are isolated per child process: runtime environment values and `CopilotOptions.EnvironmentVariables` override inherited values, and a null override removes the variable from the child. The provider does not rewrite the host process environment or serialize turns with different environments. Session-owned headless processes and SDK-spawned stdio processes both receive these launch environments; an attached `CliUrl` process keeps the environment it was started with.

Copilot image attachments are passed in `CopilotOptions.Images` as `CopilotImageAttachment` values (media type, bytes and an optional file name). The list is empty by default, and an empty list leaves the send unchanged. The images travel as inline `UserMessageAttachmentBlob` entries on the one `SendAndWaitAsync` call of a run, whether the session is fresh, resumed, or created after a failed resume. Session creation and resume configuration never carry images.

- `CopilotProvider` validates every image before any SDK client or process starts. A null entry, empty data, or a media type that does not start with `image/` throws an `InvalidOperationException` that names the position and the media type, never the bytes.
- `CopilotImageAttachment` and `CopilotOptions` print and serialize only the media type, file name, byte length and image count. The base64 string exists only for the SDK call.
- Each `user.message` echo or other raw event is serialized with image blob data replaced by a fixed marker that keeps the length, so the base64 string never reaches a raw event's `Content`.
- `ICopilotModelCapabilityReader.GetImageCapabilityAsync(options, model)` reads a model's image capability from the SDK model list. `CopilotProvider` implements it and `AddHagiCodeLibs()` registers it. It returns `CopilotModelImageCapability` (`SupportsVision`, `MaxPromptImages`, `MaxPromptImageSize`, `SupportedMediaTypes`), where a limit Copilot does not report, or reports as zero or negative, is `null`. It returns `null` (unknown) when no model is given, the model is not listed, its vision entry is missing, or the list cannot be read. The read starts a short-lived client and disposes it on every path; only cancellation of the caller's token is thrown.

Codex execution options cover the common CLI settings without forcing raw command lines:

```csharp
var options = new CodexSessionOptions
{
    ThreadOptions = new ThreadOptions
    {
        Model = "gpt-5-codex",
        SandboxMode = SandboxMode.WorkspaceWrite,
        ApprovalPolicy = ApprovalMode.Never,
        WorkingDirectory = "/path/to/repo",
        AdditionalDirectories = ["/path/to/repo"],
        SkipGitRepoCheck = true,
    }
};

await using var codexSession = await codex.CreateSessionAsync(options);
var result = await codexSession.Thread.RunAsync("Reply with exactly the word 'pong'");
Console.WriteLine(result.FinalResponse);
```

For Codex sessions, pass a stable `CodexSessionOptions.ThreadId` when you want to resume a previous conversation. Requests without `ThreadId` stay anonymous and always start a fresh local CLI process.

Hermes execution options cover the managed `hermes acp` bootstrap path without forcing raw process wiring. `SessionId` is treated as an in-memory conversation key for the current provider instance, rather than a cross-process resume token:

```csharp
var options = new HermesOptions
{
    Model = "hermes/default",
    WorkingDirectory = "/path/to/repo",
    SessionId = "hermes-session-123",
    ModeId = "bypassPermissions",
    Arguments = ["acp"],
    EnvironmentVariables = new Dictionary<string, string?>
    {
        ["HERMES_TOKEN"] = "<token>"
    }
};

await foreach (var message in hermes.ExecuteAsync(options, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}
```

Hermes `SessionId` still means a session reuse key within the current provider instance; `ModeId` takes part in the shared pool fingerprint and is re-applied after an ACP session is created or reused.

Kimi execution options cover ACP bootstrap, optional authentication, and `session/load` resume without forcing consumers to handcraft JSON-RPC calls:

```csharp
var options = new KimiOptions
{
    WorkingDirectory = "/path/to/repo",
    Model = "kimi-k2.5",
    AuthenticationMethod = "token",
    AuthenticationToken = "<token>",
    AuthenticationInfo = new Dictionary<string, string?>
    {
        ["region"] = "cn"
    },
    ExtraArguments = ["--profile", "smoke"]
};

await foreach (var message in kimi.ExecuteAsync(options, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}
```

Kiro execution options cover the shared ACP bootstrap path with optional authentication and custom bootstrap overrides:

```csharp
var options = new KiroOptions
{
    Model = "kiro-default",
    WorkingDirectory = "/path/to/repo",
    AuthenticationMethod = "token",
    AuthenticationToken = "<token>",
    ExtraArguments = ["--profile", "smoke"]
};

await foreach (var message in kiro.ExecuteAsync(options, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}
```

If `initialize` advertises auth methods, the provider performs `authenticate` before creating the session. `PingAsync()` intentionally reports that state as a local-validation requirement instead of assuming credentials are available in public CI.

QoderCLI execution options mirror the ACP stdio providers while keeping the model override optional. `SessionId` is forwarded to the `session/new` or `session/resume` ACP call when present, and `ExtraArguments` are appended after the managed `--acp` bootstrap switch:

```csharp
var options = new QoderCliOptions
{
    WorkingDirectory = "/path/to/repo",
    Model = "qoder-max",
    EnvironmentVariables = new Dictionary<string, string?>
    {
        ["QODERCLI_TOKEN"] = "<token>"
    },
    ExtraArguments = ["--profile", "smoke"]
};

await foreach (var message in qoderCli.ExecuteAsync(options, "Reply with exactly the word 'pong'"))
{
    Console.WriteLine($"{message.Type}: {message.Content}");
}
```

If you omit `Model`, the provider forwards no model override so qodercli can use its own default. This keeps the integration aligned with local qodercli installations whose supported model names may vary by environment. The provider also forces each ACP session into `yolo` mode after `session/new` or `session/load`, so unattended prompts can use tool and file-system callbacks without interactive permission gates.

## Agent memory limits (Linux)

An agent CLI and the commands it starts can be capped at a memory limit, a CPU limit, or both. When a limit is active, `CliProcessManager` and the launchers that build their own start information (Codex exec, the Codex app-server, OpenCode and the Copilot headless CLI, through `CgroupScopeLauncher`) start the CLI inside a systemd user scope. The scope charges the agent and every process it starts. `systemd-run --scope` replaces itself with the CLI, so the tracked process id, the standard streams and the exit code are the CLI's, and `ProcessResult.ResolvedExecutablePath` and `CommandPreview` still name the CLI.

The limits come from `ICliResourceLimitProvider`. `AddHagiCodeLibs()` registers `EnvironmentCliResourceLimitProvider` with `TryAddSingleton`. It reads two independent variables on every launch:

- `AGENT_MEM_MAX`: a positive whole number with an optional `M`, `MB`, `G` or `GB` suffix (case-insensitive, megabytes by default).
- `AGENT_CPU_MAX`: a positive whole number of percent of one core, with an optional `%` suffix. `200%` and `200` both mean two cores. A value above `10000` is clamped to `10000`.

An empty, zero or negative value means no limit for that resource. A malformed value also means no limit for it and logs one warning for that variable. A host that keeps its own setting registers its provider with `Replace`, and then neither variable is read. `new CliProcessManager()` has no provider and never applies a limit. Limits are read for each launch, so a change applies to agents started afterwards.

Every memory value is derived from the memory limit in whole megabytes, rounded down:

| Property | Value |
| --- | --- |
| `MemoryMax` | the memory limit |
| `MemoryHigh` | 85% of the memory limit |
| `MemorySwapMax` | `0` |
| `TasksMax` | `2000` |
| `NODE_OPTIONS` | adds `--max-old-space-size=` 75% of the memory limit; other content is kept, and a caller's own `--max-old-space-size` wins |
| `CPUQuota` | the CPU limit as a percentage of one core (`CPUQuota=200%` is two cores); `CPUWeight` is not used |

For example, these settings:

```bash
AGENT_MEM_MAX=4G
AGENT_CPU_MAX=200%
```

start each agent CLI as:

```text
systemd-run --user --scope --quiet -p MemoryMax=4096M -p MemoryHigh=3481M -p MemorySwapMax=0 -p TasksMax=2000 -p CPUQuota=200% -- <cli> <args>
NODE_OPTIONS=--max-old-space-size=3072
```

With `AGENT_CPU_MAX` alone, the scope carries only `-p CPUQuota=200%`, and `NODE_OPTIONS` is not set. With `AGENT_MEM_MAX` alone, the scope carries only the memory properties.

Requirements: Linux with cgroup v2, `systemd-run` on `PATH`, and a running systemd user manager that the process can reach (`XDG_RUNTIME_DIR` or `DBUS_SESSION_BUS_ADDRESS` must be set). `CgroupScopeCapabilityProbe` checks memory once per process with a trial `systemd-run --user --scope --quiet -p MemoryMax=64M -- true` (5 s timeout) and reports `ok`, `not-linux`, `systemd-run-missing` or `user-scope-unavailable`. It checks CPU with a trial `-p CPUQuota=50%` scope and reads that scope's own `cpu.max`. CPU is reported `ok` only when the quota reads back as limited. A scope whose `cpu.max` reads `max` or cannot be read reports `cpu-controller-unavailable`, which means the `cpu` controller is not delegated to the user manager. The probe never spawns anything on Windows or macOS.

Memory and CPU are decided separately. A limit the host can enforce still applies when the other cannot be enforced, and the agent starts without the unenforceable part. One warning is logged per resource and reason.

Version probes, discovery and CI setup set `ProcessStartContext.ApplyResourceLimits = false` (or `CliExecutionRequest.ApplyResourceLimits = false`) and are never limited.

## Process ownership, snapshots and termination

`CliProcessManager` can tell which agent CLI processes it owns, read their process trees, and end them safely. Every process is identified by a `ProcessIdentity`: its process id and its start time in UTC. A process id alone is not enough, because the operating system reuses ids. Every identity check allows `CliProcessOwnershipOptions.StartTimeTolerance` (default one second) between the recorded and the live start time.

Platform support:

| Platform | Process table and details | Termination | Windows Job containment |
| --- | --- | --- | --- |
| Linux | `/proc`. Verified by the Core unit and integration tests. | `Process.Kill` on the single pid, after an identity check | Not applicable |
| Windows | Toolhelp and `OpenProcess`. Implemented; the Job Object path is covered by control-flow tests that run on Linux with a fake Job factory. Not yet verified on a Windows host. | `TerminateProcess` on the single pid, or `TerminateJobObject` for contained trees | Implemented; see below |
| macOS | `ps` with `LC_ALL=C` and `TZ=UTC`. Parser tests run on recorded `ps` output. Not verified on a macOS host. | `Process.Kill` on the single pid | Not applicable |

Other platforms throw `PlatformNotSupportedException` from the snapshot and termination calls.

### Ownership and the ledger

The ledger is an in-memory record of processes that are alive now. It is separate from the JSON state file, and the state file format is unchanged. The ledger is kept whether or not persistence is enabled; only the state file depends on `CliProcessOwnershipOptions` persistence. Pass one `CliManagedProcessLedger` to several managers to give them a shared view; without one, each manager keeps its own.

- `StartAsync` adds a process to the ledger when `ProcessStartContext.Ownership` is set. The origin is `CliManagedProcessOrigin.Started`.
- `CliProcessOwnershipRegistration.SessionId` names the session that owns the process. It is kept in memory for queries and is not written to the state file.
- The provider adapters pass `options.SessionId` for every agent launch. Version probes and `PingAsync` checks carry no session and are not tracked. Copilot and OpenCode do not use ownership, so their processes are not tracked.
- Disposing the handle, or calling `StopAsync`, removes the entry. `CliProcessHandle` caches `Pid`, `StartedAtUtc` and `Identity` right after the process starts, so they stay readable after the process exits or its `Process` is disposed.
- `GetAliveManagedProcesses(query)` returns only the entries that are still alive with the same start time. It removes the entries that have exited or whose id was reused. Each result is a `CliManagedProcessInfo`, with its `Identity`, `ProviderName`, `SessionId`, `ExecutablePath`, `WorkingDirectory`, `Origin` (`CliManagedProcessOrigin`) and `IsContained`.

```csharp
var alive = manager.GetAliveManagedProcesses(new CliManagedProcessQuery { ProviderName = "claude-code", SessionId = sessionId });
```

### Registering a process the caller started

A host that starts its own process, for example an ACP runtime, can register it so it appears in the ledger and the state file:

```csharp
var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("claude") { UseShellExecute = false })!;
await using var registration = await manager.RegisterExternalProcessAsync(
    process,
    new CliExternalProcessRequest { ProviderName = "claude-code", SessionId = sessionId, WorkingDirectory = workingDirectory });

// Later: find the session's processes and end one of them by identity.
var alive = manager.GetAliveManagedProcesses(new CliManagedProcessQuery { SessionId = sessionId });
var result = await manager.TerminateProcessTreeAsync(alive[0].Identity);
```

Disposing the `CliExternalProcessRegistration` removes the ledger entry and the persisted record. **It does not stop the process.** `RegisterExternalProcessAsync` throws `InvalidOperationException` when the process has already exited or its start time cannot be read.

### Process trees

`CaptureManagedProcessTreesAsync(query, options)` reads the process table once for all matching managed processes and returns one `CliManagedProcessTree` per process, pairing the ledger entry with its `ProcessTreeRootSnapshot`. `ProcessTreeSnapshotter.CaptureAsync` does the same for any identities you supply.

The snapshot types are: `IProcessTreeSnapshotter`, the capture interface; `ProcessTreeSnapshotRequest`, which names the roots and the `ProcessTreeSnapshotOptions`; `ProcessTreeSnapshot`, which holds one `ProcessTreeRootSnapshot` per requested root in request order; `ProcessTreeRootStatus` (`Found`, `NotFound` or `IdentityMismatch`) on each root; and `ProcessSnapshotEntry`, one per listed process, which carries `ProcessMembership` (`Root` or `Descendant`) and `ProcessAccessibility`.

- Entries are listed parent before child, with a `Depth` of 0 for the root. Members are listed at depth 1 and beyond.
- A root reports `ProcessTreeRootStatus.Found`, `NotFound` (no such process) or `IdentityMismatch` (the id now belongs to a different process). Only `Found` lists entries.
- `ProcessSnapshotEntry.Accessibility` is `Accessible`, `Partial` (for example, the command line could not be read) or `Denied`. A `Denied` entry has no `StartedAtUtc`, so it cannot be turned into a termination request.
- `ProcessTreeSnapshotOptions.MaxProcessesPerRoot` (default 512) bounds the walk and sets `Truncated`. `Timeout` throws `TimeoutException`.
- `IncludeCommandLine` defaults to `true`. Command lines can contain secrets, so set it to `false` to skip the read entirely. The snapshot never redacts them.
- Each entry's `Accessibility` (`ProcessAccessibility`) says how much was read: `Accessible` (every field), `Partial` (the process was listed, but some details such as the command line were withheld), or `Denied` (the operating system refused the detail read, so its start time and identity are unknown and it is not used for termination).
- A child that started more than `StartTimeTolerance` before its parent is not followed. Its parent link is treated as stale, because the parent's id was reused.
- `ProcessCpuUsage.CalculatePercentOfOneProcessor` and `CalculatePercentOfHost` derive a percentage from two snapshots of the same process. They return `null` when either sample is missing, the CPU time is unavailable, the process was replaced, or the clock did not advance. `CalculatePercentOfHost` divides the same delta by the logical processor count you pass.

```csharp
var trees = await manager.CaptureManagedProcessTreesAsync(new CliManagedProcessQuery { SessionId = sessionId });
foreach (var tree in trees)
{
    foreach (var entry in tree.Tree.Processes)
    {
        Console.WriteLine($"{new string(' ', entry.Depth * 2)}{entry.Pid} {entry.Name}");
    }
}
```

### Termination

`TerminateProcessAsync(identity, options)` ends one process. `TerminateProcessTreeAsync(identity, options)` ends a process and its descendants. `CliProcessTerminator` provides the same two calls without a manager.

Every call first checks the root's identity, so a reused id ends nothing. The tree walk then re-checks each descendant's identity immediately before its kill, and it kills leaves first, so a parent cannot respawn a child that has already been killed. `CliProcessTerminationOptions.ExitWaitTimeout` (default five seconds) bounds how long each killed process gets to exit.

The identity check and the kill are separate system calls. The check runs immediately before each kill, which keeps the window small, but an id that is reused in the moment between the two cannot be ruled out. A `Terminated` result is therefore best effort for a process id that might be reused, not a guarantee.

Results are typed. `CliProcessTerminationResult.Outcome` is one of:

| Outcome | Meaning |
| --- | --- |
| `Terminated` | The process (or every process in the tree) is gone. Descendants that were already gone or whose id was reused count as ended. |
| `AlreadyExited` | No process with this identity was running when the call started. Nothing was killed. |
| `AccessDenied` | The operating system refused the kill, or the start time could not be read, so the identity cannot be verified. Nothing was killed. |
| `IdentityMismatch` | A different process now has this id. Nothing was killed. |
| `PartiallyTerminated` | The root ended, but at least one descendant could not be ended (`AccessDenied` or `Failed`). |
| `Failed` | The process did not exit within `ExitWaitTimeout`, or the kill failed for another reason. |

`CliProcessTerminationResult.Method` (a `CliProcessTerminationMethod`) is `Single` (one process), `TreeWalk` (the tree was walked and each process was killed), or `Containment` (a Windows Job ended the members, see below). `Items` lists one `CliProcessTerminationItem` per process attempted or checked, with the identity it was checked against.

`TerminateProcessAsync` and `TerminateProcessTreeAsync` never throw for an expected case. Only `OperationCanceledException` escapes, and only when the token is already cancelled before work starts.

`RecoverOwnedProcessesAsync` uses `TerminateProcessTreeAsync` for each persisted record, logs the outcome, and removes the record in every case. A record whose identity no longer matches is skipped.

### Windows Job containment

On Windows, a launch with `ProcessStartContext.Ownership` set, and an external registration, is placed in a Job Object so that the Job can end the whole tree:

- The Job is created before the process starts, and the process is assigned right after `Start()`. Any child that was spawned in that short window is swept into the Job.
- The Job is created with `KILL_ON_JOB_CLOSE`. **This is a behavior change for an agent CLI that deliberately leaves a background daemon after its command finishes.** Stopping the handle, or disposing it, now ends that daemon as well. Set `CliProcessOwnershipOptions.WindowsJobContainment` to `false` to restore the previous behavior. The switch defaults to `true`.
- Any failure to create, configure or assign the Job logs a warning with the Win32 error code. The process is then not contained (`IsContained` is `false`), and the existing `Kill(entireProcessTree: true)` path stays in force. The launch does not fail.
- Disposing an external registration only removes the Job's kill-on-close limit and releases the handle. It does not end the members, because the process must keep running after its registration is disposed.
- Contained processes do not depend on recovery after a host crash. If the host dies, Windows closes the Job handle and ends the members. A new host's `RecoverOwnedProcessesAsync` finds nothing for them.
- `TerminateProcessTreeAsync` on a contained process ends the Job's members even after the root has exited, so an orphaned descendant is still ended. A root whose identity check fails for any other reason (a reused pid, for example) ends nothing.

Verified on an unpackaged Windows 11 host (build 26200, .NET 10.0.404, 2026-11-22). The `WindowsOnly` live tests pass: a Job is created, assigned and terminated; a descendant that outlives its exited parent is gone after stop; an orphan is ended by `TerminateProcessTreeAsync` through the Job; and `WindowsProcessPlatform` reads every field of a live child. In a measurement where a launcher started eight children as its first action, all eight were inside the Job and none escaped. The window between `Start()` and assignment was not timed separately. In the same environment, a grandchild started through `Start-Process` (which uses ShellExecute) was not inherited into the Job, while one started with `Process.Start` and `UseShellExecute = false` was, so containment does not reach processes created through ShellExecute. The cause of that difference was inferred, not isolated. The full Core test project fails the same 88 tests on the host with and without this change; they need `/bin/sh` or Unix file modes. The fallback and access-denied paths are covered on Windows only through fake-platform tests. A packaged (MSIX) run and a real Medium-IL access-denied check have not been performed.

## Guides

- AVIF conversion: [`docs/avif-backend-integration-guide.md`](docs/avif-backend-integration-guide.md)
- Git backend: [`docs/git-backend-integration-guide.md`](docs/git-backend-integration-guide.md)
- Skills online API: [`docs/skills-online-api-reference.md`](docs/skills-online-api-reference.md)
- CLI discovery: [`docs/agent-cli-discovery-guide.md`](docs/agent-cli-discovery-guide.md)
- Grok Build feature matrix: [`docs/grok-feature-matrix.md`](docs/grok-feature-matrix.md)
- Provider quota probes: [`docs/provider-quota-probes.md`](docs/provider-quota-probes.md)

## Design goals

- Zero heavy framework dependencies in the reusable libraries.
- Cross-platform CLI process management for Windows, macOS, and Linux.
- Stream-oriented provider integrations that can power higher-level HagiCode tools.
- Simple provider registration for DI and non-DI consumers.

## License

MIT. See [LICENSE](./LICENSE).