# Plan: Debian container image + publish to git.kaeo.us

> **Status: implemented.** The .NET 11 upgrade landed, the application
> prerequisites landed, and the image builds and passes a real smoke test
> (`debian:trixie-slim` + `dotnet-install.sh`, 405 MB, four modules seeded,
> clean SIGTERM). `ci/steps/image.sh`, `smoke.sh` and `publish-image.sh` plus a
> `Container Image` TeamCity configuration in `scripts/setup-teamcity.ps1`
> complete the pipeline.
>
> This document is kept as the design record. For day-to-day use see
> [CONTAINER.md](CONTAINER.md); for the CI wiring and the gotchas found on the
> way see [TEAMCITY-CI.md](TEAMCITY-CI.md).

## Goal

Ship `Kaeo LLM Proxy Headless` as a Debian-based container image, built by the
existing TeamCity server at `https://teamcity.kaeo.us`, and publish it to the
Gitea container registry that already hosts the Amethyst image:

```
git push ──▶ TeamCity ──▶ image ─▶ smoke ─▶ push to git.kaeo.us
                                        └──▶ (nothing else — you deploy by hand)
```

The image is a first-class deployment target: `docker run` with one volume and
two published ports gives you the proxy, the MCP server, and the full web
dashboard, including a browser-driven first-run admin setup.

CI stops at the registry. There is no webhook, no auto-restart, no stack that
re-pulls `latest` while you are not looking — upgrading a running instance stays
a decision you make.

## Locked decisions

| | |
|---|---|
| Image path | `git.kaeo.us/robnchad/kaeo-llm-proxy` (same Gitea org as Amethyst) |
| Build location | Existing `teamcity.kaeo.us` Linux agents; extend the agent image with podman + the host socket mount, as Amethyst did |
| Modules | Bake the four portable module outputs into the image and auto-register them on first run |
| First run | Create the admin username + password in the web GUI on first start. Must not change the Windows experience |
| Runtime | **.NET 11** — the solution was moved from `net10.0` to `net11.0` first, so the image is built against 11 |
| Base image | **`debian:trixie-slim`** with the ASP.NET Core runtime installed by `dotnet-install.sh`. Microsoft ships no Debian image for 10 or 11 — see §1 |
| Patching | Rebuild on code change only. No scheduled image builds, so a runtime security patch arrives with the next code change |
| Persistence | One volume at **`/data`** holds everything the app writes. Nothing else persists |
| Deployment | **No automated deploy.** CI publishes the image and stops; pulling and restarting is a deliberate manual act |

## Where things stand today

`docs/TEAMCITY-CI.md` describes the current pipeline, provisioned idempotently by
`scripts/setup-teamcity.ps1`:

- **`Build`** (`KaeoLlmProxy_Build`) — Windows agent: build, test, publish
  (win-x64 self-contained tray + headless, plus a cross-published
  framework-dependent `linux-x64` headless tar.gz), stage to
  `\\WIN25-SERVER\TeamCity Build Output`.
- **`Build (Linux)`** (`KaeoLlmProxy_BuildLinux`) — Linux agent: compile-only
  check of the headless host and the portable `net10.0` module flavors via
  `ci/steps/linux-build.sh`.

There is no container tooling in this repository: no `Dockerfile`, no
`.dockerignore`, no compose file, no registry step.

The reference implementation is `E:\GitRepos\AmethystLibrary`, which has
`Dockerfile`, `.dockerignore`, `entrypoint.sh`, `docker-compose.yml`,
`compose.example.yaml`, `ci/teamcity.yml`, `ci/agent/Dockerfile`, and
`ci/steps/{test,image,smoke,publish,deploy}.sh`. Its patterns carry over
directly; its specifics do not.

## Constraints that shape the design

These are the facts that make this more than "copy the Amethyst files". Each was
verified in the source.

