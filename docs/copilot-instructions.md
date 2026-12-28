# Architecture Reference — Kaeo LLM Proxy

> The **rules** Copilot should follow live in [`.github/copilot-instructions.md`](../.github/copilot-instructions.md)
> (that is the file GitHub Copilot reads). This document is the **map of the codebase**: what the
> process actually is, where each responsibility lives, and which invariants to preserve when
> changing it. It was rewritten on 2026-12-27 against the .NET 11 / multi-project layout — earlier
> revisions described the original single-project tray app and were wrong in almost every detail.

## 1. What it is

An **Ollama-compatible front door** in front of anything that speaks OpenAI, Anthropic, Ollama or
llama.cpp. One executable exposes four listeners plus a desktop UI, and is extended at runtime by
operator-installed MCP modules.

It is *not* a single project any more, and it is *not* Windows-only: the headless host and the
container image run on Linux.

## 2. Solution layout

`Kaeo LLM Proxy.slnx` is the solution (XML solution format, not `.sln`) and lists **15 projects**.
`AssemblyName` contains spaces (`Kaeo LLM Proxy Core`); `RootNamespace` is dotted
(`Kaeo.LlmProxy.Core`). Expect paths with spaces everywhere.

| Project | TFM | Role |
|---|---|---|
| `Kaeo LLM Proxy Core` | `net11.0` | Models, DTOs, contracts. No dependencies on anything else in the solution. |
| `Kaeo LLM Proxy Infrastructure` | `net11.0` | `AppDatabase`, `DataLayout`, settings persistence, module system, logging. |
| `Kaeo LLM Proxy Services` | `net11.0` | `ProxyServer`, `OllamaProxyHandler`, model discovery, MCP server service. |
| `Kaeo LLM Proxy Web` | `net11.0` | `WebDashboardHost` (Kestrel) + `DashboardEndpoints.*` + `wwwroot`. |
| `Kaeo LLM Proxy` | `net11.0-windows10.0.22000.0` | WinForms tray host (`UseWindowsForms=true`). The desktop app. |
| `Kaeo LLM Proxy Headless` | `net11.0` | Same host without UI; the container entry point. |
| `Kaeo VS Extension.Core` | `netstandard2.0` | Shared code for the VS extension. |
| `Kaeo VS Extension` | `net48` | The VSIX. |
| `Kaeo LLM Proxy Module *` (6) | `net11.0;net11.0-windows10.0.22000.0` | Chat Interface, Code Vector Store, SSH, TeamCity, Web Browsing, Web Search. |
| `Kaeo LLM Proxy.Tests` | `net11.0-windows10.0.22000.0` | xUnit. Mirrors the source areas in folders. |

### Layering rules

- `Core` depends on nothing in the solution. `Infrastructure` → `Core`. `Services` → `Core`,
  `Infrastructure`. `Web` → `Core`, `Infrastructure`, `Services`.
- **`Services` must never reference `Web`.** `ProxyHostController` (Services) cannot see the
  dashboard, so host construction crosses through the `RegisterHostFactory` seam
  (`TrayApplicationContext.cs`, `Headless/Program.cs`). Keep that seam when adding a host.
- Modules reference `Core` and `Infrastructure` with `ExcludeAssets="runtime;native"` and reuse host
  services through `ModuleContext`. `ModuleBuild.targets` strips host assemblies out of module
  output — do not let a module ship a second copy of a host assembly.
- Almost everything is `internal sealed`, with `InternalsVisibleTo` used liberally. The **only**
  stable public surface is `Core/Modules/` — that is the module contract. Treat anything else as
  free to change.

## 3. Process topology

One host process, four listeners:

| Listener | Default port | Owner |
|---|---|---|
| Ollama-compatible proxy | `11434` | `Services/Proxy/ProxyServer.cs` |
| Web dashboard + REST API | `11435` | `Web/WebDashboardHost.cs` |
| MCP server | `8388` | `Services/Mcp/McpServerHost.cs` |
| WinForms UI | — | `UI/MainForm.cs` (tray host only) |

`GetEffectivePort` defines the fallback: a dashboard port of `0` means *proxy port + 1*.

**Shutdown order matters** (services are torn down in reverse dependency order):
`WebDashboard` → `ModelDiscovery` → `McpServer` → `ModuleHost` → `ProxyServer`.

## 4. Request path

`ProxyServer` is an `HttpListener` loop guarded by a `SemaphoreSlim` (default 64 concurrent; a
request that cannot enter within 5s gets `503`). Everything else lives in
`Services/Proxy/OllamaProxyHandler*.cs`, split into partials by concern:

`OllamaApi.cs` (Ollama verbs) · `ApiTranslation.cs` (OpenAI/Anthropic verbs) · `Passthrough.cs` ·
`Discovery.cs` · `Compaction.cs` · `Streaming.cs`.

- `ResolveUpstream` / **`ResolveMapping`** are the routing authority. `ResolveMapping` is shared by
  internal callers, so per-request gates sit *beside* it (`EnsureClientModelAccess`) rather than
  inside it — follow that pattern for any new gate.
