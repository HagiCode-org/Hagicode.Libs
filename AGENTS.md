# HagiCode.Libs - Agent Configuration

## Root Configuration

Inherits all behavior from `/AGENTS.md` at the monorepo root. Local rules extend or override the root file for this repository.

## Project Context

`HagiCode.Libs` is a lightweight .NET 11 library workspace for reusable HagiCode CLI integrations and repository exploration. Contains multiple project libraries for transport, prompts, providers, skills, imaging, and console testing.

## Working Directory

Run commands from `repos/Hagicode.Libs/`.

## Key Commands

```bash
dotnet build HagiCode.Libs.slnx
dotnet test HagiCode.Libs.slnx                                  # regression profile (default): skips External and Slow
dotnet test HagiCode.Libs.slnx -p:TestProfile=full              # every test, including real-CLI and online-API tests (skipped unless their switch is set)
dotnet test HagiCode.Libs.slnx -p:TestProfile=unit              # hermetic: no Integration, External or Slow
dotnet test HagiCode.Libs.slnx -p:TestProfile=critical          # CriticalRegression smoke gate
```

A `hagicode-core` build writes `bin/obj` here too, so run builds and tests under the shared resources and leave no build server behind: `hagi --base-url http://127.0.0.1:39170 agent resource run dotnet-build --scope host --with domain-test -- dotnet test HagiCode.Libs.slnx -nodeReuse:false -p:UseSharedCompilation=false` (`run dotnet-build --scope host` alone for a build). `--scope host` is needed: the file's `project` scope does not exclude sessions of another HagiCode project. `--base-url` puts sessions from every HagiCode backend in one queue; keep it.

Tier markers, switch variables and filter expressions: `docs/testing-tiers.md`.

## Key Paths

- `src/HagiCode.Libs.Core/`: transport, process management, executable discovery (`Discovery/CliExecutableResolver.cs` shares validated, expiring resolutions through `CliResolutionCache`; not-found results are never cached; guide: `docs/agent-cli-discovery-guide.md`), session telemetry model (`Telemetry/`; guides: `docs/session-telemetry.md`, `docs/session-telemetry-capability-matrix.md`)
- `src/HagiCode.Libs.Prompts/`: Handlebars prompt catalog
- `src/HagiCode.Libs.Providers/`: provider abstractions (Claude Code, Codebuddy, Codex, Copilot, DeepAgents, Dsh, Antigravity, Grok Build, Hermes, Junie, Kimi, Kiro, OpenCode, Omp, Pi, QoderCli; one folder per provider, registered in `ProviderRegistry.cs`; each has a `src/HagiCode.Libs.<Provider>.Console` runner except Omp)
- `src/HagiCode.Libs.Skills/`: skills infrastructure and online API client
- `src/HagiCode.Libs.Git/`: provider-agnostic git wrapper over the `git` CLI (`IGitClient`, typed results and failure codes; `ProbeDirtyAsync` uses a single `git status` process; tests: `tests/HagiCode.Libs.Git.Tests/`, package guide: `src/HagiCode.Libs.Git/README.md`, backend guide: `docs/git-backend-integration-guide.md`)
- `src/HagiCode.Libs.Imaging/`: in-process AVIF conversion with bundled libvips native libraries (tests: `tests/HagiCode.Libs.Imaging.Tests/`, backend guide: `docs/avif-backend-integration-guide.md`)
- `src/HagiCode.Libs.ConsoleTesting/`: shared harness for the per-provider `*.Console` projects (tests: `tests/HagiCode.Libs.ConsoleTesting.Tests/`)
- `src/HagiCode.Libs.Providers/OpenCode/`, `.../Codex/AppServer/`: OpenCode (one `opencode acp` process per run over ACP; questions arrive as `elicitation/create` forms) and Codex app-server providers; both, like Claude Code, publish `agent_work_snapshot` messages for active child-agent work (`HagiCode.Libs.Core.AgentWork`; snapshot contract in `README.md`)
- `src/HagiCode.Libs.CiSetup.Console/`: installs and verifies agent CLIs for the CI discovery lanes (tests: `tests/HagiCode.Libs.CiSetup.Tests/`, usage in `docs/agent-cli-discovery-guide.md`)
- `global.json` pins the .NET SDK; `Directory.Packages.props` centrally manages NuGet package versions, so add or bump package versions there, not in individual `.csproj` files
- `tests/`: NUnit coverage for each project; shared test settings, packages and global usings are in `tests/Directory.Build.props`
- `tests/HagiCode.Libs.Providers.Tests/Fixtures/`: recorded CLI fixtures (Pi, Omp, Codex app-server, Claude Code steering, tool calls, recorded Grok ACP frames under `Fixtures/Grok/`; the Grok stdio tests use the scripted `tools/HagiCode.Libs.Grok.StdioFixture` process); the OpenCode stdio scenarios use the scripted `tools/HagiCode.Libs.OpenCode.StdioFixture` process; new fixture directories must be copied to the output in the `.csproj` (`CopyToOutputDirectory`)
- `docs/`: guides beyond the backend integration ones above: `testing-tiers.md`, `agent-cli-discovery-guide.md`, `skills-online-api-reference.md`, `dsh-acp-capability-probe.md`, `antigravity-feature-matrix.md`, `grok-feature-matrix.md`, `session-telemetry.md`, `session-telemetry-capability-matrix.md`, `pi-provider-notes.md`
- `.github/workflows/`: NuGet publish (`nuget-publish.yml`; runs on pushes to `main` and `v*.*.*` tags), release draft, the daily scheduled release publish (`release-publish-scheduled.yml`, which dispatches the NuGet publish), and cross-platform/integration lanes for Git, AVIF imaging, CLI discovery and online API; `scripts/git/` (timing aggregation) and `scripts/imaging/` (native layout check) support the Git and Imaging lanes
- `.gitea/workflows/sync-main.yml`: the NAS-side job that keeps GitHub's `main` following this repository's `main`; fast-forward only, never `--force` or `--mirror`, so GitHub-only branches, tags and releases are left alone

## Agent Guidelines

- Use `dotnet` CLI for all build and test operations.
- Keep library abstractions provider-agnostic; new provider implementations should extend existing base classes.
- Treat the solution file (`.slnx`) as the authoritative build entrypoint.
- If changing public API surfaces, update corresponding NUnit tests.
- CLI pinned versions live in `CliInstallRegistry` (`src/HagiCode.Libs.Core/Discovery/`). The install table in `README.md` must match it; `CliInstallRegistryTests` (`tests/HagiCode.Libs.Core.Tests/Discovery/`) fails when they differ.
- The Core and Providers test assemblies clear an inherited `NODE_OPTIONS` for the whole run (`AmbientNodeOptionsSetUpFixture` in each `tests/*/AmbientNodeOptionsSetUpFixture.cs`) and restore it afterwards, because launch tests assert the exact `NODE_OPTIONS` a child process gets. Keep this fixture; new tests that check launch environments must not depend on the developer's or CI runner's `NODE_OPTIONS`.
- `tests/HagiCode.Libs.Imaging.Tests` native tests fail when the bundled libvips runtime cannot load on the current machine. Check the runtime before treating that as a regression.

## References

- `README.md`
