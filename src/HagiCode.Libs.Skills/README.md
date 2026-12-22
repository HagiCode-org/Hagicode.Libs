# HagiCode.Libs.Skills

`HagiCode.Libs.Skills` is a reusable .NET 10 package for skills-oriented integrations.

Its first shipped capability is the `OnlineApi` module, which wraps the documented remote skills endpoints with typed models and a provider-agnostic client.

## Included online API operations

- Search requests against the public `skills.sh` catalog.
- Well-known discovery for host-specific `/.well-known/skills/index.json` catalogs.
- Audit metadata requests for installed skills.
- Telemetry tracking with opt-out support.
- GitHub repository and tree metadata requests.

## Dependency injection

```csharp
using HagiCode.Libs.Skills;
using HagiCode.Libs.Skills.OnlineApi;
using HagiCode.Libs.Skills.OnlineApi.Models;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddHagiCodeSkills(options =>
{
    options.DisableTelemetry = true;
});

await using var provider = services.BuildServiceProvider();
var client = provider.GetRequiredService<IOnlineApiClient>();

var searchResponse = await client.SearchAsync(new SearchSkillsRequest
{
    Query = "codex",
    Limit = 10,
});
```

## Provider abstraction

The package keeps endpoint resolution behind `IOnlineApiEndpointProvider`.
The built-in `VercelOnlineApiEndpointProvider` uses the documented defaults for `skills.sh`, `add-skill.vercel.sh`, and GitHub REST APIs, while consumers can replace the provider without changing the public client surface.

## Global skill listing

`IGlobalSkillLister` lists the skills installed globally for the agents HagiCode supports. It reads the skill folders on disk in-process: it starts no process, needs no Node.js or `skills` CLI, never reads the CLI's lock files, and never creates, changes or deletes files. `AddHagiCodeSkills` registers it as a singleton.

```csharp
var lister = provider.GetRequiredService<IGlobalSkillLister>();

// Keys that are missing or blank fall back to the process environment.
IReadOnlyList<GlobalSkillEntry> skills = await lister.ListAsync(runtimeEnvironment);
```

Each `GlobalSkillEntry` carries `Name` (the `SKILL.md` front matter `name`, or the folder name), `Path` (the absolute skill folder), `Scope` (always `global`) and `Agents` (display names). Entries are merged on scope and name, ignoring case; agents are unioned and sorted, the copy in `~/.agents/skills` wins the path, and output is sorted by name.

### Covered folders

`~/.agents/skills` is always scanned. Its skills are attributed to the agents that read it (marked below). Each agent folder is scanned one level deep, with the same rules as `SkillFolderScanner` (hidden folders skipped, a sub-folder needs a `SKILL.md`).

| Agent | Home variable | Default home | Skills folder | Reads `~/.agents/skills` |
| --- | --- | --- | --- | --- |
| Claude Code | `CLAUDE_CONFIG_DIR` | `~/.claude` | `<home>/skills` | no |
| Codex | `CODEX_HOME` | `~/.codex` | `<home>/skills` | yes |
| GitHub Copilot | none | `~/.copilot` | `<home>/skills` | yes |
| CodeBuddy | none | `~/.codebuddy` | `<home>/skills` | no |
| OpenCode | `XDG_CONFIG_HOME` (base; `opencode` is appended) | `~/.config/opencode` | `<home>/skills` | yes |
| Qoder | none | `~/.qoder` | `<home>/skills` | no |
| Pi | `PI_CODING_AGENT_DIR` | `~/.pi/agent` | `<home>/skills` | yes |
| Hermes Agent | `HERMES_HOME` | `~/.hermes` | `<home>/skills` | no |
| Kiro CLI | none | `~/.kiro` | `<home>/skills` | no |
| Junie | `JUNIE_HOME` | `~/.junie` | `<home>/skills` | no |
| Grok Build | `GROK_HOME` | `~/.grok` | `<home>/skills` | no |
| Antigravity | none | `~/.gemini/config` | `<home>/skills` | no |
| Deep Agents | none | `~/.deepagents/agent` | `<home>/skills` | yes |
| Kimi Code CLI | none | no folder of its own | | yes |

Folders of other agents are not scanned. The sources for each row are recorded on `GlobalSkillAgentDirectories`.

### Home variables

- The user home is `USERPROFILE`, then `HOME`, then `HOMEDRIVE`+`HOMEPATH` on Windows, and `HOME`, then `USERPROFILE` elsewhere.
- An agent home variable replaces the default home only when it holds a non-empty, fully qualified path. An empty or relative value is ignored.
- Folders whose real paths are the same (for example `~/.claude/skills` linked to `~/.agents/skills`) are scanned once and attributed to every agent that names them.

### Links and errors

- A skill folder that links into another covered folder counts as that skill for the linking agent, under the target's path.
- A link to a folder outside every covered folder is listed from its `SKILL.md` front matter only (at most 32 KiB); nothing else below it is read.
- A link that cannot be resolved or forms a loop is skipped.
- A covered folder that is missing, not a folder or unreadable is skipped and logged at debug level, so the result is empty rather than an error when no skill is found. Cancellation propagates as `OperationCanceledException`.
