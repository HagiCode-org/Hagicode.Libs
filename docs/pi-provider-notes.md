# Pi provider notes

The Pi provider (`src/HagiCode.Libs.Providers/Pi/`) runs `pi --mode json --print` for a print run and `pi --mode rpc` when a
user-input handler or inline images are set. This page records the Pi release the JSON and RPC integration was verified
against, and the outcome of every change the release notes reported for 1.6.0 to 1.7.0.

## Verified version

**Pi 1.7.0** (`@earendil-works/pi-coding-agent@1.7.0`, released 2026-11-27).

The previous baseline is Pi 1.5.2. The Desktop manifest owns the Pi pin; this library does not pin Pi.

## How it was verified

- The release was installed from npm into an isolated prefix. `pi --version` printed `1.7.0`.
- Runs were captured against a local OpenAI-compatible mock (no model, no credentials), with `PI_OFFLINE=1`,
  `PI_SKIP_VERSION_CHECK=1` and an isolated `PI_CODING_AGENT_DIR`:
  - a text turn, a turn with an extension whose `session_start` handler calls `pi.appendEntry()`, and an invalid `models.json`,
    in `--mode json` and in `--mode rpc` (`get_state`, then `prompt`);
  - an invalid `models.json` in `--print` mode;
  - an RPC `new_session` after the run, with the same extension.
- The same probes ran against Pi 1.5.2 as the baseline.
- The captures were trimmed into fixtures: system-prompt messages removed, session ids replaced by a stable id, and local
  paths, the mock endpoint and the mock names replaced. The fixtures are `Fixtures/Pi/pi170-*.jsonl`.
- The release notes and the Pi 1.7.0 source were read for the items below that the captures do not reach.

## Outcome of each reported change

| Release | Reported change | Outcome | Evidence |
|---|---|---|---|
| 1.7.0 | Print, JSON and RPC modes did not report an invalid `models.json` | **Confirmed** | 1.5.2 printed only `Unknown provider`. 1.7.0 prints `Invalid models.json schema` with the field path and the file, on standard error, with exit code 1, in all three modes. |
| 1.6.0 | `--mode json` dropped events emitted by `session_start` handlers | **Confirmed** | 1.5.2 emitted no `entry_appended` line. 1.7.0 emits one, directly after the `session` header. |
| 1.6.0 | RPC clients receive events emitted by `session_start` handlers | **Confirmed** | 1.5.2 sent the event only after `new_session`. 1.7.0 sends it at startup, before the `get_state` reply, and again after `new_session`. |
| 1.6.0 | RPC `new_session`, `switch_session`, `fork` and `clone` ran `session_start` and `resources_discover` twice | **Not confirmed** | The `new_session` probe produced one `entry_appended` for the new session on both 1.5.2 and 1.7.0, so no duplicate run showed. `switch_session`, `fork` and `clone` were not probed. The provider never sends these commands. |
| 1.6.1 | RPC, session loading and llama.cpp events rescanned an incomplete line on every chunk | **Confirmed in source; not applicable to the library** | Pi 1.7.0's JSONL reader keeps only the unterminated tail between chunks and scans only the new data. The library reads lines with `ReadLineAsync` and never rescans; `One_record_delivered_in_small_chunks_is_handled_once_and_yields_the_same_messages_as_one_chunk` pins the behavior. |
| 1.6.0 | Extension `render()` returns `readonly string[]` | **Not applicable** | The only Pi extension the library ships, `Extensions/ask-user-question.ts`, registers a tool and defines no `render`. |
| 1.6.1 | `showCacheMissNotices` replaced by `notices.*` | **Not applicable** | No library code or test reads or writes either setting. |
| 1.7.0 | Install telemetry removed (`enableInstallTelemetry`, `PI_TELEMETRY`) | **Not applicable to code** | No library code sets the setting. `PI_TELEMETRY=0` appears in the README and in the real-CLI test environment; Pi 1.7.0 ignores it, and older releases still read it, so the text stays. |

Two claims in the change's proposal did not hold on Pi 1.7.0. The proposal said RPC clients no longer receive `session_start`
side effects after `new_session`; the capture shows they do. The proposal also described the header-first order as "extension
events before the session header"; the capture shows the header comes first, and the extension event follows it.

## Breaking changes

None of the three reported breaking changes applies to the library:

- extension `render()` return type: not used by the shipped extension;
- `showCacheMissNotices` replaced by `notices.*`: not read or written;
- install telemetry removal: not read or written. Only the `PI_TELEMETRY=0` environment variable suggestion in the README
  and the real-CLI test environment refers to it, and Pi 1.7.0 ignores it.

## Stream and RPC facts recorded from 1.7.0

- **JSON print mode.** The first record is the `session` header. An extension's `entry_appended` follows it. The run ends with
  `agent_end` and `agent_settled`. A failed `models.json` gives empty standard output, the diagnostic on standard error, and
  exit code 1; the library reports it as `terminal.failed` with `stderr` and `exit_code`.
- **RPC mode.** There is no session header; the session id is `data.sessionId` in the `get_state` reply. A run ends with
  `agent_settled`. A failed `models.json` leaves `get_state` unanswered, gives the diagnostic on standard error and exits with
  code 1; the library reports `terminal.failed` with stop reason `unsettled`, the diagnostic in `text` and `stderr`, and
  `exit_code`.
- **Dialogs and steering.** The 1.7.0 documentation keeps the `extension_ui_request` / `extension_ui_response` shapes
  (`value`, `cancelled`) and the `steer` reply `{ "success": true, "data": { "disposition": "queued" } }`, which match the
  library's protocol constants. They were checked against the documentation, not captured live: a live dialog or steer run
  needs a model that calls the question tool or streams a long turn.

## Tests

| Fixture or test | What it pins |
|---|---|
| `Fixtures/Pi/pi170-json-text.jsonl` | Plain text run in JSON mode |
| `Fixtures/Pi/pi170-json-session-start.jsonl` | Extension event after the session header |
| `Fixtures/Pi/pi170-rpc-text.jsonl` | RPC run with `get_state` and `prompt`, no extension |
| `Fixtures/Pi/pi170-rpc-session-start.jsonl` | Extension event before the `get_state` reply |
| `Fixtures/Pi/pi170-rpc-models-invalid.jsonl` | RPC run ending on the `models.json` diagnostic |
| `PiProviderTests.Incremental.cs`, `Pi170_*` | JSON mapping of extension and unrecognized events, and the JSON failure path |
| `PiRpc170VerificationTests.cs` | RPC lifecycle, ignored records, chunked records, and the RPC failure path |

All of them run in the default tier without a Pi executable, credentials or model access.