**1. The app has no environment-variable configuration at all.**
Settings are a hand-rolled JSONC file at
`{AppContext.BaseDirectory}/Data/settings.jsonc` — a `static readonly` field,
not overridable by env var or command line
([AppSettings.cs:1268](../src/Kaeo LLM Proxy Core/Models/AppSettings.cs)).
There is no `appsettings.json` anywhere in the repo and no `IConfiguration`
binding. `ASPNETCORE_URLS` is ignored: Kestrel is bound explicitly in
`WebDashboardHost.ConfigureListen`
([WebDashboardHost.cs:263](../src/Kaeo LLM Proxy Web/WebDashboardHost.cs)).
The only env var the app reads is `KAEO_SECURITY_PASSPHRASE`.

Consequence: a container started with default settings binds **`localhost`** and
is unreachable from outside the container. This must be solved, not documented
around.

**2. First-run admin setup is loopback-only.**
`POST /api/auth/setup` returns 403 unless
`DashboardAuth.IsRequestLoopback(context)`
([DashboardEndpoints.Authentication.cs:41](../src/Kaeo LLM Proxy Web/DashboardEndpoints.Authentication.cs)).
A browser reaching the container through the docker bridge presents the bridge
gateway IP, which is not loopback — so the setup screen the user wants cannot be
used as-is.

**3. The host never auto-imports modules.**
`ModuleHost` states it plainly: modules are "persisted in the `module_registry`
table; the host never scans directories or auto-imports assemblies"
([ModuleHost.cs:11](../src/Kaeo LLM Proxy Infrastructure/Modules/ModuleHost.cs)).
Auto-registration is a new feature, not a config flag.

Good news on feasibility: `ModuleLoadPolicy` defaults to `AllowUnsigned`, so a
loose unsigned DLL passes `CheckLooseAssembly`
([ModulePackageLoader.cs:50](../src/Kaeo LLM Proxy Infrastructure/Modules/Packaging/ModulePackageLoader.cs)),
and `ModuleBuild.targets` strips `Kaeo LLM Proxy Core` / `Infrastructure` from
module output, so baked module folders carry no duplicate host assemblies.

**4. All state is pinned to the app directory — today.**
`Data/settings.jsonc`, `Data/Database/kaeo_llm_proxy.db` (WAL mode, so `-wal`
and `-shm` sidecars appear), and `Data/logs/` are all resolved from
`AppContext.BaseDirectory`. The app *writes* the annotated default settings
template on first run, so wherever it looks must be writable. A read-only root
filesystem does not crash — `AppDatabase` degrades to a private in-memory
database after three failed retries, which is worse than crashing because state
silently vanishes.

Mounting the volume at `/app/Data` would work but is ugly: it forces the app
directory itself to be writable, and a stray rebuild silently bakes state into
the image. The plan therefore adds a `KAEO_DATA_DIRECTORY` resolver (§3a) so the
single volume is **`/data`** and `/app` stays read-only for the app user.

The one thing that does *not* move is the settings file's own discovery — that
is precisely why the resolver reads the environment rather than the file.

**5. Ports and health.**
Proxy listens on `ListenPort` (default **11434**), dashboard on
`WebDashboard.Port` or proxy port + 1 (default **11435**). Unauthenticated
probes that work for a container healthcheck:

- proxy `GET /` → 200, exempt from the API-key gate
  ([OllamaProxyHandler.cs:1832](../src/Kaeo LLM Proxy Services/Proxy/OllamaProxyHandler.cs))
- proxy `GET /api/version` → 200
- dashboard `GET /api/auth/status` → 200 JSON with `setupRequired`
  (auth endpoints bypass the `/api/**` gate via
  `DashboardAuth.IsAuthenticationEndpoint`)

Dashboard `/api/status` is *not* a safe liveness probe — it is auth-gated for
non-GET and reflects polling semantics rather than process health.

**6. Shutdown is already container-correct.**
`WaitForShutdownAsync` registers `PosixSignalRegistration` for SIGTERM and
SIGINT and drains in-flight requests
([Program.cs:122](../src/Kaeo LLM Proxy Headless/Program.cs)). `docker stop`
works, provided the entrypoint `exec`s the app so PID 1 receives the signal.

**7. Versioning already understands CI.**
`Directory.Build.props` takes the build number from `/p:KaeoBuildNumber=`, then
`KAEO_BUILD_NUMBER`, then TeamCity's `BUILD_NUMBER`. Unlike Amethyst — which
`sed`s the version into `appsettings.json` — this project needs only the env var
passed into the build stage. No file stamping.