- `UpstreamType { LlamaCpp = 0, OpenAI = 1, Ollama = 2, Anthropic = 3 }`.
- Ollama streams **NDJSON**, upstreams stream **SSE**; the handler translates both directions and
  must not emit a UTF-8 BOM.
- Failure vocabulary: `ModelResolutionException` → `404 model_not_found`,
  `ModelAccessDeniedException` → `403 model_access_denied`. Both are rendered in the Ollama *and*
  OpenAI error shapes; keep the two in step.

## 5. Persistence

`Infrastructure/Data/AppDatabase.cs` owns a single SQLite file in WAL mode. Open is attempted three
times; on failure the app runs **degraded in memory** (`IsDegraded`) rather than refusing to start.

`DataLayout` fixes the on-disk root: `{BaseDirectory}/Data`, overridden by `KAEO_DATA_DIRECTORY`.

- `SettingsPath` = `{root}/settings.jsonc` (JSON with comments)
- `DatabasePath` = `{root}/Database/kaeo_llm_proxy.db`

Tables: `requests`, `mcp_requests`, `non_proxied_requests`, `web_requests`, `exceptions`,
`sse_keep_alive`, `system_logs`, `model_mappings`, `credentials`, `instruction_sets`,
`runtime_settings` (single row, `id = 'current'`), `mcp_server_settings`, `proxy_users`,
`proxy_api_keys`, `module_registry`, `schema_migrations`.

**`LoadRuntimeSettings` and the mapping reader use positional ordinals.** New columns must be
appended last in both `CREATE TABLE` and the `SELECT`, and need a matching entry in the migration
list. Inserting a column in the middle silently shifts every later field.

Because `AllowMultipleInstances` is a supported setting, any file or database access must treat a
sharing violation as normal: catch `IOException` / `UnauthorizedAccessException`, log a warning,
degrade. Never let it reach an unhandled crash.

## 6. Web dashboard

`WebDashboardHost` runs Kestrel and serves `wwwroot` plus the REST API. JSON is camelCase with
`JsonIgnoreCondition.WhenWritingNull`.

- Auth: cookie `.KaeoDashboard.Session`, HttpOnly, `SameSite=Strict`, 8h sliding.
- Failures are `401` / `403` **JSON**, never a redirect — the SPA owns navigation.
- Rate limit `dashboard-login` = 5/min.
- `DashboardEndpoints.MapAll` (`DashboardEndpoints.cs`) is the single registration point; each area
  has its own partial (`DashboardEndpoints.Modules.cs`, `.Mappings.cs`, `.Settings.cs`, …).
- `BuildAlerts` is the **single definition of "something is failing"**. The page-wide `#alert-bar`
  and the status cards both read the `alerts` node it produces; add new failure kinds there so the
  two can never disagree.
- The Settings tab is generated from `SETTINGS_SCHEMA` in `wwwroot/js/app.js` — adding a field
  there yields the input, the save payload and the reload for free.

## 7. MCP server

`McpServerService` + `McpServerHost` (its own `HttpListener`). `/mcp` is also served at `/`, plus
`/health`, `/openapi/v1/openapi.json` and `/scalar`. Built on `ModelContextProtocol` 2.4.1,
authenticated with a **proxy API key** as a bearer token, with a DNS-rebinding guard on the Host
header.

Modules contribute MCP tools at load time. `WebSearchTools.cs`, `SshTools.cs` and
`CodeVectorTools.cs` are the reference standard for a tool surface.

## 8. The module system

A module is a **plugin the operator installs**. Until it is uploaded or seeded, the proxy must not
know it exists. See `.github/copilot-instructions.md` for the hard rules; the mechanics are:

- **Contract**: `Core/Modules/IKaeoModule` + `ModuleContext`. `ModuleHost` loads, registers and
  disposes modules; each registry row records `LastError` so a broken module is *unavailable*, never
  fatal. `ModuleLoadDiagnostics` converts `FileNotFoundException` / `TypeLoadException` /
  `BadImageFormatException` / `MissingMethodException` into an operator-facing headline that names
  the module and says which side is stale.
- **Settings page**: `IModuleSettingsSchema` describes the page declaratively (`ModuleField.*`
  factories) and the dashboard's shared `FORM` renderer draws it, so a module ships no markup and
  every module's page behaves identically. `IModuleSettingsActions` runs the buttons the schema
  declares via `POST /api/modules/{id}/config/action`. A record-bound action names the list it acts
  on (`RecordListPath`); `.MultipleRecords()` turns that picker into a tick-list and delivers every
  ticked key, and `.AskFor(prompt, default)` adds a free-text box whose contents arrive as the
  action's parameter. Both land on the three-argument `RunAction`, which has a **default interface
  implementation** folding down onto the two-argument form — so modules written before it existed
  keep working, and only a module that needs the whole set overrides it. `DashboardEndpoints.SerializeSchema`
  is the wire contract; keep it and `wwwroot/js/app.js` in step.
- **Package**: `.kaeomod` (a ZIP containing `manifest.json`, optional `manifest.sig`, and the
  payload). `ModulePackageReader` verifies the manifest and hashes; `ModulePackageWriter` produces
  them. Packages are **framework-dependent** — module code and third-party dependencies, never the
  .NET runtime. A plain `.zip` is not recognised.
