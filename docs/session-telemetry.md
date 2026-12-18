# Session telemetry model

`HagiCode.Libs.Core/Telemetry/` holds an Agent-CLI-agnostic model for aggregated session statistics. The host (for example `hagicode-core`) feeds it from the `CliMessage` stream of any provider and persists it. Libs never stores anything itself and never references host types.

## Types

| Type | Role |
| --- | --- |
| `SessionTelemetryDelta` | A mergeable, incremental change. Also the shape of the accumulated metrics. |
| `SessionTelemetrySnapshot` | One session's accumulated record: session ID, `SessionTelemetryVersions`, and the merged metrics. |
| `SessionTelemetryBatch` | A delta with a stable `BatchId` (`{sessionId}:{epoch}:{sequence}`) so a store can apply it once. |
| `SessionTelemetryVersions` | `SchemaVersion` (record layout) and `CollectorVersion` (collector and extractors). A stored record keeps the versions it was written with. |
| `TelemetryCompleteness` | Per metric group `Collected`, `Partial` or `NotCollected`. |
| `TelemetryExtension` | Namespaced key with an additive counter or a short label, limits in `TelemetryExtensionLimits`. |
| `ISessionTelemetryCollector` / `NoOpSessionTelemetryCollector` | Accepts deltas, exposes the current snapshot. The no-op collector keeps nothing. |
| `ISessionTelemetryExtractor` / `ISessionTelemetryExtractorFactory` | One per Agent CLI. Turns each `CliMessage` into a `TelemetryExtraction`. |
| `EditedFileClassifier` | Path to extension and domain; the path is discarded. |

## Metric groups and completeness

| Group (`TelemetryMetricGroup`) | Fields | Empty versus zero |
| --- | --- | --- |
| `StartupLoad` | Hero, Agent CLI, model, scenario key, phase, loaded skills (name, source, Kit) | Scenario key is empty when absent; this is not a failure. |
| `SkillInvocations` | Per (skill, phase): count, first and latest time | Absent when the CLI exposes no skill invocation. |
| `ToolCalls` | Per (tool, toolkit or MCP service): calls, successes, failures, total and max elapsed ms, input and output bytes | Elapsed fields are `null` when the CLI reports no timing. |
| `EditedFiles` | Per (extension, domain): file count | Unmatched files count under `other`. |
| `InformationVolume` | Messages, streaming increments, total bytes | Zero counts are real counts. |
| `Tokens` | Per model: input, output, cache read, cache write tokens, estimated cost | A field the CLI does not report is `null`, never zero. |
| `Turns` | Turn count, elapsed ms, user corrections | `null` when not reported. |
| `EndStatus` | `Running`, `Interrupted`, `Failed`, `Completed` | A record with no end status reads as `Running`. |

Completeness semantics:

- A group with no entry means no statement was made. Extractors declare their per-CLI coverage in `Capabilities`.
- `NotCollected`: the CLI stream does not provide the group. Its fields stay empty.
- `Partial`: some fields are provided, or a gap was detected (an unparsable event, a dropped batch, a stalled writer).
- Merging two statements for one group keeps equal states and gives `Partial` when they differ.
- A field a CLI does not provide never throws and never excludes the CLI from collection.

## Merge rules

Fixed per field, so batch order does not matter and replay-safe stores can apply them in any order:

- counters, byte, token, elapsed totals and turns: add;
- maxima (`MaxElapsedMs`): maximum;
- loaded skills: insert or ignore;
- first and last timestamps: min and max;
- end status: moves forward only, by rank running, interrupted, failed, completed;
- extension counters add, extension labels keep the ordinal maximum;
- startup facts keep the ordinal minimum of the non-empty values (they are written once per session in practice).

## Privacy rules

Only names, counts, byte counts, token counts, durations and classification labels are modeled. There is no field for message bodies, command text, tool input or output text, file contents or paths. Extractors reduce tool input and output to lengths, and edited files to an extension and a domain, before a delta is built. Extension entries that exceed the limits, or contain characters outside letters, digits and `. _ - : /`, are rejected by `TelemetryExtension.TryValidate` and never truncated into stored text.

See `session-telemetry-capability-matrix.md` for what each provider collects.