**8. The test suite cannot run in the Linux image build.**
`Kaeo LLM Proxy.Tests` targets `net10.0-windows10.0.22000.0` with
`UseWindowsForms` and references the WinForms tray app. Unit tests stay on the
Windows configuration; the container configuration gets a runtime smoke test
instead.

**9. Assembly names contain spaces.**
The entrypoint is `dotnet "Kaeo LLM Proxy Headless.dll"`. Every Dockerfile
`COPY`/`RUN` and shell step must quote paths.

## Design

### 1. Image layout

**Microsoft does not publish a Debian image for .NET 10 or 11.** Verified against the
registry rather than assumed:

| Tag | Resolves to |
|---|---|
| `aspnet:10.0` | manifest digest identical to `10.0-noble` → Ubuntu 24.04 |
| `aspnet:11.0` | manifest digest identical to `11.0-resolute` → Ubuntu 26.04 |
| `11.*` Debian | none. Families are default, `alpine`, `resolute` |
| `10.*` Debian | `trixie-slim` in previews only; gone at GA |
| `9.0-bookworm-slim` | exists — Debian support in the image set ended after .NET 9 |

Debian is still a fully supported .NET *operating system* (Microsoft documents
`linux-debian` dependencies and `dotnet-install.sh` as the automation path), it just
has no container image. So the runtime stage builds one:

```
mcr.microsoft.com/dotnet/sdk:11.0     (build — OS irrelevant, managed output only)
debian:trixie-slim                    (runtime)
  + dotnet-install.sh --runtime aspnet --channel 11.0
  + curl, ca-certificates, libicu
```

`--channel 11.0` resolves to the newest patch at build time, so no version is
hand-tracked; with rebuild-on-code-change only, that is what keeps the runtime
current. The ASP.NET runtime (not just `dotnet`) is required because
`Kaeo LLM Proxy Web` uses `FrameworkReference Microsoft.AspNetCore.App`.

Two costs, accepted deliberately:

- **Runtime patching is ours.** With no scheduled rebuilds, a .NET security fix
  reaches the image only when the next code change rebuilds it. Fine for a
  self-administered box; it should be stated in `docs/CONTAINER.md` rather than
  discovered later.
- **ICU must be installed explicitly.** The slim base has none and the app is not
  invariant-globalization. Pin the package name deliberately — hard-coding
  `libicu76` breaks the day Debian bumps the soname; resolve it at build time or
  install `libicu-dev`.

Alpine was considered and rejected: this app carries `SQLitePCLRaw`, `sqlite-vec`,
`LibGit2Sharp` and `OnnxRuntime` as native assets, and musl is where that class of
library produces `dlopen` failures. The Code Vector Store module would be the first
casualty.

Framework-dependent, matching the existing `linux-x64` CI artifact.

Build stage, in cache-friendly order:

1. `COPY Directory.Build.props Directory.Packages.props ./` and
   `COPY src/Version.props src/ModuleBuild.targets src/`
2. `COPY src/ src/` — the portable graph is 5 projects for the host and 4 for
   the modules, but the folder names contain spaces, so a per-csproj restore
   cache layer costs more readability than it saves. Restore is one `RUN`.
3. `ARG BUILD_NUMBER` / `ENV KAEO_BUILD_NUMBER=$BUILD_NUMBER`, then
   `dotnet publish "src/Kaeo LLM Proxy Headless/Kaeo LLM Proxy Headless.csproj" -c Release -r linux-x64 --self-contained false -o /publish/app`
