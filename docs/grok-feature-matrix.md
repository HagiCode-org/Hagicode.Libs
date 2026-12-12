# Grok CLI feature matrix

Records, for every `AgentCliFeatureCatalog` feature, what the Grok CLI (`grok`, Grok Build) actually does, with the evidence behind each verdict. The backend preset may declare a feature only when its row here is **supported** or **partial** with a passing proving test (same rule as `antigravity-feature-matrix.md`, design D1a). A feature that is **not supported**, or still **pending**, stays undeclared.

- CLI version verified against: `grok 2.0.15 (f5c6f2a85b5a, public 1.0.106) [unified]`, Linux, `~/.local/bin/grok` (a symlink to `~/.grok/downloads/agent-host-2.0.15-linux-x86_64`). The build hash is the same as `1.0.106 [stable]`, which the 2026-12-11 probes used; the 2.0 line moves the CLI onto a background "agent-host" service (the daemon route). Differences found on 2.0.15 are under "Grok 2.0.15 delta".
- Transport: ACP over stdio, `grok agent stdio` (JSON-RPC, newline-delimited, `protocolVersion: 1`).
- Date of the real-CLI probes: 2026-12-11 (1.0.106) and 2026-12-12 (2.0.15). The 403 described under "Account prerequisite" was seen on 2026-12-08 and again on 2026-12-12 before the account was switched to Privacy Mode.
- Models seen: on 1.0.106 `grok-4.5` (default of a plain session), `grok-4.7`, `grok-4.6`, with the Magpie route also the `magpie/*` models. On 2.0.15 `grok-4.7` (default), `grok-4.6`, `composer-2.5`, `grok-4.5`.

## Status of this document

The verdicts come from raw ACP probes on the real CLI (2026-12-11), and `GrokProvider` in `HagiCode.Libs.Providers` now implements them. The "Proving test" column names a test that passes in this repository. Real-CLI tests run with `HAGICODE_REAL_CLI_TESTS=1`; hermetic stdio tests run the provider against `tools/HagiCode.Libs.Grok.StdioFixture` and need no account. A row may be declared in the preset only when its proving test exists and passes. Rows that belong to hagicode-core (Magpie routing, the preset task family, the skill preparation in core) stay **pending** here until the core tests land.

Last full run on 2026-12-11 (1.0.106): `GrokRealCliTests` 5/5 (`HAGICODE_REAL_CLI_TESTS=1`), `GrokStdioScenarioTests` and `GrokRecordedFrameTests` all pass, and the Grok console full suite passed 6/6 in three consecutive runs.

Run on 2026-12-12 (2.0.15): `GrokRealCliTests` **5/5** after `Real_grok_loads_a_skill_from_a_plugin_directory` was replaced by `Real_grok_loads_a_skill_from_a_registered_plugin` (see `built_in_skills`; the old test failed on 2.0.15). The hermetic Grok tests (`GrokStdioScenarioTests`, `GrokRecordedFrameTests`, `GrokProviderTests`, `GrokPluginPathRegistryTests`) pass. Local 0 end-to-end results are at the end of this document.

## Verdicts

