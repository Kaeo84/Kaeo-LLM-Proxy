# TeamCity CI

Continuous integration for Kaeo LLM Proxy on the self-hosted TeamCity server at
`https://teamcity.kaeo.us`. Every push to `main` runs a build; there is no
automated deployment. Build outputs are staged to a network share so a release
is a manual copy step you control.

## What runs, and when

| | |
|---|---|
| Server | `https://teamcity.kaeo.us` (TeamCity 2026.3) |
| Project | `Kaeo LLM Proxy` (id `KaeoLlmProxy`) |
| Build configuration | `Build` (id `KaeoLlmProxy_Build`) |
| Linux build | `Build (Linux)` (id `KaeoLlmProxy_BuildLinux`) — cross-platform compile check of the headless host on the Linux agents |
| Container image | `Container Image` (id `KaeoLlmProxy_ContainerImage`) — queued on every push, but waits for `Build (Linux)` to succeed (snapshot dependency) |
| Module builds | `Kaeo LLM Proxy Projects` (id `KaeoLlmProxy_Modules`), one configuration per MCP module — `Module: Chat Interface`, `Module: Code Vector Store`, `Module: SSH`, `Module: TeamCity`, `Module: Web Browsing`, `Module: Web Search` (`KaeoLlmProxy_Modules_Module<Name>`). Each compiles only that module against `Core` on the Linux agents and fires on every push; where a module's VCS root carries checkout rules, those rules narrow what triggers it (see below). |
| Trigger | VCS trigger on `refs/heads/main` — fires on every push (quiet period 0) |
| Build number | `1.0.0.<counter>` (matches `src/Version.props`) |
| Agent requirement | Windows only (see [Windows agent](#windows-agent-required)) |
| Settings as code | `.teamcity/settings.kts` — a Kotlin DSL transcription of everything above; inert until versioned settings is enabled (see [Kotlin DSL](#kotlin-dsl)) |

## One push, several builds

There are **nine build configurations**, so a single push legitimately queues up to nine
builds. "One push, one build" is not the topology and was never meant to be — each
configuration is an independent pass/fail signal, which is the point of splitting the
modules out instead of hiding them inside one monolithic build.

Three of them fire on *every* push regardless of what changed, because they share the
unfiltered `MainRepo` VCS root and each carries its own VCS trigger:

- `Build` (Windows)
- `Build (Linux)`
- `Container Image` — queued every push, held by the snapshot dependency until
  `Build (Linux)` succeeds

In the `settings.kts` design the six `Module: <name>` configurations fire when their own
directory changes **or** when anything they compile against changes: each module has a
dedicated `ModulePaths` VCS root whose checkout rules include, alongside the module's own
folder:

```
+:src/Kaeo LLM Proxy Core/**
+:src/Kaeo LLM Proxy Infrastructure/**
+:src/Kaeo LLM Proxy Services/**
+:src/ModuleBuild.targets
+:src/Version.props
+:Directory.Build.props
+:Directory.Packages.props
+:global.json
+:.editorconfig
+:ci/**
```

A module is compiled against `Core`, `Infrastructure` and `Services`, so a change to any of
them genuinely invalidates every module DLL. **A push that touches `Core/` or
`Infrastructure/` therefore rebuilds all six modules by design** — that is the commonest
reason a push looks over-eager. The rules sit on the VCS root rather than on the build
type's checkout entry on purpose: root-level rules filter *what triggers* while still
checking out the whole tree, whereas entry-level rules would starve `linux-build.sh` of
`ci/` and `Core`. `setup-teamcity.ps1` does not create these roots — it preserves whatever
roots a module configuration already has and attaches the main root only to one that has
none — so whether a given server's module configurations are narrowed depends on how they
were created.

### What each build actually compiles

The nine builds are not nine copies of the same work, but the modules are deliberately
compiled more than once:

| Configuration | Platform | Compiles |
|---|---|---|
| `Build` | Windows | **every project in `Kaeo LLM Proxy.slnx`** — the host *and* all six modules (`ci/steps/build.ps1` skips only the VS extension), and each module in **both** its target frameworks |
| `Build (Linux)` | Linux | the headless host only, and through it `Core`, `Infrastructure`, `Services`, `Web` |
| `Module: <name>` × 6 | Linux | that one module, `-p:TargetFrameworks=net11.0` |

So each module is compiled three times per push: `net11.0` and `net11.0-windows10.0.22000.0`
on Windows inside `Build`, then `net11.0` again on Linux inside its own configuration.

That is not wasted effort, but the reason is narrower than "the other flavour". Every
module is `net11.0;net11.0-windows10.0.22000.0`, and `build.ps1` passes no
`-p:TargetFrameworks` override, so a Windows agent builds *both* flavours including the
portable one. What the Linux configurations add is a **build-host** check rather than a
target-framework check: they prove the portable flavour still compiles when the build agent
is Linux, which is where case-sensitive paths, OS-conditional MSBuild properties, RID
selection and native-asset restore behave differently. The `UI\**\*.cs` exclusion in every
module project is exactly the kind of thing that is fine on Windows and can go wrong on a
case-sensitive filesystem.

`Build (Linux)` passes the selector `host` and not `all` on purpose — the comment in
`settings.kts` records why: one restore instead of seven, on the NuGet cache two Linux
agents share.

### What the live server was running, and the repair

Until recently `setup-teamcity.ps1` provisioned only three of the nine configurations —
`Build`, `Build (Linux)` and `Container Image`. The six `Module: <name>` configurations
were created by hand on the server, and nothing in the repository kept their steps honest.
The provable symptom was in the script itself: its `Build (Linux)` step ran the bare
`bash ci/steps/linux-build.sh` with no selector, and the script's default selector is
`all` — the headless host **and every module**, seven restores and eleven project builds.
That is what "a full Linux build" means, and `Build (Linux)`'s own description said so.

The module configurations inherited the same problem from however they were created: five
of the six took roughly as long as `Build (Linux)`, while `Module: Web Search` — the only
one evidently passing its module name — finished in seconds. A module configuration
running the bare command is indistinguishable from `Build (Linux)` in cost, which is
exactly the timing pattern observed.

`setup-teamcity.ps1` now provisions all nine: `Build (Linux)` runs
`KAEO_BUILD_NUMBER=%build.counter% bash ci/steps/linux-build.sh Release host`, and each
`Module: <name>` configuration is created if missing and repaired if not — its step passes
the module's own name, its `env.KAEO_BUILD_NUMBER` parameter stamps assemblies with the
configuration's own counter, and its trigger, agent requirement and build number pattern
are reset to the standard shape. **Re-run the script to repair a server that still has
the old steps**; until then its module configurations keep doing the full build. The
repair leaves VCS root entries alone, so whatever trigger narrowing a configuration
already has is preserved.

Stamping costs the per-module builds their incrementality — the shared
`Core`/`Infrastructure`/`Services` chain recompiles on every run instead of only when
something changed. That is the correct trade: see
[Version numbering](#version-numbering) for why an unstamped module is a real production
defect, not a cosmetic difference.

### Two ways to get fewer builds per push

`ci/steps/linux-build.sh` accepts a `changed` selector that no configuration currently
uses. It diffs `GIT_PREVIOUS_SUCCESSFUL_COMMIT..GIT_COMMIT` and, if only module folders
moved, builds just those; if anything shared moved (`Core/`, `Infrastructure/`,
`Services/`, `Web/`, `Headless/`, `ci/`, `Dockerfile`, `global.json`,
`src/ModuleBuild.targets`) it falls back to the host plus every module. With no usable
range — a first build, or a shallow checkout — it treats everything as changed rather than
risking a silent skip.

**Do not put `changed` on the per-module fan.** The shared-source fallback means every
member of the fan would build the host *and* all six modules on a `Core` push — six
configurations doing seven project builds each instead of one. The selector is designed for
a single consolidated configuration, and the two real options are:

1. **Keep the fan, narrow its triggers.** Drop the shared paths from
   `moduleCheckoutRules()` so a module configuration fires only when its own directory
   moves. A `Core`-only push then costs three builds instead of nine. What you give up is
   narrow: `Build` still compiles every module in both flavours on Windows, so compile
   breakage is still caught — what goes untested is the Linux *build-host* check until that
   module's own files next change.

2. **Collapse the fan into one configuration.** A single `Modules (Linux)` build running
   `linux-build.sh Release changed` covers the host and every module on a shared change and
   only the touched modules otherwise. Fewest builds, and the Linux-host check is never
   skipped. What you give up is per-module red/green — which is the whole reason the modules
   were split out, so this is the option that changes the CI's shape rather than trimming it.

Both edits live in `.teamcity/settings.kts` *and* `scripts/setup-teamcity.ps1`, which must
be kept in sync; only the latter has any effect while versioned settings is disabled.

If you are seeing the **same configuration** run twice for one push, that is a different
and real problem, not this fan-out. The known cause is documented under
[Container image](#container-image): without `take-started-build-with-same-revisions=true`
on the `Container Image` → `Build (Linux)` snapshot dependency, the image chain starts a
second `Build (Linux)` at the same revision.

## Pipeline steps

All steps are plain PowerShell scripts checked into the repo under `ci/steps/`,
so the pipeline definition lives in version control and TeamCity only invokes
them.

1. **Build** — `ci/steps/build.ps1`: `dotnet restore` of
   `Kaeo LLM Proxy.slnx`, then `dotnet build` (Release) of every project in the
   solution **except** `src\Kaeo VS Extension` — the net48 VSIX container, which
   is incomplete and unrelated to what this build ships. It will get its own
   independent build configuration when it is ready. The list is read from the
   solution file, so newly added projects are picked up automatically.
   `Kaeo VS Extension.Core` (netstandard2.0) is *not* excluded — the test project
   references it directly.
2. **Test** — `ci/steps/test.ps1`: `dotnet test` of
   `src\Kaeo LLM Proxy.Tests` with a TRX logger; results land in
   `artifacts\test-results` and are imported into the TeamCity Tests tab.
3. **Publish** — `ci/steps/publish.ps1`: `dotnet publish` (self-contained,
   `win-x64`) of the tray app and the headless host — both already contain the
   web dashboard, since both reference the Web project. The self-contained
   outputs carry the .NET runtime, so they can be deployed to a machine without
   the SDK/runtime installed. This is the only publish path; the Visual Studio
   `FolderProfile` publish profiles were removed once TeamCity became the
   build and deploy channel.
   Pass `-IncludeModulePackages` to also publish each MCP module into
   `artifacts\publish\modules\<name>` and emit an upload-ready `.kaeomod` per
   module. Modules are published **framework-dependent** (`--self-contained
   false`) on purpose: a module is a plugin, so its package carries the module
   assembly and whatever the host does not already provide, and reuses the
   proxy's runtime and shared assemblies. Packing a self-contained module
   publish is rejected outright — see `ModuleBuild.targets`. Off by default: no
   host project references a module, so a module's build must never gate the
   app's release. When it is on, every module is
   published and the failures are reported together at the end. **The `Build`
   configuration turns it on** — see "Module packages" below.
4. **Stage to output share** — `ci/steps/stage-output.ps1`: zips the publish
   outputs, copies any `.kaeomod` packages, writes `BUILD-INFO.txt`, and prunes
   old versions.

### Version numbering

Every configuration in the project uses the build number pattern
`1.0.0.%build.counter%`, so the number in the build list is the number the binaries
report. `src/Version.props` holds `1.0.0`; the revision comes from the counter.

The counter has to be handed to the build **explicitly**, because
`Directory.Build.props` accepts only a plain integer for the revision and silently
ignores anything else — and TeamCity's own `BUILD_NUMBER` environment variable is
the *resolved* build number (`1.0.0.82`), which is never a plain integer. Left to
itself a build therefore falls back to days-since-2024-01-01 and nobody notices:

| Configuration | How the counter gets through |
|---|---|
| `Build` | `ci/steps/build.ps1 -BuildNumber %build.counter%` |
| `Build (Linux)` | `KAEO_BUILD_NUMBER=%build.counter%` in front of the script |
| `Container Image` | `KAEO_BUILD_NUMBER=%build.counter%` in front of `image.sh`, which forwards it to the Dockerfile as a build `ARG` for the host *and* every module it publishes |
| `Module: <name>` | configuration parameter `env.KAEO_BUILD_NUMBER = %build.counter%` |

`ci/steps/linux-build.sh` prints which of the two happened — either
`stamping assemblies: -p:KaeoBuildNumber=82 ...` or an explicit warning that the
revision is falling back. It also passes `-p:KaeoBuildTimestamp`, because
`Directory.Build.props` only writes the `BuildNumber` assembly metadata when a
timestamp is supplied alongside it; without one the dashboard's build card stays
blank.

The timestamp format is not uniform across those surfaces and does not need to be:
`build.ps1` and `linux-build.sh` pass `yyyy-MM-dd HH:mm:ss UTC`, `image.sh` passes
`yyyy-MM-ddTHH:mm:ssZ`. What matters is that each one hands MSBuild the value as a
*single* argument. `build.ps1` splats an array and `linux-build.sh` expands an
array, and the Dockerfile accumulates its arguments into the positional parameters
(`set -- "$@" "-p:..."`, then `"$@"`) rather than one unquoted string — a spaced
timestamp in an unquoted string word-splits into three arguments and MSBuild reads
the leftovers as extra projects and stops with `MSB1008`.

For a module this is not cosmetic. A module compiles Core and Infrastructure
through its own `ProjectReference`, so the compiled module carries a hard
reference to `Kaeo LLM Proxy Core, Version=<whatever Core was stamped with>`.
`ModuleAssemblyLoadContext.Load` unifies with the host's copy only when the host's
version is **at least** the version the module was compiled against; otherwise it
treats the host as a downgrade, loads the module's own Core, and produces a second
`IKaeoModule` identity that the host's `IsAssignableFrom` check then rejects. An
unstamped module (`1.0.0.1091`) against a stamped host (`1.0.0.62`) landed exactly
in that rejection path.

A module configuration therefore stamps with its *own* counter rather than the
host build's, which keeps it well below the host's — a module rebuilds only when
its own files change, so its counter grows far more slowly. That is the safe
direction: host newer than module unifies, module newer than host does not. A
snapshot dependency on `Build (Linux)` would pin the two together, but it needs a
VCS root in common to match revisions and the module configurations deliberately
use their own filtered roots.

## Gotchas

Lessons learned while setting this up, worth knowing before changing the
TeamCity configuration:

- **Artifact rules do not support quoted paths.** Writing
  `=> "Some Name.zip"` makes the quotes literal filename characters and
  archive creation fails with `InvalidPathException: Illegal char <">`.
  Spaces in rule paths are fine unquoted.
- **`%teamcity.build.counter%` is not a parameter** — the build counter is
  `%build.counter%`. Unknown parameters register as unmet *implicit
  requirements* and the build silently never gets picked up by an agent.
- **Don't rely on DNS failures in tests.** The agent's network resolves
  bogus hostnames (LAN DNS behavior), so tests that expect an unresolvable
  host to fail must instead force the failure deterministically (e.g.
  occupy the port with a `TcpListener`).
- **Operate on UNC paths directly when staging.** After the credentialed
  `New-PSDrive` establishes the SMB session, drive-qualified paths get
  mangled by core cmdlets against UNC roots — always use the full
  `\\server\share\...` path for file operations.
- **Never publish into a folder that held a previous self-contained runtime.**
  `dotnet publish -o` does not delete pre-existing output, and its copy is
  incremental: a runtime file whose destination is newer than the source in
  the NuGet package cache is skipped. After the net10 → net11 upgrade, the
  agent's persistent `artifacts\publish` kept the old `coreclr.dll` /
  `System.Runtime.dll`, so every build shipped a net11 app hosted by the net10
  runtime — `FileNotFoundException: System.Runtime, Version=11.0.0.0` at
  startup on the deployed machine. `publish.ps1` now wipes
  `artifacts\publish` before every publish. If a deployment folder shows the
  symptom, delete its contents and redeploy; the new runtime files must
  replace the old ones.

## Linux build

A second build configuration, `Build (Linux)`, runs on every push on the Linux
agents. It compiles the headless host (which pulls in Core, Infrastructure,
Services, and Web) via `ci/steps/linux-build.sh Release host`. The modules are
not built here — each has its own configuration, so building them again would
only duplicate work that is already reported elsewhere.

It is a validation build: the tray app, the test project (WinForms, Windows
TFM), and the VS extension are Windows-only and are not built there, and
nothing is staged to the output share. Its value is catching cross-platform
compile breaks before they reach a release.

### Building one thing at a time

The second argument (or the `KAEO_BUILD_TARGET` variable) selects what gets
built. Modules are discovered from the tree, so the script cannot drift out of
sync with the solution:

| Selector | Builds |
| --- | --- |
| `all` (default) | the headless host, then every module |
| `host` | the headless host only |
| `modules` | every module, no host |
| `none` | nothing — validates the script itself |
| `changed` | only what this changeset touched (see below) |
| anything else | modules whose project path contains the text, host skipped |

Each module is restored and built in its own `dotnet build`, and a failure is
recorded against that module rather than aborting the step. The run ends with a
summary and a non-zero exit if any of them failed. To give a module its own
red/green in TeamCity, add a Command Line step per module:

```
bash ci/steps/linux-build.sh Release "Web Browsing"
```

That is the whole configuration — the name is matched against the project path,
so it needs no script of its own and no edit here when a module is added.

### Not rebuilding what did not change

`changed` compares `KAEO_CHANGED_FROM`..`KAEO_CHANGED_TO`, falling back to
TeamCity's own `GIT_PREVIOUS_SUCCESSFUL_COMMIT`..`GIT_COMMIT`:

- only one module's folder moved → that module alone, and the host is skipped
  (each module compiles Core and Infrastructure through its own
  `ProjectReference`, so the host adds nothing to that verdict)
- anything shared moved → the host and every module. Shared means `Core`,
  `Infrastructure`, `Services`, `Web`, the headless host, `ci/`, `Dockerfile`,
  `global.json` and `src/ModuleBuild.targets`
- nothing relevant moved → "no module was affected by this changeset", exit 0
- no usable range (first build on the configuration, or a shallow checkout that
  does not contain the previous commit) → everything is treated as changed

That last rule is deliberate. Guessing "nothing changed" would silently skip a
build that was needed, which costs more than one slow build. Set
`KAEO_CHANGED_STRICT=1` to fail instead of assuming.

### Per-module build configurations

The modules live in the same repository as the app, and each one has its own
build configuration under the `Kaeo LLM Proxy Projects` project group
(`KaeoLlmProxy_Modules`) rather than being split into a separate repository.
Each configuration is one VCS root and one step:

- **VCS root filtering rules** so it only ever queues on changes that can affect
  it — its own folder plus everything it compiles against:

  ```
  +:src/Kaeo LLM Proxy Module SSH/**
  +:src/Kaeo LLM Proxy Core/**
  +:src/Kaeo LLM Proxy Infrastructure/**
  +:src/Kaeo LLM Proxy Services/**
  +:src/ModuleBuild.targets
  +:ci/**
  ```

  The rules live on the *VCS root*, not on the build configuration's checkout
  rules: restricting the checkout would starve the script of `ci/` and of the
  Core and Infrastructure projects it compiles against.
  `+:ci/**` and `+:src/Kaeo LLM Proxy Services/**` are included because the
  build script and the shared service layer both feed every module.

  A push that touches only, say, the Web Browsing folder never queues the SSH
  configuration at all — TeamCity does not create a build for it.

  One exception, and it is TeamCity's rather than ours: a commit touching
  `.gitattributes`, `.gitignore` or `.gitmodules` queues *every* module
  configuration regardless of these rules, because those files change the checkout
  itself rather than the sources inside it. Observed directly — a docs-only commit
  that also added a `*.kts text eol=lf` line to `.gitattributes` rebuilt all six.
  That is the right call (line endings can change a build), it is rare, and the
  builds are cheap, so the rules deliberately do not try to exclude those files.
- **one Command Line step**: `bash ci/steps/linux-build.sh Release "SSH"`
- **build number pattern** `1.0.0.%build.counter%` and a configuration parameter
  `env.KAEO_BUILD_NUMBER = %build.counter%`, so the DLL reports the same revision
  the build list shows. See [Version numbering](#version-numbering) — before this
  the module builds carried the date-derived fallback, which was newer than the
  deployed host and broke type unification at load time.

Filtering rules are the cheaper mechanism because an unaffected configuration
never starts. `changed` is the belt-and-braces version: it is what a single
combined configuration should use, and it also protects a configuration whose
filtering rules have drifted out of date.

`Build (Linux)` uses `host` rather than `all` or `changed`. Seven restores
against the one shared cache lock made it the slowest configuration in the
project, and six of those restores duplicated work the module configurations
already report. A module that fails now turns its own light red instead of
failing the app's Linux gate.

### Restore cache repair

`/data/nuget-cache` is shared by every agent on the machine, and a package
extracted by an older SDK can leave a `.nupkg.metadata` whose recorded
`contentHash` does not match the `.nupkg` on disk. NuGet then fails the restore
with `Could not find file '/data/nuget-cache/<pkg>/<ver>/<random>.<ext>'` — the
name of a temp file that was already cleaned up. The failure is permanent until
the entry is deleted, and it is not visible in the message.

`linux-build.sh` detects that shape, deletes the offending package directories,
and escalates: shared cache → shared cache again → shared cache with
`--no-cache` → an isolated cache under `${TMPDIR:-/tmp}/kaeo-nuget-cache`. The
isolated cache is deliberately *not* under `$HOME`: the agent work volume runs
near full and a Playwright restore needs ~900 MB.

Concurrent agents share the cache, so restores are serialised per root with
`flock` where it exists. The lock is an optimisation, never a requirement — if
`flock` is missing or the lock cannot be taken, the restore proceeds unlocked.
(A lock that fails to open must not fail the build; an earlier revision did
exactly that, reporting `flock: 9: Bad file descriptor` for every attempt.)

The wait is `KAEO_RESTORE_LOCK_WAIT`, default 180 seconds, and the script says
so in the log when it has to wait. Stopping a build from the TeamCity UI kills
the wrapper but leaves the `dotnet` grandchild alive holding the lock, so a
long wait turns one stopped build into every later build stalling behind a
process nobody can see. Past the wait the restore runs unlocked and the
escalation ladder absorbs the fallout.

Restore output is streamed to the log with `tee` rather than buffered for
replay on failure. Buffering made a build queued behind the lock print nothing
for minutes at a time, which was indistinguishable from a hang; the full output
is still mirrored to a temp file so the repair ladder can read it.

When the error names no cache entry, cache repair cannot help; the script says
so instead of burning the remaining attempts.

The modules are built with `-p:TargetFrameworks=net11.0` rather than
`-f net11.0`: `-f` restricts only the build, while restore still evaluates the
Windows flavor and fails on Linux with `NETSDK1100`.

The Linux agents need the .NET SDK installed (same requirement as the Windows
agent's SDK step), and the `Container Image` configuration additionally needs a
working container engine. See [CONTAINER.md](CONTAINER.md) for the
`BUNDLE_MODULES` argument that selects which modules the image ships.

### The Linux distributable

The Linux *package* is not produced by this build: the Windows build
cross-publishes the headless host for `linux-x64` (a framework-dependent
net11.0 app publishes identically from a Windows agent — the SDK pulls the
linux runtime packs from NuGet) and stages it as
`Kaeo LLM Proxy Headless <1.0.0.N> linux-x64.tar.gz` into the same versioned
share folder as the Windows zips. Keeping the share write on the Windows agent
avoids coupling the two builds — a Linux compile break never blocks Windows
staging.

The tar.gz is framework-dependent: the target machine needs the .NET 11
runtime (ASP.NET Core included). Because the archive is created on Windows,
the apphost may lack the executable bit after extraction — run
`chmod +x "Kaeo LLM Proxy Headless"` or start the app with
`dotnet "Kaeo LLM Proxy Headless.dll"`.

## Container image

A third configuration, `Container Image`, builds the Debian image, smoke-tests
it, and pushes it to the Gitea container registry as
`git.kaeo.us/robnchad/kaeo-llm-proxy:1.0.0.<counter>` and `:latest`. See
[CONTAINER.md](CONTAINER.md) for running it.

1. **Build image** — `ci/steps/image.sh`: `podman build` (or `docker`,
   whichever the agent provides) with `--format docker`, which is what keeps
   the image `HEALTHCHECK` — podman's default OCI format silently drops it.
   It also passes `BUNDLE_MODULES` through, defaulting to **`none`**: an image
   configuration that wants the MCP modules must set `BUNDLE_MODULES=all` (or a
   subset such as `SSH,TeamCity`) as a configuration parameter. Nothing else
   about the build changes.
2. **Smoke test** — `ci/steps/smoke.sh`: starts the container against a
   throwaway volume and asserts the proxy answers, the *dashboard* answers (a
   container can bring up one listener and fail the other), `settings.jsonc`
   actually landed in the mounted volume, the modules the image was told to
   carry were seeded — and that one built with `BUNDLE_MODULES=none` seeded
   *nothing*, which is what proves the build arg was honoured — and that SIGTERM
   produces a clean exit 0. A green compile proves none of those.
3. **Publish to registry** — `ci/steps/publish-image.sh`: logs in with the
   token on stdin and pushes. Last, so a failed smoke test cannot leave a
   half-trusted tag in the registry.

`image.sh` reclaims container storage before it builds. Every build retags
`:current`, which orphans the previous image as dangling, and adds a version
tag nothing ever removed; the build stage also committed its whole NuGet
restore cache into an image layer. Together those filled the agent host's
engine store and the build started dying part-way through the final layer with
`writing blob: ... no space left on device`. The step now prints `system df`,
removes leftover `kaeo-ci-smoke-*` containers and volumes, prunes dangling
images, and keeps only the newest `KAEO_KEEP_IMAGES` (3) versioned tags —
`:current` and `:latest` are never touched. Reclaim runs first rather than
last, because a build that fails for space has already written the layers it
needed and would leave the next run to fail in the same place. The Dockerfile
correspondingly deletes `/root/.nuget/packages` inside each `RUN` that
restores, so the cache never reaches a committed layer at all.

**There is no deploy step.** Nothing restarts a running container. Pulling and
restarting stays a deliberate act on the host.

It is queued by a VCS trigger on every push, like the other two configurations, but a
**snapshot dependency** on `Build (Linux)` holds it in the queue until that compile check
succeeds, so a build that does not compile never spends time on an image build. It
requires a Linux agent advertising `container=podman`; without that capability the build
simply is not scheduled rather than failing on a machine that cannot run containers. See
[`ci/agent/README.md`](../ci/agent/README.md) for wiring the agent up.

The dependency sets `take-started-build-with-same-revisions=true` so the image build reuses
the `Build (Linux)` run its own VCS trigger already started. Left at the default `false`,
the image chain starts a *second* `Build (Linux)` at the same revision and every push pays
for the cross-platform compile twice.

Verified on the live server: one push produced exactly one `Build (Linux)` and one
`Container Image`, the latter with no `user` trigger on it. Before the fix, ten consecutive
image builds all reported `triggered type="user"`.

### Gotchas found while building the image

- **A `finishBuild` trigger created over REST never fires, and never says so.** The
  original "run when Build (Linux) succeeds" rule was a `finishBuildTrigger` created via
  the REST API, and the first ten image builds were all started by hand. The trigger
  endpoint performs *no* validation: it stores any type name and any property — even
  `type=finishBuildTriggerXYZ` with a made-up property comes back HTTP 200 — so a wrong
  value is saved happily and the trigger silently matches nothing, forever. There is no
  error in the UI, in the server log, or in the response. The snapshot dependency
  replaced it because that endpoint *does* validate and rejects a malformed payload with
  a 400. Script a trigger by copying the shape of one from a working configuration, never
  from a guess.
- **`dotnet-install.sh` needs bash.** Debian's `/bin/sh` is dash and the script
  uses bash-only redirection. `sh dotnet-install.sh` fails with
  `Syntax error: redirection unexpected`.
- **The runtime name is `aspnetcore`, not `aspnet`.**
  `--runtime aspnet` is rejected; valid values are `dotnet` and `aspnetcore`.
- **Debian has no unversioned `libicu` package.** The Dockerfile resolves
  whatever `libicu[0-9]+` the release ships at build time rather than pinning a
  soname that breaks the day Debian bumps it.
- **Modules must be published with a RID.** Without `-r linux-x64`, publish
  copies every native asset in the dependency graph: the Code Vector Store
  alone pulled in android, ios, linux-ppc64le, win-arm64 and win-x86 binaries.
  327 MB of payload that a Linux image can never use, 57 MB scoped. The
  flattened `.so` files also land next to the module DLL, which is the first
  path `ModuleAssemblyLoadContext.LoadUnmanagedDll` probes.
- **Module publishing needs both `-f` and `-p:TargetFrameworks=`.**
  `linux-build.sh` gets by with `-p:TargetFrameworks=net11.0` because it only
  builds; the *Publish* target additionally rejects cross-targeting with
  `NETSDK1129` unless a framework is named.
- **Serilog writes to the volume, not stdout.** `podman logs` does not contain
  the `Seeded module` lines, so the smoke test greps the startup log inside the
  volume.

## Build output share

The share root is configured once on the `_Root` project so any TeamCity
project can reuse it; this project stages into a subfolder of it.

| Parameter | Scope | Value |
|---|---|---|
| `teamcity.output.share` | `_Root` (shared) | `\\WIN25-SERVER\TeamCity Build Output` |
| `env.SHARE_USER` | `_Root` (shared) | `teamcity` |
| `env.SHARE_PASSWORD` | `_Root` (shared) | typed **password** parameter |
| `stage.keepVersions` | `_Root` (shared) | `10` |
| `output.subfolder` | `KaeoLlmProxy` | `Kaeo LLM Proxy` |

Each build produces:

```
\\WIN25-SERVER\TeamCity Build Output\Kaeo LLM Proxy\<1.0.0.N>\
	Kaeo LLM Proxy <1.0.0.N> win-x64.zip
	Kaeo LLM Proxy Headless <1.0.0.N> win-x64.zip
	Kaeo LLM Proxy Headless <1.0.0.N> linux-x64.tar.gz
	Kaeo LLM Proxy Module Chat Interface <1.0.0.N>.kaeomod
	Kaeo LLM Proxy Module Code Vector Store <1.0.0.N>.kaeomod
	Kaeo LLM Proxy Module SSH <1.0.0.N>.kaeomod
	Kaeo LLM Proxy Module TeamCity <1.0.0.N>.kaeomod
	Kaeo LLM Proxy Module Web Browsing <1.0.0.N>.kaeomod
	Kaeo LLM Proxy Module Web Search <1.0.0.N>.kaeomod
	BUILD-INFO.txt
```

`BUILD-INFO.txt` records the build number, VCS revision, configuration,
runtime, agent, staging time, and the module packages included. Folders older
than the newest `stage.keepVersions` builds are pruned automatically (only
folders whose names look like `1.0.0.N` are ever touched).

The same files are also archived as TeamCity build artifacts, so any build can
be retrieved from the server even after the share copy is gone.

### Module packages

The `Build` configuration publishes with `-IncludeModulePackages`, so each
`.kaeomod` lands in the *same* version folder as the host archives. Two reasons
this is done from `Build` rather than from the six per-module builds:

- **The version is guaranteed to match.** The module packages are stamped with
  the host's build number, so a module from folder `1.0.0.N` can never be newer
  than the `1.0.0.N` host it sits next to. `ModuleAssemblyLoadContext` rejects a
  module that would downgrade a host assembly, and that rejection becomes
  structurally impossible.
- **One upload folder.** A user downloads the host zip and the modules they want
  from a single directory, and installs them through *Settings → Modules →
  Install from package*.

**One package serves every 64-bit machine.** Modules are AnyCPU managed
assemblies; the RID-specific native payload that a module pulls in (Playwright,
SQLite, and similar) is preserved inside the package under
`runtimes/<rid>/native/` and is resolved by the runtime at load time. There is
therefore no `x64` versus `ARM64` pair of packages.

The per-module builds remain Linux `dotnet build` gates for the portable
`net11.0` target — they prove a module still compiles where the host does, and
they are what a contributor gets a red/green signal from. They do not publish or
stage; the `.kaeomod` files they produce under `bin\<Config>\packages\` stay on
the agent as build artifacts only.

### Promoting a release

When you want to upgrade, copy the contents of the version folder you want to
the deployment location. Nothing is deployed automatically.

## Kotlin DSL

`.teamcity/settings.kts` describes the whole chain — project, VCS roots, the three
main build configurations, and the six module configurations — as code. It is a
faithful transcription of what is live on the server, with one exception noted below.

**It is inert right now.** Versioned settings is disabled on the `Kaeo LLM Proxy`
project, so TeamCity ignores this file completely and the UI remains the source of
truth. Editing it changes nothing until versioned settings is switched on.

Keeping it in the repository anyway is still worth it: the build chain is now
reviewable in a pull request, adding a seventh module is eight lines instead of an
hour of clicking, and the relative IDs match the identifiers the server already uses
(`KaeoLlmProxy_Build`, `KaeoLlmProxy_Modules_ModuleSSH`, …) so switching over will not
fork the existing build history.

### Enabling it

1. Project **Kaeo LLM Proxy → Versioned Settings**, show advanced options.
2. *Versioned settings* → **Enabled**, versioning mode **VCS**, format **Kotlin**,
   VCS root **Kaeo LLM Proxy (refs/heads/main)**, start directory `.teamcity`.
3. Apply. TeamCity commits its own generated `settings.kts` and a `pom.xml` next to it.

Step 3 is the part to watch. TeamCity does not adopt the hand-written file — it
overwrites it with a machine-generated equivalent, and that commit lands on `main`.
So **diff the commit before accepting it**: anything the generator could not express
gets dropped, and anything it disagrees with gets rewritten. If the diff is wrong,
revert the commit and fix the DSL rather than patching the generated output.

Two things the generated result will change on its own:

- **`env.REGISTRY_TOKEN`** is a *Token* parameter whose real value is
  `credentialsJSON:<uuid>`, a pointer into the server's credential store. That UUID is
  not readable over the REST API and is deliberately not guessed here, so the file
  carries a placeholder. After enabling, re-enter the registry token once on
  **Container Image → Parameters** and let TeamCity commit the real reference. Until
  you do, *Publish to registry* fails authentication.
- **`pom.xml`** is generated by TeamCity and is not checked in. It pins the DSL and
  Kotlin artifacts to the versions the server ships, which are not published to any
  public Maven repository, so a hand-written one cannot be verified. Leave it to the
  generator.

Once enabled, the UI still works: TeamCity writes `.teamcity/patches/**` for anything
changed through a web page instead of silently rewriting the DSL. Move those changes
into `settings.kts` and delete the patch files.

### What is deliberately not in the file

`teamcity.output.share`, `stage.keepVersions`, `env.SHARE_USER` and
`env.SHARE_PASSWORD` are owned by the `_Root` project and inherited by everything
under it. Re-declaring them here would shadow the parent and mean a change to `_Root`
no longer reaches this project, so only `output.subfolder` — which genuinely belongs
to Kaeo LLM Proxy — is declared.

## Re-provisioning

`scripts/setup-teamcity.ps1` is idempotent — re-running it updates the existing
project, VCS root, and all nine build configurations in place (steps, trigger,
feature, and agent requirements are replaced wholesale), creating any `Module:
<name>` configuration that is missing. Run it from any machine that
can reach the server:

```powershell
$token = Read-Host 'TeamCity API token'
$sharePassword = Read-Host 'Share password'
.\scripts\setup-teamcity.ps1 -TeamCityUrl https://teamcity.kaeo.us -Token $token -SharePassword $sharePassword
```

Defaults (share root, subfolder, GitHub URL, branch, retention) can be
overridden with the script's parameters. The token and share password are used
in memory only — never written to disk, logs, or the repository.

## Windows agent (required)

This application is Windows-only, and both agents currently attached to the
server are Linux containers, so the build configuration waits with
*"no compatible agents"* until a Windows agent is connected. The Windows agent
needs:

- Windows 10/11 or Windows Server with SMB access to
  `\\WIN25-SERVER\TeamCity Build Output`
- .NET SDK 11 (`winget install Microsoft.DotNet.SDK.11` or a direct installer).
  The solution targets `net11.0` throughout and there is no down-level target.
- *Not required:* the .NET Framework 4.8 Developer Pack. It is only needed to
  compile `src\Kaeo VS Extension`, which this build excludes. Build that project
  locally (or in its own future configuration) with Visual Studio 2026 Build
  Tools carrying the ".NET desktop build tools" workload.
- A TeamCity agent itself: download the installer/zip from
  `https://teamcity.kaeo.us/admin/agents.html` → *Install build agents*, then
  run `agent.bat install` (or the `.exe` installer) as the service account that
  can reach the share, and authorize the agent in the TeamCity UI

> **Note:** installing the agent and its prerequisites is a manual step for the
> machine's owner. The assistant that set up this pipeline does not install
> software on your machines without your explicit permission.

## Testing the steps locally

The step scripts run outside TeamCity too (from the repo root, with the .NET
SDK installed):

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ci\steps\build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File ci\steps\test.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File ci\steps\publish.ps1
$env:SHARE_USER = 'teamcity'; $env:SHARE_PASSWORD = '...'
powershell -NoProfile -ExecutionPolicy Bypass -File ci\steps\stage-output.ps1 `
	-ShareRoot '\\WIN25-SERVER\TeamCity Build Output' -Subfolder 'Kaeo LLM Proxy' -BuildNumber 1.0.0.0
```

`artifacts\` is git-ignored, so local runs never pollute the repository.