4. Publish each module with **both** `-f net11.0` and `-p:TargetFrameworks=net11.0`.
   Verified on this tree: `-p:TargetFrameworks=net11.0` alone is what
   `ci/steps/linux-build.sh` needs for *build*, but for *publish* it fails with
   `NETSDK1129` ("the 'Publish' target is not supported without specifying a target
   framework"), while `-f` alone restricts only the build and lets restore evaluate
   the Windows flavor, failing on Linux with `NETSDK1100`. Supplying both satisfies
   restore and the Publish target. Add `-p:PackModuleOnBuild=false` to skip
   `.kaeomod` generation inside the image build (loose DLLs are what gets baked).
   Each module goes to `/publish/modules/<AssemblyName>/` so its private
   dependencies stay isolated in its own load context. Verified output for the SSH
   module: its own `Renci.SshNet.dll` and `BouncyCastle.Cryptography.dll` present,
   `Kaeo LLM Proxy Core.dll` and `Kaeo LLM Proxy Infrastructure.dll` correctly
   absent — `ModuleBuild.targets` strips them, so baked modules carry no duplicate
   host assemblies.

Runtime stage:

- `apt-get install -y --no-install-recommends curl ca-certificates` — `curl`
  only, for the healthcheck; the slim image has none.
- `COPY --from=build /publish/app ./` and `/publish/modules ./modules`
- `mkdir -p /data && chown -R $APP_UID:$APP_UID /data` — only `/data` is
  writable; `/app` and `/app/modules` stay root-owned, which is the shape a
  container should have and is what makes a read-only app directory safe
- `USER $APP_UID`
- `EXPOSE 11434 11435`, `VOLUME ["/data"]`
- `ENV DOTNET_EnableDiagnostics=0 KAEO_DATA_DIRECTORY=/data` plus the other
  `KAEO_*` defaults below
- `HEALTHCHECK` against `http://127.0.0.1:11434/`
- `ENTRYPOINT ["/app/entrypoint.sh"]`
- `LABEL` block for the Gitea package page (title, description, source,
  documentation, and the compose essentials as labels) — Amethyst does this and
  it is what makes the Gitea package page usable.

`org.opencontainers.image.source` points at
`https://github.com/Kaeo84/Kaeo-LLM-Proxy` (the source remote), while the image
publishes to `git.kaeo.us` — those are deliberately different hosts.

### 2. `.dockerignore`

The repo root carries `bin/`, `obj/`, `artifacts/`, `_gsdata_/`,
`session-state/`, `kaeo_llm_proxy.db*`, two HTML reports at the root, and four
stray `PLAN-*.md` files. Without a `.dockerignore` the build context is hundreds
of megabytes and stale Windows `obj/project.assets.json` files leak into the
Linux restore. Ignore: `.git`, `.vs`, `.github`, `.mcp`, `_gsdata_`,
`session-state`, `artifacts`, `docs`, `scripts`, `**/bin`, `**/obj`, `*.db*`,
`*.html`, `*.md`, `Dockerfile`, `.dockerignore`, `docker-compose*.yml`.

### 3. Container settings bootstrap

Two seams, both in Core, both completely inert when the variables are absent.

**3a. A data-root resolver.** `KAEO_DATA_DIRECTORY` has to be honoured by the
settings file path *itself*, which is the chicken-and-egg problem here: the
settings file is the thing that would normally carry configuration, so it cannot
also be what tells the app where to look. Solve it with a small static resolver
in Core that reads only the environment:

```csharp
internal static class DataLayout
{
    // {AppDir}/Data when unset, so portable deployment is unchanged.
    public static string Root { get; } = Resolve();

    private static string Resolve()
    {
        string? configured = Environment.GetEnvironmentVariable("KAEO_DATA_DIRECTORY");
        return string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data")
            : Path.GetFullPath(configured);
    }

    public static string SettingsPath => Path.Combine(Root, "settings.jsonc");
    public static string LogDirectory  => Path.Combine(Root, "logs");
    public static string DatabasePath  => Path.Combine(Root, "Database", "kaeo_llm_proxy.db");
}
```

Four call sites hard-code `BaseDirectory/Data` today and become one-liners
against the resolver:

| Site | Today | Becomes |
|---|---|---|
| `AppSettings._settingsPath` (AppSettings.cs:1268) | `BaseDirectory/Data/settings.jsonc` | `DataLayout.SettingsPath` |
| `LoggingSettings.LogDirectory` default (:1170) | `BaseDirectory/Data/logs` | `DataLayout.LogDirectory` |
| `GetApplicationDatabasePath()` fallback (:1178) | `BaseDirectory/Data/Database/kaeo_llm_proxy.db` | `DataLayout.DatabasePath` |
| `Program._crashLogDirectory` initial (Program.cs:26) | `AppContext.BaseDirectory` | `DataLayout.LogDirectory` |

`_settingsPath` is private to `AppSettings` and referenced in twelve places, all
inside that one file — including the mutex name derived from its SHA-256
(:1889), which correctly becomes a per-data-root lock once the path moves. The
last row is container-specific: `/app` is root-owned, so the bootstrap crash
logger must not aim at `AppContext.BaseDirectory` before settings load.

Module storage follows for free. `ModuleHost` roots its package loader at
`Path.GetDirectoryName(database.DatabasePath)`
([ModuleHost.cs:93](../src/Kaeo LLM Proxy Infrastructure/Modules/ModuleHost.cs)),
so operator-imported packages extract under `/data` and persist with no second
volume.

**3b. Value overrides.** A narrow env-var seam rather than `sed`-patching JSONC —
roughly thirty lines applied at the end of `AppSettings.Load()`:

| Variable | Overrides | Image default |
|---|---|---|
| `KAEO_DATA_DIRECTORY` | the whole data root (§3a) | `/data` |
| `KAEO_LISTEN_ADDRESS` | `ListenAddress` | `0.0.0.0` |
| `KAEO_LISTEN_PORT` | `ListenPort` | `11434` |
| `KAEO_DASHBOARD_LISTEN_ADDRESS` | `WebDashboard.ListenAddress` | falls back to `KAEO_LISTEN_ADDRESS` |
| `KAEO_DASHBOARD_PORT` | `WebDashboard.Port` | `0` (= proxy port + 1) |
| `KAEO_REQUIRE_LOGIN` | `WebDashboard.RequireLogin` | `true` |
| `KAEO_ALLOW_REMOTE_FIRST_RUN_SETUP` | see §4 | unset (= auto-detect) |
| `KAEO_MODULE_SEED_DIRECTORY` | see §5 | `/app/modules` |

Semantics to hold and document:

- Overrides apply **after** deserialization and are never written back, so
  `settings.jsonc` stays an honest file and the dashboard keeps working
  unchanged.
- **Environment wins on every start.** If an operator changes the dashboard
  port in the UI while `KAEO_DASHBOARD_PORT` is set, the UI value is persisted
  and then overridden at next launch. The dashboard's Settings tab should show
  the effective value; note this in the docs.
- Nothing is applied when the variables are absent, so **Windows and bare
  Linux/macOS behaviour is byte-for-byte unchanged**.
- `KAEO_REQUIRE_LOGIN` defaults to `true` and the override exists only for
  locked-down private networks; document it as a security-relevant switch.

### 4. First-run admin setup from the browser

Replace the loopback check at
[DashboardEndpoints.Authentication.cs:41](../src/Kaeo LLM Proxy Web/DashboardEndpoints.Authentication.cs)
with a policy helper, `DashboardAuth.IsFirstRunSetupAllowed(context)`:

```
loopback  OR  remote setup permitted
```

`remote setup permitted` resolves as: `KAEO_ALLOW_REMOTE_FIRST_RUN_SETUP` if
explicitly set, otherwise container auto-detection —
`DOTNET_RUNNING_IN_CONTAINER=true` (set by every `mcr.microsoft.com/dotnet/*`
image) or the presence of `/.dockerenv`.

Why this is safe enough:

- The endpoint already returns **409** once any dashboard login exists, so the
  exposed window closes the moment the admin is created.
- Password policy (12–1024 chars) and the `dashboard-login` rate limit already
  apply.
- On Windows none of the triggers exist, so behaviour is untouched — matching
  the requirement that this not affect the Windows GUI.

Also: log a warning at startup when remote first-run setup is permitted and no
login exists yet, and reword the 403 message, which currently tells people to
"use the Windows app's Users tab" — unhelpful in a container.

### 5. Module seeding

New `ModuleSeeder` in `Kaeo LLM Proxy Infrastructure/Modules`, called from the
headless host after `moduleHost.LoadRegisteredModules()` and **before**
`ProxyHostController.StartAsync()`, so module MCP tools are registered for the
first client connection.

Behaviour when `KAEO_MODULE_SEED_DIRECTORY` is set and the directory exists:

- Enumerate immediate subdirectories; treat each containing a
  `<name>.kaeomod` or `<name>.dll` as a candidate.
- Skip silently when the path is already registered
  (`FindModuleRegistryByPath`) or the module id already exists — this is what
  makes restarts idempotent, since `module_registry` lives in the volume.
- `await moduleHost.ImportAsync(path)` per candidate, each in its own
  `try/catch`; log and continue. A module that fails to load must never stop
  the proxy from starting.
- Do nothing at all when the variable is unset, so Windows and manual Linux
  deployments are unaffected.

The registry stores the **absolute path** of a loose assembly, so the baked
location must be stable across restarts — `/app/modules/<AssemblyName>/` inside
the image satisfies that. If someone later rebuilds the image with modules moved
to a new path, existing volumes hold stale registry rows; `ImportAsync` throws
`FileNotFoundException` on reload and the Modules tab shows the error. Note this
in the docs.

Two module locations, two lifetimes, one volume:

- **Baked modules** at `/app/modules` ship read-only inside the image and need
  no persistence — rebuilding the image is how they upgrade.
- **Operator modules** imported from the Modules tab extract under the data root
  (beside the database, per §3a) and so persist in `/data`. This is the route
  someone takes to add an MCP module the image does not carry.

Both are rows in the same `module_registry` table, which is itself in `/data`,
so the single volume covers registration *and* payload for imported modules.

### 6. `entrypoint.sh`

Thin, and it must `exec`:

```sh
#!/bin/sh
set -e
mkdir -p /data
exec dotnet "Kaeo LLM Proxy Headless.dll" "$@"
```

No settings generation — the app writes its own annotated template on first run,
and the env seam handles the container-specific values. Keeping the entrypoint
this small is what avoids the fragile-JSON-rewriting trap.

### 7. TeamCity pipeline

A third build configuration in the existing `KaeoLlmProxy` project:
**`Container Image`** (`KaeoLlmProxy_ContainerImage`).

Parameters (project scope; secrets typed as **password**):

| Name | Value |
|---|---|
| `env.REGISTRY` | `git.kaeo.us` |
| `env.IMAGE` | `git.kaeo.us/robnchad/kaeo-llm-proxy` |
| `env.REGISTRY_USER` | `Chad` |
| `env.REGISTRY_TOKEN` | Gitea token with **package:write** scope (password) |

Steps, each a *Command line* runner with a custom script:

| # | Step | Script |
|---|---|---|
| 1 | Image | `bash ci/steps/image.sh` |
| 2 | Smoke | `bash ci/steps/smoke.sh` |
| 3 | Publish | `bash ci/steps/publish-image.sh` |

That is the whole configuration. There is deliberately **no fourth step**: no
Portainer webhook, no `PORTAINER_WEBHOOK` parameter, nothing that restarts a
running stack. Publishing to the registry is where automation ends and you take
over.

Build number pattern `1.0.0.%build.counter%`, matching the other two
configurations. `image.sh` passes `--build-arg BUILD_NUMBER=%build.number%` so
the assemblies inside the image carry the same version as the Windows build, and
tags the image `$BUILD_NUMBER` and `latest`.

**Triggering**: a *finish-build* trigger on `Build (Linux)` rather than a VCS
trigger, so a compile break never produces a pushed image. Keep a manual run
option available.

**Agent requirements**: OS starts with `Linux`, plus a `container=podman` agent
capability property so the configuration never lands on an agent without a
working container runtime.

**Agent image**: add `ci/agent/Dockerfile` and `ci/agent/compose.yml` modelled
on Amethyst's — `jetbrains/teamcity-agent` plus `podman`, the host
`/var/run/podman/podman.sock` mount, and `CONTAINER_HOST=unix:///var/run/podman/podman.sock`.
The existing shared agent likely already has podman and the socket; the delta is
the `container=podman` capability property and confirming the socket is
reachable. Document both paths.

**Naming note**: `ci/steps/publish.ps1` already exists for the Windows
artifacts, so the container push step is `publish-image.sh`.

### 8. Smoke step

`ci/steps/smoke.sh` runs the freshly built image and proves it actually serves:

1. `run -d` with a random host port mapped to 11434 and 11435, default env.
2. Poll `GET /` on the proxy port until 200 (30 attempts, 1s apart).
3. Assert `GET /api/auth/status` returns JSON containing `setupRequired`.
4. Assert the container is still running afterwards (`container inspect` state),
   catching a crash-on-start that a fast probe could race past.
5. `trap` removes the container on any exit path.

Reachability from a containerised agent to a published host port is the fragile
part. Reuse Amethyst's approach verbatim: probe an optional `SMOKE_BASE_URL`
override, then `host.containers.internal`, then the default gateway parsed out
of `/proc/net/route`, then `localhost` — using bash `/dev/tcp` builtins, because
the agent image has no guaranteed `curl` and `pipefail` turns a missing `ip`
into a silent failure.

Do **not** assert the version via `/api/version`: the proxy returns a hard-coded
`{"version":"0.1.0"}` there
([OllamaProxyHandler.cs:1856](../src/Kaeo LLM Proxy Services/Proxy/OllamaProxyHandler.cs)),
so it proves nothing about which build ran. If a version assertion is wanted
later, surface `BuildInfo` on that endpoint first.

### 9. Publish step

`ci/steps/publish-image.sh`, mirroring Amethyst: `podman login` with the token on
**stdin** (never a command-line argument), push `$BUILD_NUMBER` then `latest`,
`logout` in a `trap`.

Registry paths must be **lowercase** (`git.kaeo.us/robnchad/kaeo-llm-proxy`) even
though the Gitea org displays as `RobNChad`.

### 10. Local parity

Add `docker-compose.yml` (runs the published image) and `compose.example.yaml`
(annotated, with every `KAEO_*` variable explained) so anything CI does is
reproducible by hand:

```yaml
services:
  kaeo-llm-proxy:
	image: git.kaeo.us/robnchad/kaeo-llm-proxy:latest
	restart: unless-stopped
	ports: ["11434:11434", "11435:11435"]
	volumes: ["kaeo-data:/data"]
```

Also add a `docker-compose.dev.yml` that builds from the working tree.

## Files

New:

| Path | Purpose |
|---|---|
| `Dockerfile` | Multi-stage Debian build (host + modules) |
| `.dockerignore` | Context hygiene |
| `entrypoint.sh` | `exec dotnet "Kaeo LLM Proxy Headless.dll"` |
| `docker-compose.yml`, `docker-compose.dev.yml`, `compose.example.yaml` | Run locally |
| `ci/agent/Dockerfile`, `ci/agent/compose.yml` | Container-capable TeamCity agent |
| `ci/steps/image.sh` | Build + tag the image |
| `ci/steps/smoke.sh` | Run and probe the image |
| `ci/steps/publish-image.sh` | Login, push, logout |
| `docs/CONTAINER.md` | Runbook: ports, the `/data` volume, env vars, first run, how to upgrade by hand |

Changed:

| Path | Change |
|---|---|
| `src/Kaeo LLM Proxy Core/Models/DataLayout.cs` | New: `KAEO_DATA_DIRECTORY` data-root resolver |
| `src/Kaeo LLM Proxy Core/Models/AppSettings.cs` | Point `_settingsPath`, log and database defaults at `DataLayout`; `KAEO_*` override seam at the end of `Load()` |
| `src/Kaeo LLM Proxy Web/DashboardAuth.cs` | `IsFirstRunSetupAllowed` + container detection |
| `src/Kaeo LLM Proxy Web/DashboardEndpoints.Authentication.cs` | Use the new policy; reword the 403 |
| `src/Kaeo LLM Proxy Headless/Program.cs` | Startup warning; call `ModuleSeeder` |
| `src/Kaeo LLM Proxy Infrastructure/Modules/ModuleSeeder.cs` | New: idempotent directory seeding |
| `scripts/setup-teamcity.ps1` | `Container Image` configuration, parameters, steps, trigger, requirements |
| `docs/TEAMCITY-CI.md` | Document the third configuration |
| `README.md` | Point the Linux section at the image |

## Execution order

1. **`DataLayout` resolver + env override seam** (§3a, §3b) — nothing
   container-shaped works until the app can bind `0.0.0.0` and keep its state in
   `/data`. Verify on Windows that behaviour is unchanged with no vars set: the
   settings file must still land in `{AppDir}/Data`.
2. **First-run setup policy** (§4).
3. **`Dockerfile`, `.dockerignore`, `entrypoint.sh`** — build the host only, run
   it locally, complete first-run setup from a browser, confirm the dashboard and
   proxy both answer.
4. **`ModuleSeeder` + module bake** (§5) — extend the Dockerfile, confirm all four
   modules appear in the Modules tab and survive a container restart.
5. **Compose files + `docs/CONTAINER.md`**.
6. **`ci/agent/*`** and confirm podman works on the agent.
7. **`ci/steps/*.sh`**, run by hand on the Linux host first.
8. **`scripts/setup-teamcity.ps1`** changes, re-provision, one green build.
9. **Docs**: `TEAMCITY-CI.md`, `README.md`.

Steps 1–2 are code changes that need the Windows build green; 3–5 are local;
6–8 touch shared CI infrastructure.

## Verification

- `dotnet build` of the full solution on Windows — the Core/Web/Headless edits
  must not break the net48 extension or the WinForms tray app.
- Existing test suite on Windows, unchanged.
- `docker build` then `docker run`; browser to `http://localhost:11435` shows the
  first-run setup form, submitting it creates the admin and signs in.
- `curl -i http://localhost:11434/` → 200; `/api/version` → 200.
- Modules tab lists all four; restart the container and they are still there and
  still loaded, with no duplicate import attempts in the logs.
- `docker stop` completes within the grace period and the log shows a clean
  drain, not a kill.
- `docker run` with the volume removed starts as a fresh instance (setup required
  again) — proves no state escaped into the image.
- `ls /data` after a run shows `settings.jsonc`, `logs/`, and `Database/` with
  the `.db`, `-wal`, and `-shm` files, and **nothing else**; `/app` is
  demonstrably not writable by the app user (`touch /app/probe` fails).
- Change a setting in the dashboard, restart the container, and confirm it
  survived — this exercises `File.Replace` on Linux, the one save-path API with
  historically patchy non-Windows support.
- Import a `.kaeomod` from the Modules tab, restart, and confirm it is still
  registered and loaded from `/data`.
- TeamCity: a green `Container Image` build, both tags visible under Gitea →
  avatar → **Packages**, and a pull from a clean host.

## Risks

| Risk | Mitigation |
|---|---|
| Env overrides silently beat dashboard edits | Document "environment wins"; apply overrides only at load, never persist them |
| Remote first-run setup window on an exposed host | Closes on first 409; rate-limited; auto-enabled only when a container marker is present; startup warning |
| Stale `module_registry` paths after an image rebuild moves modules | Keep `/app/modules` fixed; document the failure mode; seeding skips already-registered ids |
| `.kaeomod` auto-packaging during the image build fails or doubles build time | `-p:PackModuleOnBuild=false`; loose DLLs are the supported in-image form |
| Agent lacks a usable container socket | `container=podman` agent requirement makes it fail as "no compatible agents" instead of a confusing build error |
| Multi-arch | Ship `linux/amd64` first. `linux/arm64` needs `--platform` handling and per-RID native assets (OnnxRuntime, sqlite-vec, LibGit2Sharp); call it out as unsupported rather than half-working |
| Read-only root filesystem silently drops state to in-memory SQLite | `/data` is the only writable path and is documented as required; do not advertise read-only-rootfs support |
| `File.Replace` misbehaves on Linux, so dashboard setting edits never persist | `WriteSettingsFile`'s catch filter (AppSettings.cs:1949) is `IOException or UnauthorizedAccessException`, and the platform-unsupported case surfaces as `UnauthorizedAccessException` — caught, but logged as a misleading "another instance may be holding the file". Add a `PlatformNotSupportedException` arm and fall back to `File.Move` without the `.bak` sidecar; cover it with the restart test in Verification |
| Someone expects an upgrade to be automatic | Stated plainly in the Goal, the decisions table, and §7: CI ends at the registry. `docs/CONTAINER.md` carries the manual pull-and-restart steps |
