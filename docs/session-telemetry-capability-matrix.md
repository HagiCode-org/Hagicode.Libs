# Session telemetry capability matrix

Which metric groups each registered Agent CLI provider's native stream provides to the session telemetry model (`docs/session-telemetry.md`).
`C` = Collected, `P` = Partial (some fields only, or a source limit noted below), `N` = NotCollected (fields stay empty, never zero).

The table is checked against the extractor factories by `SessionTelemetryCapabilityMatrixTests`; edit the factories and the table together
(run the test with `TELEMETRY_MATRIX_WRITE=1` to regenerate the table).

<!-- matrix:begin -->
| Provider | StartupLoad | SkillInvocations | ToolCalls | EditedFiles | InformationVolume | Tokens | Turns | EndStatus |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `antigravity` | N | N | P | P | C | P | P | P |
| `claude-code` | C | C | C | C | C | C | C | C |
| `codebuddy` | N | N | P | P | P | N | P | N |
| `codex` | N | N | P | P | P | P | P | N |
| `copilot` | P | C | P | P | P | P | P | N |
| `deepagents` | N | N | P | P | P | N | P | N |
| `dsh` | N | N | P | P | P | N | P | N |
| `grok` | N | N | C | P | C | P | P | P |
| `hermes` | N | N | P | P | C | P | P | P |
| `junie` | N | N | P | P | C | P | P | P |
| `kimi` | N | N | P | P | C | P | P | P |
| `kiro-cli` | P | N | P | P | P | N | P | C |
| `omp` | P | N | P | C | P | P | P | C |
| `opencode` | P | P | P | P | P | P | P | C |
| `pi` | P | N | P | C | P | P | P | C |
| `qodercli` | P | N | P | P | P | N | P | C |
| `qwen` | P | P | P | P | P | P | P | C |
<!-- matrix:end -->

## Notes

- One row per provider registered in `ProviderRegistry.cs`; `SessionTelemetryProviderCoverageTests` fails when a provider has no extractor.
- Claude Code is the reference adapter. Hero, scenario key, phase and skill sources and Kits, and user corrections, are not in any CLI stream; the host (`SessionGrain`) supplies them.
- `EndStatus`: a provider stream only knows that a turn ended, not that the session ended. Hosts should write the session end status themselves and must not rely on extractor end statuses.
- Tool timing is `null` for providers whose mapped stream carries no timestamps or durations; it is never estimated.
- Token fields a CLI does not report are `null`, and the model is recorded as `unknown` when the stream does not name it.
- A provider that exposes nothing countable is still covered: the extractor declares every group `N` and never fails the session.