- **Extraction root is the database's directory**: `{data}/Modules/{manifest.id}/{version}`.
- **Identity duality**: the registry stores the *live module's* `module.Id` (e.g. `kaeo.websearch`),
  while the extraction folder is named from the *manifest* id (e.g. `web-search-test`). The
  duplicate guard in `ModuleHost.ImportAsync` compares registry ids case-insensitively.
- **Discovery**: `ModuleDirectoryScanner.Discover(root, maxDepth = 3)` walks the configured folder up
  to three levels below the root and recognises a module directory by (1) a `manifest.json` whose
  `EntryAssembly` resolves inside that directory (zip-slip guarded), (2) a
  `System.Reflection.Metadata` `PEReader` probe that finds a concrete type implementing
  `IKaeoModule` **without loading or executing anything**, or (3) the legacy `<folderName>.dll`
  convention. A recognised directory is not descended into; reparse points are skipped.
- **Where the folder comes from**: `RuntimeSettings.ModuleDirectory` (Settings → Modules in both
  GUIs), falling back to `KAEO_MODULE_SEED_DIRECTORY`. `ModuleSeeder.SeedAsync` runs the scan at
  startup for both hosts and again on `POST /api/modules/scan`.
- **Re-scanning must be idempotent**: `ModulePackageReader.Extract` skips any entry whose on-disk
  copy already matches its manifest SHA-256, because a loaded module DLL is locked on Windows and
  cannot be overwritten.
- **A clean host build carries no modules.** `CopyModulesToHost` defaults to `false` in
  `Kaeo LLM Proxy.csproj`; `KAEO_DEV_COPY_MODULES=1` / `CopyModulesToHost=true` opts back in for a
  local debug loop. Verified: `dotnet publish` of the host produces no `Modules/` folder and zero
  module assemblies.

## 9. Build and CI

- `global.json` pins SDK `11.0.100`, `rollForward: latestFeature`, `allowPrerelease: false`.
- Central Package Management via `Directory.Packages.props`, with `NuGetAudit=all`. **Never** put a
  `Version=` on a `PackageReference` in a `.csproj`.
- Version is `1.0.0.<KaeoBuildNumber>`, resolved from `/p:KaeoBuildNumber` → `KAEO_BUILD_NUMBER` →
  TeamCity `BUILD_NUMBER` → days since 2024-01-01.
- **TeamCity is the only build and deploy channel.** There are no GitHub Actions. CI is
  `dotnet restore "Kaeo LLM Proxy.slnx"` → `ci/steps/build.ps1 -BuildNumber %build.counter%` →
  `dotnet test … -c Release --no-build`.
- `.teamcity/settings.kts` (`version = "2026.03"`) defines `Build`, `Build (Linux)`,
  `Container Image`, and a `Modules` subproject with one `ModuleBuild` configuration per module.
  **Versioned settings are disabled**, so the `.kts` in the repo is *not* the source of truth — the
  server's UI is. Changing the `.kts` alone does not change what TeamCity runs.
- `src/Kaeo VS Extension/BuildInfo.cs` is re-stamped by every build. Revert it
  (`git checkout HEAD -- "src/Kaeo VS Extension/BuildInfo.cs"`) before committing.

## 10. Tests

`src/Kaeo LLM Proxy.Tests`, xUnit, organised into area folders that mirror the source
(`Modules/`, `Web/`, `Schema/`, `Proxy/`, …).

- `[Collection("AppLogger")]` is required on anything touching the static logger.
- `[Collection("ProcessEnvironment")]` for anything touching environment variables.
- `EnvironmentSettings` values are `static readonly` — tests cannot mutate them with
  `Environment.SetEnvironmentVariable`; they can only assert precedence.
- Web tests use `DashboardTestSession` (`SeedAdmin`, `CreateClient(host.Url!, useCookies: true)`,
  `SignInAdminAsync`) and dispose host → controller → database.
- Give any test that writes a database its **own data directory**. Module packages extract relative
  to the database's directory, so two tests sharing `%TEMP%` silently share `%TEMP%/Modules/…`.
- `api(method, path, body, opts)` in `app.js` returns a native Promise — there is no `.always`;
  handle rejection with `.then(onOk, onErr)`.

## 11. Posture

**Degrade, never crash.** The database may be unavailable, another instance may hold a file, a
module may be built against a stale host, an upstream may be down. In every case the proxy starts,
answers, and says what is broken — in the MCP activity log and on the dashboard alert bar — instead
of disappearing.

## 12. Stale artefacts (do not trust, do not edit)

- `src/Kaeo LLM Proxy VS Extension.Core/` — `obj/` only; the real project is
  `src/Kaeo VS Extension.Core/`.
- `kaeo_llm_proxy.db*` in the repository root — a stray from before `DataLayout`.
- `PLAN-*.md` in the root — superseded by `docs/Plans/`.
- `docs/copilot-sdk/` — vendored SDK documentation, not this project.
- `src/Kaeo LLM Proxy/bin/**/Modules/` — leftover from before modules were unbundled; a clean
  publish does not create it.
