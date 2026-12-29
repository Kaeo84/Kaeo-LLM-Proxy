# Running Kaeo LLM Proxy in a container

The image is `git.kaeo.us/robnchad/kaeo-llm-proxy`, built by the `Container Image` TeamCity
configuration and pushed as `:1.0.0.<counter>` and `:latest`.

## Quick start

```bash
git clone https://github.com/Kaeo84/Kaeo-LLM-Proxy && cd Kaeo-LLM-Proxy
cp .env.example .env          # set KAEO_SECURITY_PASSPHRASE
docker compose up -d          # or: podman compose up -d
```

Open `http://localhost:11435` and create the administrator account. The setup screen is normally
restricted to loopback; inside a detected container it is reachable from the host browser, and it
closes itself the moment the first account exists.

`compose.example.yaml` documents every option. `docker-compose.yml` is the minimal production
form. `docker-compose.dev.yml` builds from the working tree.

## What persists

One volume, mounted at `/data`. Everything the application writes lives under it:

| Path | Contents |
|---|---|
| `/data/settings.jsonc` | Configuration, written on first run |
| `/data/Database/kaeo_llm_proxy.db` | SQLite database, plus WAL sidecars |
| `/data/Database/*.kaeomod` | Module packages the operator imports, extracted beside the database |
| `/data/modules/` | Module seed folder: drop `.kaeomod` packages or module folders here and the host imports them on the next start. The image itself carries no modules |
| `/data/logs/` | Rolling application and request logs |

`/app` is read-only. Nothing else needs a volume. `KAEO_DATA_DIRECTORY` relocates the whole tree
if you would rather mount it somewhere else.

## Environment variables

These exist because the application has no `IConfiguration` binding: configuration is a hand-rolled
JSONC file and Kestrel is bound in code, so `ASPNETCORE_URLS` and friends do nothing here. Overrides
are applied after the settings file is read and are **never written back**, so `settings.jsonc`
stays an honest record of what you chose in the dashboard while the environment still wins on every
start. The consequence: change an overridden value in the dashboard and it persists, then gets
replaced by the environment value at the next launch.

| Variable | Image default | Notes |
|---|---|---|
| `KAEO_DATA_DIRECTORY` | `/data` | Root of everything the app writes |
| `KAEO_LISTEN_ADDRESS` | `0.0.0.0` | The app's own default is `localhost`, which would bind only the container's loopback |
| `KAEO_LISTEN_PORT` | `11434` | Ollama-compatible proxy port |
| `KAEO_DASHBOARD_LISTEN_ADDRESS` | *(falls back to `KAEO_LISTEN_ADDRESS`)* | Set only to split the dashboard onto a different interface |
| `KAEO_DASHBOARD_PORT` | proxy port + 1 (`11435`) | |
| `KAEO_REQUIRE_LOGIN` | unset | Setting this to `false` removes authentication from the dashboard. Not advised on a published port |
| `KAEO_ALLOW_REMOTE_FIRST_RUN_SETUP` | unset | Unset means decide by container detection. Set `false` to force loopback-only setup |
| `DOTNET_RUNNING_IN_CONTAINER` | `true` | Set by the image so detection does not depend on runtime-specific marker files |
| `KAEO_MODULE_SEED_DIRECTORY` | `/data/modules` | Directory the host scans and imports modules from on startup. The image ships no modules; this folder holds only what you put in it. Set it **empty** to disable folder scanning |
| `KAEO_SECURITY_PASSPHRASE` | unset | Encrypts upstream credentials. **Without it they will not decrypt after a container is recreated** |

`KAEO_SECURITY_PASSPHRASE` deserves the emphasis: it is never written to disk by design, so losing
it means losing the stored API keys. Set it out of band, in `.env` or a secret store, and back it up
before you back up `/data`.

## Modules

**The image ships no modules, in any configuration.** Modules are plugins the operator installs,
and the container build has no option to bundle them — the published image is a proxy with no MCP
surface in it. The proxy, the dashboard and the MCP endpoint all start and work with zero modules
loaded; the host projects reference none of them. Six are available to install at runtime: Chat
Interface, Code Vector Store, SSH, TeamCity, Web Browsing and Web Search.
The MCP endpoint is also disabled until you turn it on, so a fresh container exposes no tool surface
at all.

Install a module one of two ways:

- **Dashboard** — the MCP tab's upload accepts a `.kaeomod` package; it extracts into `/data` and
  persists on the volume.
- **Seed folder** — drop a `.kaeomod` or a module folder into `/data/modules` (or a folder you
  mount and point `KAEO_MODULE_SEED_DIRECTORY` at). Each immediate subdirectory contributes one
  module, named after its assembly: `/seed/My Module/My Module.dll`.

**Removing a module is permanent.** The MCP tab's *Remove* button stops, unloads and deregisters
the module and deletes its extracted copy. The one case that can resurrect a module is a seed
folder that still contains it: the seeder re-imports whatever the folder holds, so to retire a
seeded module for good, remove it in the dashboard **and** delete its file or folder from the seed
directory. The Remove response tells you when that applies.

The seed folder is also configurable without environment variables: set the **Modules folder**
field on the dashboard's Settings tab (or the Modules tab of the Windows GUI). The GUI setting
wins over `KAEO_MODULE_SEED_DIRECTORY`.

Seeding is opt-in and idempotent. The seeder runs only when a seed directory resolves, routes
everything through the normal import path so signature policy still applies, and skips candidates
that are already registered. After the first run the database is the source of truth — a module
removed in the dashboard stays removed unless the seed folder still holds its file or folder.

## Building the image yourself

```bash
docker build -t kaeo-llm-proxy:local .
```

There is nothing to select: the image never carries modules, so a locally built image is identical
in shape to the published one. Add modules at runtime through the dashboard or the seed folder.

The runtime stage is `debian:trixie-slim` with the ASP.NET Core runtime installed by
`dotnet-install.sh`. That is deliberate: **Microsoft publishes no Debian container image for .NET
10 or 11** — `aspnet:11.0` is Ubuntu, and the Debian tag series stopped after .NET 9. Debian is
still a supported .NET operating system, it just has no image.

Two consequences of that choice, both accepted:

- **Runtime patching follows your rebuild cadence.** There are no scheduled image builds, so a .NET
  security fix reaches your image when the next code change rebuilds it. If you want patch-cadence
  updates, add a scheduled TeamCity trigger to `Container Image`; the build is already deterministic
  and `--channel 11.0` resolves to the newest patch at build time.
- **ICU is installed explicitly.** Debian slim ships none and the app is not invariant-globalization.
  The package name is resolved at build time rather than pinned, so a Debian ICU bump does not break
  the build.

Alpine was rejected on purpose. This application loads OnnxRuntime, sqlite-vec, LibGit2Sharp and
SQLitePCLRaw as native assemblies, and musl is where that class of library fails at `dlopen`.

## Health and shutdown

`GET /api/version` on the proxy port answers without authentication and is what the image
`HEALTHCHECK` and the compose healthcheck use. It returns a fixed version string, so it proves the
process is serving, not which version is current.

`GET /api/auth/status` on the dashboard port is also unauthenticated and is useful for confirming
the second listener came up — a container can bring up the proxy and fail the dashboard.

`docker stop` sends SIGTERM, which the application handles: in-flight requests drain and the process
exits 0. This depends on the entrypoint `exec`-ing the application so it runs as PID 1; if you
override the entrypoint, keep the `exec`.

## Upgrading

```bash
docker compose pull
docker compose up -d
```

Nothing else. The database schema reconciles itself on startup. Roll back by tagging the previous
image — the schema changes are additive, so an older build reads a newer database.

## Troubleshooting

**Dashboard unreachable but the container is healthy.** The healthcheck only covers the proxy port.
Check `curl http://localhost:11435/api/auth/status`. If it fails, `KAEO_LISTEN_ADDRESS` has been
overridden to something that excludes the dashboard, or `KAEO_DASHBOARD_LISTEN_ADDRESS` pins it to
loopback.

**`Setup is not available` on first run.** Either an account already exists (the endpoint returns
409 permanently once it does), or container detection failed and the loopback guard is active.
`KAEO_ALLOW_REMOTE_FIRST_RUN_SETUP=true` overrides it; remove the override once the account exists.

**Stored upstream credentials stopped working.** `KAEO_SECURITY_PASSPHRASE` changed or went missing.
Restore the original value.

**A module is missing after an upgrade.** Expected if you deleted it — the registry is authoritative
after first run. Re-import it from the dashboard.
