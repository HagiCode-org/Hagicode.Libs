# Provider quota probes

`ProviderQuotaService` reads the plan limits of the account each CLI is signed in to: how much of each window is used and when it resets. Every probe reads the limits through the CLI's own channel. The one exception is Claude Code's limit resets, which `/usage` does not print; see [Claude Code limit resets](#claude-code-limit-resets). No probe refreshes a token itself, so the CLI's sign-in stays intact.

```csharp
using HagiCode.Libs.Providers;
using HagiCode.Libs.Providers.Quota;
using Microsoft.Extensions.DependencyInjection;

await using var services = new ServiceCollection().AddHagiCodeLibs().BuildServiceProvider();
var quota = services.GetRequiredService<ProviderQuotaService>();

foreach (var snapshot in await quota.ProbeAllAsync())
{
    Console.WriteLine($"{snapshot.ProviderName}: {snapshot.Status} {snapshot.Plan}");
    foreach (var window in snapshot.Windows)
    {
        Console.WriteLine($"  {window.Label}: {window.UsedPercent}% used, resets {window.ResetsAt:u}");
    }
}

var codex = await quota.ProbeAsync("codex")!;
```

## Channels

| Provider | Channel | Windows | Notes |
| --- | --- | --- | --- |
| `claude-code` | `claude -p --output-format stream-json --verbose --no-session-persistence --strict-mcp-config /usage` | `session` (5h), `weekly`, `weekly_scoped.<model or surface>` | A local command: no model call, cost 0. User hooks still run. `--bare` is not used because it skips the OAuth sign-in. `extra_usage.*` and the limit resets (`resetCredits.*`, read separately) go into `Details`. |
| `codex` | `codex app-server`: `account/read` (`refreshToken: false`), then `account/rateLimits/read` | `<limitId>.primary` (5h), `<limitId>.secondary` (7d) | `credits.*`, `rateLimitReachedType`, `spendControlReached` and the free reset credits (`resetCredits.*`) go into `Details`. An API-key sign-in reports `ManagedExternally`. |
| `copilot` | Copilot SDK `account.getQuota` on a spawned CLI (`UseLoggedInUser`) | `premium_interactions` (counted: `Used`/`Limit`), `chat`, `completions` (often unlimited) | The allowance resets monthly; `ResetsAt` is that date. |
| `grok` | `grok usage --json` | `<period>` (for example `weekly`) | `payAsYouGo.*` goes into `Details`. A custom model endpoint as the default model reports `{"status":"modelEndpoint"}`, which maps to `ManagedExternally`. |
| `antigravity` | `agy usage --json` | One per bucket, such as `gemini-weekly`, `gemini-5h`; `Group` is the model group | `UsedPercent` is `(1 - remaining_fraction) * 100`. |

Verified against claude 2.1.354, codex 0.179.0, copilot 1.0.129, grok 2.0.25 and the current `agy` on Linux on 2026-12-22. All five probes together took about 7 seconds.

## Statuses

| Status | Meaning |
| --- | --- |
| `Available` | `Windows` holds the account's limits. |
| `NotSignedIn` | The CLI is installed but no account is signed in. |
| `ExecutableNotFound` | The CLI is not installed. |
| `ManagedExternally` | Something other than the CLI meters the account: an API key, a team plan or a custom model endpoint. |
| `Unsupported` | The CLI answered in a form the probe does not read, usually a much older or newer CLI. |
| `TimedOut` | No answer within the time limit (60 seconds by default). |
| `Failed` | The CLI failed. `Message` holds its first error line. |

A probe never throws for these outcomes. Only cancellation by the caller is thrown.

## Claude Code limit resets

Claude Code accounts can hold limit resets: a grant such as "One full limit reset (December 2026)" refills the five-hour and weekly windows once. Claude Code shows and uses them with `/limit-reset`, but `claude -p /usage` does not print them. After `/usage` has read the limits, the Claude probe therefore sends one read-only request, the same one Claude Code sends:

```
GET https://api.anthropic.com/api/oauth/usage?cedar_ember=1&skip_spend=1
Authorization: Bearer <access token>
anthropic-beta: oauth-2025-04-20
User-Agent: claude-cli/<version from the init line> (external, cli)
```

- The token is `CLAUDE_CODE_OAUTH_TOKEN` when it is set. Otherwise it is `claudeAiOauth.accessToken` from the place Claude Code keeps its sign-in:
  - macOS: the login Keychain item `Claude Code-credentials`, read with `/usr/bin/security find-generic-password -s <service> -w` (5-second limit, for a locked Keychain or an access prompt nobody answers). With `CLAUDE_CONFIG_DIR` set, the service is `Claude Code-credentials-<first 8 hex digits of SHA-256(CLAUDE_CONFIG_DIR)>`. When the item is missing, the file below is read.
  - Linux and Windows: `$CLAUDE_CONFIG_DIR/.credentials.json`, default `~/.claude/.credentials.json`.
- An expired token is not refreshed; the read is skipped until Claude Code refreshes it on its next run.
- Using a reset is a separate request (`reset_rate_limits`) that the probe never sends.
- The read never changes the snapshot's status: when it is skipped, fails or takes longer than 15 seconds, the limits from `/usage` stay and `Details` says why.

| `Details` key | Meaning |
| --- | --- |
| `resetCredits.status` | `ok`, `none` (the account has no reset block) or `unavailable` (with `resetCredits.message`) |
| `resetCredits.availableCount` | Sum of `resets_left` over the grants |
| `resetCredits.eligible`, `resetCredits.atLimit`, `resetCredits.cooldownUntil`, `resetCredits.weeklyResetsAt`, `resetCredits.nextGrantId` | Account-level fields of the block |
| `resetCredits.<i>.id`, `.title`, `.resetType`, `.resetsTotal`, `.resetsLeft`, `.startsAt`, `.expiresAt`, `.usableNow`, `.paused`, `.clears`, `.unavailableReason` | One grant; `.clears` lists the windows it refills |
| `resetCredits.<i>.status` | `available`, `unavailable` (not usable now), `paused` or `used` |

`title`, `resetType`, `status` and `expiresAt` use the same keys as Codex's reset credits.

## Passive Claude Code updates

During real turns Claude Code prints `rate_limit_event` lines in stream-json. `ClaudeCodeRateLimitEvents.TryParse(line, out var windows)` reads one, so a host that already runs turns can update its view of the five-hour window without running `/usage`.

## Tests

- `tests/HagiCode.Libs.Providers.Tests/Quota/QuotaParserTests.cs` reads captured output of each CLI.
- `tests/HagiCode.Libs.Providers.Tests/Quota/QuotaProbeTests.cs` covers executable lookup, the command line, time limits, cancellation and the DI registration with fake CLIs.
- `tests/HagiCode.Libs.Providers.Tests/Quota/QuotaRealCliTests.cs` runs each probe against the installed CLI: `HAGICODE_REAL_CLI_TESTS=1 dotnet test tests/HagiCode.Libs.Providers.Tests -p:TestProfile=full --filter "FullyQualifiedName~QuotaRealCliTests"`.
