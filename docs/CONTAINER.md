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
| `/data/modules/` | Module seed folder: bundled modules are copied here on first start; drop your own `.kaeomod` or module folders here too |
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
| `KAEO_MODULE_SEED_DIRECTORY` | `/data/modules` | Directory the host seeds modules from on startup. The entrypoint copies any image-bundled modules into it when absent. Set it **empty** to start with no modules at all |
| `KAEO_SECURITY_PASSPHRASE` | unset | Encrypts upstream credentials. **Without it they will not decrypt after a container is recreated** |

`KAEO_SECURITY_PASSPHRASE` deserves the emphasis: it is never written to disk by design, so losing
it means losing the stored API keys. Set it out of band, in `.env` or a secret store, and back it up
before you back up `/data`.

## Modules

**No module is required.** The proxy, the dashboard and the MCP endpoint all start and work with
zero modules loaded — modules are plugins, the host projects reference none of them, and
`ModuleHost` never scans a directory on its own. The `Dockerfile` default is to ship **none**; six
are available to bundle: Chat Interface, Code Vector Store, SSH, TeamCity, Web Browsing and Web
Search. The TeamCity `Container Image` build passes `BUNDLE_MODULES=all`, so the image published to
`git.kaeo.us/robnchad/kaeo-llm-proxy` carries all six *available* — but still registers none until
you enable the MCP endpoint and let the seeder run. Build your own image and you get none unless
you ask.
The MCP endpoint is also disabled until you turn it on, so a fresh container exposes no tool surface
at all.

Two independent ways to have fewer of them:

- **At build time** — `--build-arg BUNDLE_MODULES=` selects what the image carries at all, so the
  unwanted code is not merely disabled but absent. See *Building the image yourself*.
- **At runtime** — clear the seed directory. The modules stay on disk but nothing is registered:

  ```yaml
  environment:
    KAEO_MODULE_SEED_DIRECTORY: ""
  ```

Either way, deleting a module in the dashboard is permanent; nothing re-adds it. The one
exception is a **bundled** module: its folder lives in `/data/modules`, and the seeder scans that
folder — to retire a bundled module for good, delete its folder from the volume as well.

The seed folder is also configurable without environment variables: set the **Modules folder**
field on the dashboard's Settings tab (or the Modules tab of the Windows GUI). The GUI setting
wins over `KAEO_MODULE_SEED_DIRECTORY`.

Seeding is opt-in and idempotent. The seeder runs only when `KAEO_MODULE_SEED_DIRECTORY` is set,
routes everything through the normal import path so signature policy still applies, and stops once
the registry rows exist. After the first run the database is the source of truth — **delete a
module in the dashboard and it stays deleted**, it does not come back on restart.

To add your own, mount a directory and point the variable at it:

```yaml
volumes:
  - ./my-modules:/seed:ro
environment:
  KAEO_MODULE_SEED_DIRECTORY: /seed
```

Each immediate subdirectory contributes one module, named after its assembly:
`/seed/My Module/My Module.dll`. Or just use the dashboard's import dialog; imported packages
extract into `/data` and persist.

## Building the image yourself

```bash
docker build -t kaeo-llm-proxy:local .
```

`BUNDLE_MODULES` decides which modules the image carries. It defaults to **`none`** — the published
image is a proxy with no MCP surface in it, and you add modules deliberately.

```bash
# No MCP modules: the default, and the smallest image.
docker build -t kaeo-llm-proxy:local .

# Everything. This is what the Container Image build configuration sets.
docker build --build-arg BUNDLE_MODULES=all -t kaeo-llm-proxy:full .

# A subset. Values are comma- or space-separated fragments of the name after
# "Kaeo LLM Proxy Module ", so "Web" matches both Web Browsing and Web Search.
docker build --build-arg BUNDLE_MODULES="SSH,TeamCity" -t kaeo-llm-proxy:ci .
```

Each selected module is published in its own `dotnet publish`, so a module that fails is reported
against its own name instead of obscuring the rest.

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
