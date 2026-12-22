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
| Linux build | `Build (Linux)` (id `KaeoLlmProxy_BuildLinux`) — cross-platform compile check on the Linux agents |
| Trigger | VCS trigger on `refs/heads/main` — fires on every push (quiet period 0) |
| Build number | `1.0.0.<counter>` (matches `src/Version.props`) |
| Agent requirement | Windows only (see [Windows agent](#windows-agent-required)) |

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
   `win-x64`, matching the tray app's Visual Studio `FolderProfile`) of the tray
   app and the headless host — both already contain the web dashboard, since
   both reference the Web project. The self-contained outputs carry the .NET
   runtime, so they can be deployed to a machine without the SDK/runtime
   installed.
4. **Stage to output share** — `ci/steps/stage-output.ps1`: zips the publish
   outputs, writes `BUILD-INFO.txt`, and prunes old versions.

The version stamp (`-p:KaeoBuildNumber`) is passed as `%build.counter%` because
`Directory.Build.props` only accepts a plain integer for the revision part.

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

## Linux build

A second build configuration, `Build (Linux)`, runs on every push on the Linux
agents. It compiles the cross-platform surface — the headless host (which
pulls in Core, Infrastructure, Services, and Web) plus the portable `net11.0`
flavor of each module — via `ci/steps/linux-build.sh`.

It is a validation build: the tray app, the test project (WinForms, Windows
TFM), and the VS extension are Windows-only and are not built there, and
nothing is staged to the output share. Its value is catching cross-platform
compile breaks before they reach a release.

The modules are built with `-p:TargetFrameworks=net11.0` rather than
`-f net11.0`: `-f` restricts only the build, while restore still evaluates the
Windows flavor and fails on Linux with `NETSDK1100`.

The Linux agents need the .NET SDK installed (same requirement as the Windows
agent's SDK step).

### The Linux distributable

The Linux *package* is not produced by this build: the Windows build
cross-publishes the headless host for `linux-x64` (a framework-dependent
net11.0 app publishes identically from a Windows agent — the SDK pulls the
linux runtime packs from NuGet) and stages it as
`Kaeo LLM Proxy Headless <1.0.0.N> linux-x64.tar.gz` into the same versioned
share folder as the Windows zips. Keeping the share write on the Windows agent
avoids coupling the two builds — a Linux compile break never blocks Windows
staging.

The tar.gz is framework-dependent: the target machine needs the .NET 10
runtime (ASP.NET Core included). Because the archive is created on Windows,
the apphost may lack the executable bit after extraction — run
`chmod +x "Kaeo LLM Proxy Headless"` or start the app with
`dotnet "Kaeo LLM Proxy Headless.dll"`.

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
	BUILD-INFO.txt
```

`BUILD-INFO.txt` records the build number, VCS revision, configuration,
runtime, agent, and staging time. Folders older than the newest
`stage.keepVersions` builds are pruned automatically (only folders whose names
look like `1.0.0.N` are ever touched).

The same files are also archived as TeamCity build artifacts, so any build can
be retrieved from the server even after the share copy is gone.

### Promoting a release

When you want to upgrade, copy the contents of the version folder you want to
the deployment location. Nothing is deployed automatically.

## Re-provisioning

`scripts/setup-teamcity.ps1` is idempotent — re-running it updates the existing
project, VCS root, and build configuration in place (steps, trigger, feature,
and agent requirements are replaced wholesale). Run it from any machine that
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
- .NET SDK 10 or 11 (`winget install Microsoft.DotNet.SDK.10` or a direct
  installer)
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