| Catalog key | Verdict | Evidence (probe, 2026-12-11) | Proving test |
| --- | --- | --- | --- |
| `chat` | **supported** | Prompt "reply PONG" returned `PONG`, `stopReason: end_turn`. Text streams as `session/update` with `sessionUpdate: agent_message_chunk`. | `GrokRealCliTests.Real_grok_completes_a_plain_prompt` (real); `GrokStdioScenarioTests.Plain_prompt_streams_session_started_with_the_model_catalog_then_completes` (hermetic, stdio); `GrokRecordedFrameTests.Recorded_plain_turn_maps_to_assistant_text_and_terminal_completed` (recorded frames) |
| `image` | **supported** | A 64x64 red PNG sent as an inline ACP block `{"type":"image","mimeType":"image/png","data":"<base64>"}`; the answer was `Red`. Grok writes the image into its own session folder under `~/.grok/sessions/` and reads it back with its `read_file` tool, which returns an image block. `promptCapabilities.image` is `true`. The provider refuses images when the agent does not advertise the capability. | `GrokStdioScenarioTests.Image_is_sent_as_an_inline_block_when_the_agent_advertises_image_prompts` (hermetic, stdio); `GrokProviderTests.Images_fail_loudly_when_the_agent_does_not_advertise_image_prompts` (hermetic). Real evidence: the console `Image` scenario passed on 2026-12-11 |
| `resume` | **supported** | Turn 1 stored a code word. The process was stopped, a new `grok agent stdio` started, `initialize` then `session/load {sessionId, cwd, mcpServers: []}` sent, and the next prompt recalled the word. `agentCapabilities.loadSession` is `true`; `sessionCapabilities` lists `list`, `resume` and `close`. The provider refuses a resume when `loadSession` is not advertised, without sending `session/load`. | `GrokRealCliTests.Real_grok_resumes_a_session_with_session_load_and_recalls_the_first_turn` (real); `GrokStdioScenarioTests.Resume_uses_session_load_and_reports_session_resumed_with_the_same_id` and `GrokStdioScenarioTests.Resume_is_refused_without_a_run_when_the_agent_does_not_advertise_load_session` (hermetic) |
| `ask_user_question` | **supported, needs a dedicated handler** | Grok sends a blocking agent-to-client **request** `_x.ai/ask_user_question` (not a `session/request_permission`, not plain text). Answered with the response shape below, the model continued with the chosen option. See "ask_user_question". | `GrokRealCliTests.Real_grok_asks_a_question_and_uses_the_chosen_label` (real); `GrokProviderTests.Ask_question_*` (hermetic) |
| `steer` | **supported, interrupts at once** | The provider sends `session/cancel`, then a second `session/prompt`. Grok 2.0.15 queues a prompt sent mid-turn instead of interrupting it, so the cancel is what makes the steer take effect at once. The first prompt returns `cancelled`; the provider reports the last prompt's result and an outcome per steer. See "steer and cancel". | `GrokRealCliTests.Real_grok_takes_a_steer_during_streamed_text_and_reports_it_consumed` (real); `GrokProviderTests.Steer_*` (hermetic) |
| `built_in_skills` | **supported on 2.0.15 through a registered plugin** (`--plugin-dir` no longer works) | On 1.0.106, `grok agent --plugin-dir <dir> stdio` loaded the skills of `<dir>`. On 2.0.15 only hooks load from `--plugin-dir`, but a plugin directory listed in `[plugins].paths` of `$GROK_HOME/config.toml` loads its skills in a new ACP session, with no `enabled` entry and no trust prompt. The provider writes that entry (`GrokOptions.ManagedPlugins`); see "Built-in skills". | `GrokRealCliTests.Real_grok_loads_a_skill_from_a_registered_plugin` (real, throwaway `GROK_HOME`); `GrokPluginPathRegistryTests.*` (hermetic: text edit of `config.toml`) |
| `magpie` | **supported** | Gateway check and real turns through Magpie, see "Magpie". | `MagpieAgentStatusTests`, `MagpieModelSelectorTests` (hagicode-core: Grok Build row and gateway config path; gateway model id to `magpie/` form) |
| `task_agent_family` | **supported once `built_in_skills` is declared** | Needs `grok` in `PresetTaskAgentFamilies` (hagicode-core). No CLI turn involved. | `HeroAgentCliSupportedFeaturesIntegrationTests` (hagicode-core: asserts the exact Grok feature set, including `task_agent_family`) |

## Grok 2.0.15 delta (probed 2026-12-12, no model call unless stated)

Same build hash as 1.0.106. `initialize` and `session/new` still return what the provider reads: `loadSession`, `promptCapabilities.image`, `mcpCapabilities`, `sessionCapabilities {list, resume, close}`. Changes seen that the provider does not use:

- `agentCapabilities._meta`: `x.ai/session/turns/list`, `x.ai/capabilities.toolOverrides`, and a structured `x.ai/hooks` (`blockingEvents`, `decisions`, `stopSignals`).
- `_meta` of the result: `agentVersion`, `cancelRewind`, `sessionRecap`, `voiceMode`, `commandMoves`, `x.ai/pluginDirs` (always `false` here), `x.ai/mcp/sdk`, `grokShell`, and `availableCommands` (`compact`, `always-approve`, `memory`, `flush`, `dream`, `context`, `session-info`, `feedback`; about 132 once skills are counted).
- `authMethods` has a second entry `grok.com` named "Cursor"; `cached_token` is still the default. `session/new` now also returns `modes` and `configOptions`.
- New model `composer-2.5` (Cursor's); `grok-4.7` is the default model.
- New notifications to pass through: `_x.ai/announcements/update`, `_x.ai/mcp/tools_changed`, `_x.ai/settings/update`.
- The 2.0 user guide (`~/.grok/docs/user-guide/15-agent-mode.md`) documents `session/new` `_meta` options `rules`, `systemPromptOverride`, `agentProfile`, `yoloMode`, `autoMode`, plus `pluginDirs`. The provider uses none of them.

## Account prerequisite

Grok Build needs a signed-in grok.com account (`~/.grok/auth.json`, auth method `cached_token`) or `XAI_API_KEY` (console.x.ai, pay per use). The CLI itself cannot tell you ahead of time whether the account may use Grok Build.

- On 2026-12-08 every model turn failed with `session/prompt` error `-32603`, `data.http_status: 403`, message `Grok Build is not supported in Legacy (no storage). Switch to Privacy Mode to use Grok Build. [WKE=privacy-mode:legacy]`. `initialize` and `session/new` still succeeded, so a health check that stops there looks healthy.
- Changing the account's "Coding data, retention, and training" setting (`/privacy` in the TUI) to Opt out did **not** clear it. The turns worked after the user signed in again. The exact cause was not isolated: it may be the account setting taking effect on the next sign-in, or the plan. Do not document either as the cure.
- The same failure also arrives as `_x.ai/session_notification` with `sessionUpdate: retry_state`, `type: failed`, `error_type: api`.

## Protocol facts the provider needs

- **`initialize`** (no auth call needed with a cached token) returns `agentCapabilities`: `loadSession: true`, `promptCapabilities {image: true, audio: false, embeddedContext: true}`, `mcpCapabilities {http: true, sse: true}`, `sessionCapabilities {list, resume, close}`; `_meta` carries `x.ai/hooks`, `x.ai/fs_notify` and `modelState`. Its `modelState` lists fewer models than `session/new` does, so read the model list from `session/new`. (On 2.0.15 both lists are the same four models.)
- **`session/new {cwd, mcpServers: []}`** returns `sessionId` and `models {currentModelId, availableModels[]}`. Each model has `_meta` with `totalContextTokens`, `supportsReasoningEffort` and `reasoningEfforts` (`low`, `medium`, `high`, `xhigh`). A session on this machine listed 156 models on 1.0.106 (the Magpie routes included). On 2.0.15 the model `_meta` carries only `agentType` and `totalContextTokens` (no `supportsReasoningEffort` or `reasoningEfforts`); the provider does not read those fields.
- **Turn end:** the `session/prompt` result carries `stopReason` (`end_turn`, `cancelled` seen) and `_meta` with `modelId`, `inputTokens`, `outputTokens`, `cachedReadTokens`, `reasoningTokens`, `totalTokens` and a `usage` object with `costUsdTicks` and `modelUsage`.
- **Failure of a model call is not a `stopReason`.** It is a JSON-RPC error on the `session/prompt` request: code `-32603`, `error.data.message`, `error.data.http_status`. The provider must turn it into `terminal.failed` with that message; an unreadable stream end is not enough.
- **`session/request_permission`** is used for tool calls (for example `execute`). Answering with a reject option **ends the whole turn** with `stopReason: cancelled`. The Grok provider sends the caller's choice and rejects when there is none, so it never answers `allow_always` on its own (closes gap G1 for Grok; the other ACP providers are unchanged).
- **Notifications to ignore or map.** Grok sends many extension notifications with the `_x.ai/` prefix: `_x.ai/session/setup`, `_x.ai/sessions/changed`, `_x.ai/queue/changed`, `_x.ai/session_notification` (hook runs, `session_summary_generated`, `retry_state`, `turn_completed`), `_x.ai/mcp/init_progress`, `_x.ai/mcp_initialized`, `_x.ai/mcp/server_status`, `_x.ai/session/prompt_complete`. The standard `session/update` kinds seen: `agent_message_chunk`, `agent_thought_chunk`, `tool_call`, `tool_call_update`, `available_commands_update`, `session_info_update`. A mapper must pass unknown `_x.ai/*` methods through without failing the stream.
- **Agent requests other than permission and ask.** None other was seen in these probes. Answering an unknown request with `-32601` is what the existing client does, and it is what made Grok tell the model "ask_user_question is not supported" before the handler existed.

## ask_user_question

The request, sent by Grok while the turn is open:

```json
{"jsonrpc":"2.0","id":0,"method":"_x.ai/ask_user_question",
 "params":{"sessionId":"...","toolCallId":"...","mode":"default",
           "questions":[{"question":"What is your favourite colour?",
                         "options":[{"label":"Red","description":"..."},{"label":"Blue","description":"..."}],
                         "multiSelect":null}]}}
```

It comes together with a `tool_call` update named `ask_user_question` (`_meta["x.ai/tool"].kind: "ask_user"`). The turn stays open until the client answers.

The response shapes, found by feeding Grok wrong ones and reading its deserialisation errors:

| Response `result` | Grok's reaction |
| --- | --- |
| `{"outcome":"accepted","answers":{"<question text>":"<option label>"}}` | Accepted; the model used the answer (`GOT Blue`). `answers` is a **map keyed by the question text**; a list is rejected (`invalid type: sequence, expected a map`). |
| `{"outcome":"cancelled"}` | Accepted; the model reported that the user declined. |
| `{"outcome":"accepted"}` | Rejected: `missing field answers`. |
| `{}` or a body without `outcome` | Rejected: `missing field outcome`. |
| `outcome` other than `accepted`, `chat_about_this`, `skip_interview`, `cancelled` | Rejected: `unknown variant`. |

Probed on 2026-12-11 (grok 1.0.106, task 1.2), one process per variant, `multiSelect: true` sent by Grok:

| Response `result` | Grok's reaction |
| --- | --- |
| `{"outcome":"accepted","answers":{"<question>":["Red","Blue"]}}` | Accepted; the model reported "You answered Red and Blue". An array of labels is the multi-select shape. |
| `{"outcome":"accepted","answers":{"<question>":"Red, Blue"}}` | Accepted; the same answer was reported. A comma-joined string is also read. |
| `{"outcome":"chat_about_this"}` | Accepted, no error. The model did not get an answer and asked the user to clarify in text, so the question stayed open. HagiCode never offers this outcome. |
| `{"outcome":"skip_interview"}` | Accepted, no error. The model treated it as "no option selected". It behaves like `cancelled` for HagiCode. |

Decision for the provider: multi-select answers are sent as an array of labels; `chat_about_this` is not offered; `skip_interview` is not offered and `cancelled` is used instead. Grok has a timeout for the question (`[toolset.ask_user_question] timeout_secs`, `GROK_ASK_USER_QUESTION_TIMEOUT_SECS`, switch `timeout_enabled`); with the default, an unanswered question times out on its own. When a rejected response happens, the model retries once and then asks in plain text, so a wrong shape looks like a text question, not like an error.

## steer and cancel

- **Cancel:** the notification `session/cancel {sessionId}` ends the running prompt; the pending `session/prompt` returns `stopReason: cancelled`. This closes gap G2 of the Antigravity matrix for Grok, as long as the provider sends it.
- **Grok 2.0.15 (probed 2026-12-12): a second prompt is queued, not interrupting.** A second `session/prompt` during streamed text no longer cancels the first. The first turn finishes (`end_turn`) and the second runs afterwards (`_x.ai/queue/changed` lists it). `GROK_FOLLOW_UP_BEHAVIOR=steer` changes nothing over ACP, and `_x.ai/queue/interject` does not exist. `cancelRewind` is a server-side flag with no client method. `_x.ai/rewind/execute` returned `success: false` and did not remove a cancelled turn from the context. `_x.ai/session/turns/list` takes `sessionId`, `cursor` (a string the session issued) and `limit`; no way to obtain the first cursor was found. None of these helps steer.
- **Provider behaviour since 2.0.15:** `GrokPromptRun.TrySteer` writes `session/cancel` and only then the steered `session/prompt`, so the steer takes effect at once. If the cancel cannot be written, the steered prompt is still sent and runs after the turn. A cancel during a tool call also aborts that turn. The real-CLI test counts to 1500 and asserts the steer cut it short (it fails without the cancel).
- **Steer:** there is no separate steer method. A second `session/prompt` while the first runs behaves as cancel-and-send: the first returns `cancelled` and the second runs to `end_turn`. The TUI documents the same behaviour for "send now"; its plain-Enter queueing is a TUI feature (`_x.ai/queue/changed` reports the queue) and was not used over ACP.
- **Consequence for the provider:** a `cancelled` stop reason on the first prompt is **not** a user cancel when a steer was sent just before. The steer tracker must treat it as consumed, and the run must wait for the steered prompt before it reports completion. This holds for a steer during streamed text, where Grok really interrupts the first turn.
- **Steer during a tool call (probed 2026-12-11, task 1.2): it does not cancel.** A `bash` tool call (`sleep 8; echo TOOLDONE`) was running when a second `session/prompt` was sent at t=4.2 s. The first turn kept going: the tool completed at 12.4 s, the first prompt returned `stopReason: end_turn` at 14.4 s, and only then did the steered prompt run, returning `end_turn` at 16.4 s. Nothing was cancelled. The steer is **queued behind the running turn** in this case. The tracker must therefore handle both outcomes: a `cancelled` first result (text stream) and a normal `end_turn` first result that is followed by the steered result (tool call). It must not expect a `cancelled` in every case, and it must not report completion before the steered prompt has its own result.
- **Steer after the first turn ended (probed, task 1.2):** the second prompt is an ordinary turn. Both return `end_turn`, and no stale cancel is produced. The counter must be cleared when a non-cancelled first result arrives.

## Built-in skills

### Grok 2.0.15: `--plugin-dir` no longer loads skills over ACP (probed 2026-12-12)

2.0 runs sessions on a background daemon. The shipped docs (`~/.grok/docs/user-guide/09-plugins.md`, `08-skills.md`) say `--plugin-dir` is "ignored in leader mode" and that on the daemon route plugin dirs "bind at `session/new`" and "only their hooks load there". A real turn confirmed it. Each row asks the model to list or use skill `hagicode-probe-skill`:

| Route tried on 2.0.15 | Result |
| --- | --- |
| `grok agent --plugin-dir <dir> stdio` | Skill not visible. `initialize` reports `_meta["x.ai/pluginDirs"]: false`; the slash-command list has the same 132 entries with and without the flag. `grok plugin validate <dir>` still passes (static check only). |
| `grok agent --no-leader --plugin-dir <dir> stdio` | Skill not visible. |
| `session/new` with `_meta.pluginDirs: ["<dir>"]` (documented 2.0 form), with and without `--no-leader` | Accepted without error, skill not visible; asking the model to use the skill answered `NOSKILL`. |
| `GROK_CONFIG='{"skills":{"paths":["<dir>/skills"]}}'` | Skill not visible. |
| `GROK_CONFIG='{"plugins":{"paths":["<dir>"]}}'` | Skill not visible. |
| `<cwd>/.agents/skills`, `<cwd>/.claude/skills`, `<cwd>/.grok/skills` in an untrusted folder | Skill not visible (the docs: discovery skips project skills in untrusted folders). Nothing was written to `~/.grok/trusted_folders.toml`. |
| `session/new` with `_meta.rules` (documented: "extra rules appended to the system prompt") | **Works.** A rule that defined the skill's behaviour was followed (`PROBE-OK`). It is plain system-prompt text, not a skill: no `SKILL.md` discovery, no slash command, no `description`-driven activation, and it is counted against the prompt. |

### Grok 2.0.15: the route that works, a registered plugin (probed 2026-12-12)

Each row is a real ACP turn that asked the model for skills named `hagicode-probe*`, in a throwaway `GROK_HOME` that held only a copy of `auth.json` and `config.toml`:

| Route | Result |
| --- | --- |
| `[plugins] paths = ["<plugin dir>"]` in `$GROK_HOME/config.toml` | **Loads.** The entry starts enabled; no `enabled` line and no `trusted_folders.toml` entry are needed. The plugin directory is read in place, so a changed `SKILL.md` is visible to the next new session without re-registering. |
| `paths = ["<parent dir>"]` where the plugin directories are its children | Nothing loads. Each entry must itself be a plugin directory (a directory with `skills/` and an optional `plugin.json`). |
| A plugin directory under `<GROK_HOME>/plugins/` with `[plugins] enabled = ["<name>"]` | Loads. Without the `enabled` line the plugin is not discovered. |
| `grok plugin install <path> --trust` | Loads, but it copies the plugin to `installed-plugins/<name>-<hash>/`. A second `install` of the same plugin fails with `already installed` and does not refresh the copy, and `uninstall` leaves the `enabled` line behind. Not used. |
| Two plugins with different names in `paths` | Both load, each with its own skills. |
| Two plugins with the same name, or two skills with the same name in different plugins | One wins (the higher-priority entry); the other is hidden. |
| A plugin directory under the system temp folder (`/tmp/...`) | **Nothing loads.** The same directory under the user's home loads. Keep managed plugin folders out of the temp folder. |

Registration is global to the Grok home. A session started by hand in the same home sees the same plugins; Grok has no way to scope a registered plugin to one session. A change of `config.toml` is read by the next `session/new` (checked against the real `~/.grok` in Local 0, no restart of anything).

How HagiCode uses it: each Skill Kit owns one plugin folder, `<personal data vault>/grok-kit-plugins/<kit id>/` (`plugin.json` named `hagicode-kit-<kit id>` and a copy of the kit's enabled built-in skills under `skills/`). The path is stable; the content is replaced when the kit's skills change. Before it starts the CLI, the provider keeps every folder under that root listed in `[plugins].paths` (`GrokManagedPlugins`) and drops listed paths under the root whose directory is gone. The edit is a text edit of the `paths` value only; comments and other settings stay as they are, and a `plugins.paths = ...` dotted key or a non-string list is left alone and reported. Consequences:

- Every kit's skills are visible to every Grok session on the machine, HagiCode's or not. Hero-level skill overrides cannot apply per session.
- A kit has a **second, paired plugin** for its own Self Evolution Skills (the global ones for the Global Skill Kit): `grok-kit-plugins/<kit id>+evolution/`, plugin name `hagicode-evolution-<kit id>`. It is a copy of the kit's ready, enabled Self Evolution Skills, minus a name the kit's base skills hold, and it is removed when the kit has none. Project Self Evolution Skills and installed skills are **not** delivered to Grok on 2.0: a global registration would make them discoverable by other CLIs, which the project-scoped rule forbids. (Neither was delivered on 1.0.106, where the Grok launch carried built-in skills only.) The paired plugin is covered by hermetic tests only; the Local 0 run below used a vault with no Self Evolution Skill.
- A Magpie rewrite of `~/.grok/config.toml` could drop the `paths` line. Not verified; the provider registers again at the start of the next run.

Other 2.0.15 routes that do not need a persistent write do not work (table above), except `_meta.rules`, which only injects text.

### Grok 1.0.106 (probed 2026-12-11)

What loads, with `grok inspect` (no model call) and a real turn as the check:

| Mechanism | Result |
| --- | --- |
| `grok agent --plugin-dir <dir> stdio`, `<dir>/skills/<name>/SKILL.md`, optional `<dir>/plugin.json` (`name`, `version`, `description`) | **Loads**, in an untrusted working directory, no persistent write. The skill kept its plain name `<name>`. `grok plugin validate <dir>` reports `1 skill dir(s)`. |
| `<cwd>/.agents/skills/<name>/SKILL.md` with `grok --trust agent stdio` | Loads, but `--trust` writes the folder into `~/.grok/trusted_folders.toml` for good. Without `--trust` the folder is untrusted and the skill is **not** loaded. |
| `GROK_CONFIG='{"skills":{"paths":["<dir>"]}}'` | **Does not load** (not in the overlay allow-list). |
| `grok --add-dir <dir>` | **Does not load** skills from `<dir>`. |
| `[skills] paths` in `~/.grok/config.toml` | Documented, not probed: it edits the user's configuration. |

Decision on 1.0.106 (superseded on 2.0.15, see above): use `--plugin-dir`, with a prepared folder per run, like Antigravity's `prepared_skill_dir`. The preset's `BuiltInSkillsReasonCode` is `prepared_plugin_dir` (already in `RecognizedBuiltInSkillsReasonCodes`). Probed on 2026-12-11 (task 1.2):

- **Several skills in one plugin:** `grok agent --plugin-dir <dir> stdio` with `skills/alpha-probe/SKILL.md` and `skills/beta-probe/SKILL.md` (plus `plugin.json`). Both were listed by name with their descriptions. Both load.
- **Name clash with a user skill:** a plugin skill named `g-pro-driver`, the same name as the user's `~/.claude/skills/g-pro-driver`. Grok did **not** override by name. The model reported **two** skills called `g-pro-driver` (the user's path and the plugin path). A plugin therefore cannot silently replace a user skill, and a HagiCode-prepared plugin must use a name that does not clash, or accept the duplicate.

## Why ACP stays the transport: headless `grok -p` coverage (probed 2026-12-12, 2.0.15)

| Feature | `grok -p` (headless, non-ACP) |
| --- | --- |
| chat | Works. |
| image | Works with `--prompt-json` and an ACP-style image block (answered `Red.`). |
| resume | Works with `-r <session_id>` (recalled the code word). |
| cancel | Only by killing the process. |
| `ask_user_question` | Does not work: the tool reports "could not collect a choice". |
| steer | Does not work: no input while a turn runs. |
| Tool approval decided by the caller | Does not work: tools are refused unless `--always-approve`. |
| Skills from `--plugin-dir` | Does not load (the CLI warns it "loads only the dirs' hooks"). A registered plugin loads in either transport. |

`agent serve`, `agent headless` and `agent leader` are still ACP. Because `ask_user_question`, steer and caller-side approval need a live bidirectional channel, the provider keeps `grok agent stdio`.

## Magpie

Core's rule: an executor is connected only when `magpie ls` lists a model for its Agent **and** that Agent's configuration file names the gateway address.

- `magpie ls` row: `Grok Build  magpie/grok/grok-4.7@500k  ·  effort low  ~/.grok/config.toml`. Note the display name `Grok Build`; `MagpieLsParser` does not map it yet.
- **2026-12-12 on 2.0.15: the file has no `magpie` entry.** `~/.grok/config.toml` was rewritten when the CLI moved to the `unified` channel (no `[model."magpie/..."]` tables, no `base_url`). The Magpie rows below describe 1.0.106; Magpie must write the file again before the route can be used, and `magpie ls` should be checked afterwards.
- Configuration file: `~/.grok/config.toml` (TOML, like `.codex/config.toml`). Magpie wrote one `[model."magpie/..."]` table per model with `base_url = "http://127.0.0.1:3425/v1"`, `api_key = "magpie-grok"`, `api_backend = "chat_completions"`, and sets `[models] default` and `default_reasoning_effort`.
- Gateway: `GET http://127.0.0.1:3425/v1/models` returned HTTP 200.
- Real turns: the default session model was `magpie/grok/grok-4.7@500k`, the answer was `PONG`, and the result's `modelId` was `grok/grok-4.7@500k`. `session/set_model {sessionId, modelId: "magpie/auto/gpt-6.1-terra"}` returned `{"_meta":{"model":{"Ok":"auto/gpt-6.1-terra"}}}` and the next turn ran on `auto/gpt-6.1-terra`.
- Core work this implies: `MagpieAgentMapping` entry (`grok`, Magpie Agent `grok`, `AIProviderType.GrokCli`), `MagpieLsParser` display name `Grok Build`, `GatewayConfigFiles["grok"] = ".grok/config.toml"`. The model id the gateway reports has no `magpie/` prefix while the model list and `magpie ls` keep it; fix the form the Hero stores with a test, as Antigravity does.

## Gaps and traps

- **G1 Permission answers are not the user's choice** (still open for the other ACP providers; closed for Grok, see the permission bullet above). A reject ends the turn.
- **G2 No `session/cancel`** (closed for Grok: a user cancel sends `session/cancel` and reports `terminal.cancelled` with `user_cancelled`; test `GrokStdioScenarioTests.User_cancel_sends_session_cancel_and_reports_the_turn_cancelled`).
- **G3 `_x.ai/ask_user_question` needs a handler** (closed for Grok: the caller's `AskUserQuestionHandler` answers with the shapes above; without a handler the question is declined with `cancelled`, never `-32601`).
- **G4 Health check blind spot:** `initialize` and `session/new` succeed for an account that cannot run a turn (403). Only a real prompt shows it. The provider's start-up probe should not be read as "the account works".
- **G5 Grok reads the user's other agents' configuration.** In these probes it listed the 117 skills under `~/.claude` and attached the `magpie-memory` MCP server. A probe prompt that said "remember this" made it call `magpie-memory__memory_save`, and the probe harness had allowed the permission request. Runs must not auto-approve tools, and the user's memory servers are in reach of a Grok run unless isolated. Results of the isolation probe (task 1.3, 2026-12-11), each run with a reject-everything permission policy:

| Mechanism | `~/.claude` skills listed | `magpie-memory` attached | MCP tools called |
| --- | --- | --- | --- |
| no flag (baseline) | yes (121 skills in `grok inspect`) | yes | `search_tool` ran and listed its tools; `use_tool` on `magpie-memory__memory_search` was **rejected** by permission, ending the turn `cancelled` |
| `--no-memory` (global flag, before `agent`) | yes | yes | same as baseline |
| `--disallowed-tools search_tool,use_tool` | yes | yes | not blocked: `search_tool` and `use_tool` still ran |
| `--tools read_file,grep,list_dir` (allowlist) | yes | yes | not blocked: `search_tool` and `use_tool` still ran |
| `GROK_CONFIG='{"compat":{"claude":{...}}}'` | yes | yes | no effect: `grok inspect` unchanged (121 skills, 1 MCP) |
| **`HOME=<empty scratch dir>`** (with a copied `auth.json`) | **no** (0 skills from `inspect`; the run listed only the built-in `create-workflow`) | **no** (`mcpServers: []`) | **none** |

Decision (D7, 2026-12-11, user): **no isolation.** A Grok run uses the user's real environment: the `~/.claude` skills and the user's MCP servers such as `magpie-memory` are visible to it, as the baseline row shows. The protection is the permission policy instead: a tool call is rejected unless the caller's decision channel chooses an allow option, and a rejection ends the turn as `cancelled`. The probes above are the evidence for that residual exposure. The `HOME`, `GROK_HOME` and `[compat.claude]` options are not used, so the run never writes `~/.grok` configuration and never passes `--trust`.
- **G6 Persistent side effects of the CLI:** `--trust` and the first-run trust dialog write `~/.grok/trusted_folders.toml`; every session leaves a folder under `~/.grok/sessions/`. A real-CLI test must use a scratch working directory and clean both up.
- **G7 Terminal-only account step:** the account's data setting is changed from the TUI (`/privacy`) and needs a person; a provider can only report the 403.

## How the probes were run

A small Python harness started `grok agent stdio`, sent newline-delimited JSON-RPC and logged every frame. It answered agent requests itself: `session/request_permission` with the first option whose kind matched (reject mode for the later runs), `_x.ai/ask_user_question` with a response taken from an environment variable, anything else with `-32601`. Scenarios, each in its own empty working directory:

- `chat`: `initialize`, `session/new`, `session/prompt` "reply PONG".
- `image`: the same with an extra inline PNG block.
- `resume`: prompt, stop the process, new process, `initialize`, `session/load`, prompt.
- `ask`: prompt telling the model to use `ask_user_question`, response varied as in the table.
- `steer`: prompt asking for a long count, then a second `session/prompt` after the first streamed chunk.
- `cancel`: prompt, wait four seconds, send `session/cancel`.
- `skills`: `grok inspect` plus a no-tool prompt "list the skills in your context whose name starts with ...", once per loading mechanism.
- `model`: `session/new`, optional `session/set_model`, then a prompt.

The harness lives outside the repository. The hermetic stdio tests run `GrokProvider` against `tools/HagiCode.Libs.Grok.StdioFixture`, a scripted ACP agent whose frames copy the shapes above. The frames recorded from the real CLI for a plain turn and an ask turn are in `tests/HagiCode.Libs.Providers.Tests/Fixtures/Grok/` (`_meta`, local paths and gateway model ids removed); `GrokRecordedFrameTests` replays them.

## Local 0 formal session (2026-12-12, task 6.4)

Environment: Local 0 API on `127.0.0.1:35167`, restarted 2026-12-12 10:50 PST from a scrubbed environment (`env -i`, with `~/.local/bin` on `PATH`, otherwise the backend reports `CLI not available for AgentCLI 'Grok Build'`), so it contains the `suppressSessionLoadReplay` fix. Web: an existing Vite dev server on `127.0.0.1:48621` (proxy to 35167); the checks themselves were driven through gRPC (`postSessionMessage`, `steerSession`, `answerSessionQuestion`, `getSessionMessages`). Grok Build CLI `grok 2.0.15`, signed in, account in Privacy Mode. Fixtures: a scratch project, a Hero `GrokCli` (model `grok-4.7`), chat sessions. The catalog entry `profession-grok` was set to enabled for the test (a disabled entry makes the chat hero "unavailable" and the session falls back to `special-emergency-team`, which ran Claude Code instead) and set back to disabled afterwards.

| Check | Result | Evidence |
| --- | --- | --- |
| chat | PASS (2026-12-12, earlier session) | Session `3fd7fc50-210e-4cc8-8197-60f9eea50df7`, reply `PING-e2e1-chat`, result `success`. |
| image | PASS (2026-12-12, earlier session) | Same session, `red64.png` attached, reply `Red`. |
| resume | PASS | Second turn in session `f9fc5e9e-6494-4f81-93c8-2b74f62e10e6` ("What colour did I choose earlier?") answered `Blue`, not doubled. Executor in the log: `GrokCli`, selection source `chat-hero`. |
| ask | PASS | Prompt asked for `ask_user_question`. HagiCode showed the raw `ask_user_question` tool block plus a normalised `AskUserQuestion` card. Answering `Blue` through `answerSessionQuestion` returned `outcome: resumed`, `state: answered`; Grok replied `GOT Blue`. |
| steer | PASS (queued case, before the cancel-first change) | Session `ecd121a8-09fc-4d0e-adec-2f783aa8a0e6`: "count to 150", then `steerSession` after about 7 s returned `outcome: steered`. Grok finished counting (the steer did not interrupt) and then replied `STEERED-OK`, as the "steer during a tool call / fast stream" probe on 1.0.106 predicts. The cancel-during-stream case was not reproduced here. |
| built-in skill | PASS (2026-12-12, API restarted 11:20 PST with the kit plugin build) | Grok Build hero bound to the Global Skill Kit, two sessions. The first run wrote `[plugins].paths` for `grok-kit-plugins/default` to the real `~/.grok/config.toml`, and the session answered `NONE` when asked for plugin name `hagicode-kit-default` (the model does not see plugin names). Asked for skills whose path contains `grok-kit-plugins`, it listed the whole built-in set: `create-private-repo-into-monospec, hagi, humanizer, impeccable, monospecs, ponytail, ponytail-audit, ponytail-debt, ponytail-gain, ponytail-help, ponytail-review, repo-workflow, systematic-debugging, vercel-react-best-practices, verification-before-completion, visualise`. The `paths` line was removed from `~/.grok/config.toml` afterwards (restored from a copy). |

Leftovers: the fixtures (scratch project, Hero, custom model `custom-profession-grok-grok-4-7`, the chat sessions) were deleted; `profession-grok` was set back to disabled. Two earlier attempts ran on the emergency team's Claude Code executor and were cancelled before the question was answered; their sessions are among the deleted ones. `~/.grok/sessions/` keeps the CLI's own session folders for the test runs.
