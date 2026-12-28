# Cross-Platform + Web Dashboard Plan

**Goal:** Run Kaeo LLM Proxy (proxy + MCP + modules) on Windows, Linux, and macOS (incl. Apple
Silicon), managed through a Microsoft-stack web dashboard: **ASP.NET Core (Kestrel) Minimal APIs
+ static HTML + jQuery + AJAX**. No Blazor, no Razor postbacks, no SignalR — polling AJAX only.

**User decisions (locked):**
- Web route chosen over Avalonia desktop rewrite.
- Microsoft/IIS-oriented stack → ASP.NET Core/Kestrel (IIS-hostable on Windows, identical on Linux/macOS).
- UI style: **minimal HTML, heavy jQuery/JavaScript/AJAX**. No old-style postbacks.
- Standing rules: all toggles/defaults in config (never hard-coded); tolerate IOException on
  shared file/DB access; commit after each phase; never stage auto-generated BuildInfo.cs.

**Progress tracker** (update this table as phases land):

| Phase | Scope | Status | Commit | Notes |
|---|---|---|---|---|
| 1 | Cross-platform foundation (retarget, contracts, OS guards) | ✅ Done | 40f0fc1 | Engine net10.0; modules multi-target partial UI; tests 1029/1; linux-x64+osx-arm64 publish verified |
| 2 | Headless host + service extraction | ✅ Done | a18b6f1 | Controller internal (friend assemblies); headless modules not bundled yet; WebDashboard settings added ahead of Phase 3; linux-x64+osx-arm64 publish verified; runtime smoke HTTP 200 |
| 3 | ASP.NET Core JSON API | ✅ Done | d14e0f2 | Web project (FrameworkReference); dashboard started by hosts not controller (avoids circular ref); IModuleSettingsJson added (no module implements yet → 501); logs use timestamp-ticks cursor; settings PUT uses Save(); 11 endpoint tests + suite 1044/1; headless /api/status HTTP 200 |
| 4 | jQuery/AJAX dashboard UI | ✅ Done | a1f6e2e | wwwroot (index/css/app.js + local jQuery 3.7.1); 7 tabs, themed, token prompt; 2 new static-asset tests (suite 1046/1); headless asset smoke all 200; JS parsed clean; linux-x64+osx-arm64 publish carry wwwroot; browser click-through pending user |
| 5 | Windows tray integration + polish | ✅ Done | fc61cb4 | Tray Open Web Dashboard item + WinForms WebDashboard settings group; all 4 modules implement IModuleSettingsJson (shared helper, validation, CodeVector in-place copy + transactional save + engine invalidation); modules PUT 503 on IO/DB errors; 12 new tests (suite 1058/1); tray click-through pending user |
| 6 | Module packaging, signing & upload (.kaeomod) | ✅ Done | 78898ac | Reader/writer/signing/loader seam + CLI + MSBuild pack + upload UI; default AllowUnsigned; 17 new tests (suite 1075/1); fixed writer overwrite-on-rebuild |
| 7 | Remote runtime verification (SSH) | ✅ Done (macOS) | 320faa3 | Mac 172.20.0.14 (M5 Ultra VM, macOS 27.2.1 arm64) verified end to end; Linux not available → untested; SSH key auth broken on the Mac → password auth used; fixed memoryMb=0 off Windows + duplicate publish/ subtree in module packages |
| 8 | Docs | ✅ Done | — | Support matrix + headless/dashboard/IIS notes in README; settings.jsonc template documents WebDashboard/ProxySecurity/ModuleLoadPolicy/TrustedModuleKeys; docs/Module-Packaging.md |
| 9 | Access security (users, API keys, per-key model + MCP grants) | ✅ Done | 07db63f → 8282da2 | Users tab in both GUIs; Admin/Read Only roles; per-key model + MCP grants; Admin reveal/regenerate via AES-GCM envelope |

Legend: ⬜ Not started · 🟨 In progress · ✅ Done · ⛔ Blocked

---

## Architecture decisions

1. **Proxy stays on HttpListener.** 1,000+ tests cover it; the managed .NET implementation works
   on Linux/macOS for HTTP (the proxy is HTTP-only). Only `TimeoutManager` (Windows-only) and
   http.sys-specific error handling need OS guards. No Kestrel migration of the proxy itself.
2. **Dashboard = separate Kestrel host** in a new portable project `Kaeo LLM Proxy Web`
   (net10.0, `FrameworkReference Microsoft.AspNetCore.App`), on its own port
   (default `ListenPort + 1` = **11435**, configurable). Started by both the headless host and
   the Windows tray app. On Windows it *can* sit behind IIS (ANCM), but standalone Kestrel is
   the default everywhere — zero IIS dependency. **HTTP by default** (user terminates TLS at
      their load balancer); **optional HTTPS** via Kestrel with a supplied PFX certificate
      (path + password credential) when direct TLS is wanted. Both modes on every OS.
3. **New headless entry project** `Kaeo LLM Proxy Headless` (net10.0, Exe). The WinForms host
   project stays net10.0-windows and unchanged in behavior; a linux/macOS publish of a WinForms
   project is impossible, so the portable entry point is a separate exe sharing the same
   service controller.
4. **Service extraction:** the startup/lifetime logic currently in `TrayApplicationContext`
   (Serilog, 3× StatisticsService, PerformanceService, StreamMonitor, OllamaProxyHandler,
   ProxyServer, McpServerService, module start) moves into a portable
   `ProxyHostController` in **Services**. TrayApplicationContext becomes a thin GUI wrapper
   over it (tray icon, MainForm, UI-thread marshaling stay). Headless exe uses the same
   controller → identical behavior on every OS.
5. **Module UI contract de-WinForms-ified.** `IKaeoModule.CreateConfigPage()` and
   `IHelpModule.CreateHelpPage()` return `TabPage` today (deliberate old decision — superseded
   now that a second UI technology exists). Change:
   - Core becomes **net10.0** (no WinForms reference at all).
   - New optional `IModuleUi` in Core: `object CreateConfigPage(); object? CreateHelpPage();`
	 (object-typed at this one boundary; the Windows host casts to `TabPage`).
   - `IKaeoModule` keeps only the portable members; `IHelpModule` folds into `IModuleUi`.
   - Modules **multi-target** `net10.0;net10.0-windows10.0.22000.0`. UI folders compile only in
	 the windows inner build (`KAEO_WINDOWS_UI` define + conditioned `UseWindowsForms`).
	 The linux/macOS module DLL simply has no UI; headless host never asks for one.
   - `ModuleBuild.targets` copy glob already keys on `$(TargetFramework)`, so the Windows host
	 picks the windows module output and the headless publish picks the net10.0 output naturally.
	 Verify per-RID module embedding still works (moduledep resources).
6. **Security:** dashboard binds **loopback only by default**. Optional non-loopback bind
   requires a bearer token (`DashboardApiKey` setting; same pattern as the MCP server's
   `IsAuthorized`). Credentials API never returns secrets — names/metadata only. Separate `DashboardApiKey`
   (confirmed, not the MCP key); optional `RequireApiKey` forces the token even on loopback
   for load-balancer-fronted setups.
7. **jQuery 3.7.1 served locally** from `wwwroot/lib/` (no CDN — offline-friendly, no supply-chain
   surprise). Vanilla JS + jQuery AJAX; CSS variables for dark/light theming.
8. **Natives already cover all targets** (verified in NuGet cache): sqlite-vec, ONNX Runtime,
   LibGit2Sharp all ship linux-x64/arm64 + osx-x64/arm64. sqlite-vec has a brute-force fallback;
   LibGit2Sharp extraction filter must become RID-aware (git2-*.dll / libgit2-*.so / *.dylib).

9. **Module packages + signing (`.kaeomod`) — room made now, enforcement later.** Modules
   ship as signed packages with a distinct extension instead of loose DLLs:
   - `.kaeomod` = zip containing `manifest.json` (id, version, entry assembly, TFM/RID, min
     host version, SHA-256 hash per payload file), the payload files, and a detached
     `manifest.sig`. Signature covers the manifest; manifest hashes cover every payload file
     → tamper-evident end to end.
   - Signing = **ECDSA P-256** via built-in `System.Security.Cryptography` — cross-platform,
     zero new dependencies. (Authenticode rejected: Windows-only.)
   - Trust = public-key trust list (`TrustedModuleKeys` config/folder). Keygen + signing via
     headless CLI verbs (`--module-keygen`, `--module-sign`); a `dotnet tool` wrapper can come
     later.
   - Enforcement = `ModuleLoadPolicy` setting: `AllowUnsigned` (today's behavior, current
     default) / `Warn` / `RequireSigned`. **Every** module load — loose DLL, package, dashboard
     upload — routes through one `ModulePackageLoader` verification seam, so flipping the
     policy later is config-only, no code change.
   - Upload = `POST /api/modules/upload` (dashboard, jQuery FormData AJAX) → verify → extract
     to `Modules/{id}/{version}/` → load. Zip-slip, size-cap, and hash checks before anything
     touches disk. Unsigned packages are refused outright when policy is `RequireSigned`.

---

## Phase 1 — Cross-platform foundation

- [x] 1.1 `Directory.Build.props`: **deviation** — a plural `RuntimeIdentifiers` list forces every
	  project (incl. the Windows-only host/tests) to restore runtime packs for all RIDs → NETSDK1082.
	  Removed global RID props entirely; everyday build/test stays framework-dependent (unchanged
	  output paths). Cross-target via explicit `dotnet publish -r <rid>` on portable projects.
- [x] 1.2 Core → `net10.0`, drop `UseWindowsForms`. Added `IModuleUi` (object-typed); stripped
	  `CreateConfigPage` from `IKaeoModule`; folded `IHelpModule` into `IModuleUi` (deleted). XML docs
	  updated. **Extra:** added `System.Security.Cryptography.ProtectedData` 10.0.0 package (DPAPI type
	  left the WindowsDesktop framework) + `OperatingSystem.IsWindows()` guards in
	  `SecurityPassphraseConverter` Read/Write (CA1416 clean; graceful non-Windows degradation).
- [x] 1.3 Infrastructure → `net10.0`. **Deviation:** `Help/HelpPages.cs` used WinForms via implicit
	  global usings; `git mv` to host `UI/HelpPages.cs` (namespace preserved so MainForm resolves it).
- [x] 1.4 Services → `net10.0`. OS guards done: TimeoutManager wrapped in `IsWindows()`; ErrorCode==5
	  netsh branch guarded `IsWindows() && ErrorCode==5`; `McpServerHost` bind-failure message made
	  platform-aware (Unix: root/cap_net_bind_service hint).
- [x] 1.5 Modules → multi-target `net10.0;net10.0-windows10.0.22000.0`. **Deviation:** used **partial
	  classes** (portable partial + `UI/{Module}.Ui.cs` partial implementing `IModuleUi`) instead of a
	  `KAEO_WINDOWS_UI` define; `UI\**\*.cs` excluded from the net10.0 compile via conditioned
	  `Compile Remove`. `UseWindowsForms` conditioned on the windows TFM. Core logic untouched.
- [x] 1.6 Windows host (`MainForm.AddModuleTabs`/`AddModuleHelpPages`) discovers `IModuleUi` optionally
	  (`is not IModuleUi` skip), casts to `TabPage`, null-checks help. Module load-context unification
	  intact (single-TFM Core). `ModuleBuild.targets` module-side copy guarded to the windows TFM inner
	  build (no stray net10.0/outer copies).
- [x] 1.7 Code Vector Store: RID-aware native filter (`git2-*.dll` / `libgit2-*.so` / `libgit2-*.dylib`);
	  on-disk `runtimes/{rid}/native` fallback retained (the framework-dependent norm).
- [x] 1.8 Test project keeps windows TFM; no compile breaks; **suite green: 1029 passed / 1 skipped**.
- [x] 1.9 Cross-compile proof: `dotnet publish -r linux-x64` and `-r osx-arm64` for Services engine and
	  Code Vector module (net10.0) succeeded; natives verified (`libgit2-*.so/.dylib`, `libonnxruntime`,
	  `vec0`). Build solution: 0 warnings / 0 errors.
- [x] 1.10 Commit Phase 1.

**Verify:** Windows build 0/0; full suite green; linux/osx publish succeeds for every project.

## Phase 2 — Headless host + service extraction

- [x] 2.1 New `ProxyHostController` in Services: moved startup/shutdown logic out of
	  `TrayApplicationContext` (stats services, module activity bind, MCP service, perf service,
	  stream monitor, handler + heartbeat monitors, proxy server, module start, MCP start).
	  `StatusChanged`/`ProxyStartFailed` events; `StartProxy`/`StartAsync`/`StopAsync`/`IAsyncDisposable`.
	  **Deviation:** controller is `internal sealed` (service types are internal; exposed via
	  InternalsVisibleTo), not public.
- [x] 2.2 `TrayApplicationContext` → thin wrapper over the controller (tray icon, context menu,
	  MainForm visibility, UI-thread marshaling). Windows behavior preserved (text + MessageBox
	  feedback via events). Full tray click-through still needs user verification.
- [x] 2.3 New project `Kaeo LLM Proxy Headless` (net10.0, Exe): loads AppSettings + AppDatabase,
	  resolves passphrase/credentials, builds ModuleHost, runs the controller. Ctrl+C via
	  `Console.CancelKeyPress`, SIGTERM/SIGINT via `PosixSignalRegistration` (non-Windows).
	  Non-interactive passphrase via `KAEO_SECURITY_PASSPHRASE` env var → stored hash → legacy.
- [x] 2.4 OS-conditional startup: headless has no WindowsIdentity/UAC/runas/WinForms
	  ThreadException; single-instance console message + exit 1; distinct mutex
	  `Kaeo.LlmProxy.SingleInstance.Headless` (tray keeps `Global\...`) so both coexist.
- [x] 2.5 `WebDashboardSettings` block added (Enabled true, Port 0 = ListenPort+1,
	  ListenAddress localhost, ApiKey null, RequireApiKey false, Scheme Http, CertificatePath +
	  CertificatePassword). Deep-copied in `AppSettings.Clone`; clone-coverage test extended.
	  Dashboard host itself lands in Phase 3.
- [x] 2.6 DPAPI passphrase fallback reused from tray Program (legacy hash + warning on
	  non-Windows); headless degrades with a warning when no passphrase source is available.
- [x] 2.7 Tests: 4 `ProxyHostControllerLifecycleTests` (real HttpListener, ephemeral ports,
	  bind-failure path) — all pass. Headless runtime smoke: exe binds proxy, HTTP 200, clean stop.
- [x] 2.8 Commit Phase 2 (a18b6f1).

**Verify:** solution build 0/0; suite 1029 passed / 1 skipped; headless runtime smoke green;
linux-x64 + osx-arm64 framework-dependent publish succeed. Windows tray click-through + interactive
Ctrl+C drain deferred to user Windows-first runtime (drain covered by controller StopAsync tests).

**Deviations / follow-ups:** headless does not yet bundle modules (ModuleBuild.targets is
Windows-TFM-only); module load-context unification at headless runtime unverified. Address when
modules are needed cross-platform (Phase 5/6).

## Phase 3 — ASP.NET Core JSON API

- [x] 3.1 New project `Kaeo LLM Proxy Web` (net10.0, FrameworkReference
	  Microsoft.AspNetCore.App). `WebDashboardHost(AppSettings, ProxyHostController)` builds a
	  WebApplication: Kestrel on configured port, JSON camelCase, static files from wwwroot,
	  HTTP or HTTPS per config (X509CertificateLoader PFX load when Https), bearer-token auth
	  middleware when non-loopback or RequireApiKey.
- [x] 3.2 Minimal API endpoints (all JSON, no Razor):
	  - `GET /api/status` — proxy running/port/uptime, version, module list+state, dashboard auth mode
	  - `POST /api/proxy/start` · `POST /api/proxy/stop`
	  - `GET /api/logs?source=proxy|mcp|nonproxied&after={id}&limit={n}` — incremental poll
	  - `GET /api/stats` — aggregates per source
	  - `GET/PUT /api/settings` — whitelisted AppSettings subset; PUT validates + `Save()` +
		`ApplyRuntimeSettings`; never exposes passphrase/secrets
	  - `GET/POST/PUT/DELETE /api/mappings` — model mappings CRUD (AppDatabase)
	  - `GET/POST/DELETE /api/credentials` — **names + metadata only**, secret write-only
	  - `GET /api/modules` · `POST /api/modules/{id}/toggle`
	  - `GET/PUT /api/modules/{id}/config` — module settings as JSON (new optional
		`IModuleSettingsJson` contract; each module implements over its existing config object)
	  - `GET /api/mcp` — MCP server status + registered servers
- [x] 3.3 Auth: loopback → open; non-loopback → `Authorization: Bearer {DashboardApiKey}` on
	  every /api route (constant-time compare, same style as McpServerHost.IsAuthorized).
- [x] 3.4 Wire dashboard start into both host entry points (headless + tray), NOT controller (circular-ref avoidance); tray menu item
	  "Open Web Dashboard" launches the default browser.
- [x] 3.5 Endpoint tests: real Kestrel on ephemeral port (xunit, same style as existing
	  HttpListener E2E tests) — status, logs polling, mappings CRUD round-trip, settings PUT
	  validation, auth rejection without token, RequireApiKey-on-loopback enforcement, credentials never
      leak secrets; HTTPS smoke with a self-signed test cert.
- [x] 3.6 Commit Phase 3.

**Verify:** solution build 0/0; suite **1044 passed / 1 skipped** (incl. 11 new endpoint tests);
headless runtime smoke `/api/status` → HTTP 200 (proxy on free port, dashboard on port+1).

**Deviations / follow-ups:**
- Dashboard owned by host entry points, not controller (circular-ref avoidance; see 3.4).
- `IModuleSettingsJson` contract added in Core but **no module implements it yet** →
  `/api/modules/{id}/config` returns 501 until modules are retrofitted (Phase 5/6).
- Logs incremental poll uses a **timestamp-ticks cursor** (`after={ticks}`), not a numeric id —
  RequestLog has only RequestId (GUID) + Timestamp, no monotonic numeric id.
- Settings PUT calls `Save()` only (file-based settings). `ApplyRuntimeSettings` is a DB overlay
  applied at host startup, not on every PUT; whitelisted fields persist via settings.jsonc.
- `WebDashboardHost` is internal; Web grants InternalsVisibleTo to tray/headless/Tests, and
  Core/Infrastructure/Services grant InternalsVisibleTo to Web. Auth also accepts
  `X-Dashboard-Api-Key` header and `api_key` query token.

## Phase 4 — jQuery/AJAX dashboard UI

- [x] 4.1 `wwwroot/`: `index.html` (single page, tab navigation), `css/app.css` (CSS variables,
	  dark/light + auto), `js/app.js` (jQuery 3.7.1 local in `lib/`). No frameworks, no build
	  step, no postbacks — every interaction is `$.ajax` JSON.
- [x] 4.2 Tabs:
	  - **Dashboard** — status cards (proxy/MCP/modules), uptime, quick start/stop buttons
	  - **Requests** — live log table, 2s incremental AJAX poll (`after={lastId}`), source
		filter, expandable request/response bodies, pause toggle
	  - **Models** — mappings table with add/edit/delete dialogs (jQuery UI or hand-rolled modal)
	  - **Credentials** — list/add/delete; secret fields write-only
	  - **Modules** — cards with enable/disable toggles + per-module JSON config form generated
		from `/api/modules/{id}/config`
	  - **Settings** — grouped form bound to `/api/settings`, save via PUT, validation errors inline
	  - **MCP** — server status + registered servers
- [x] 4.3 Theming: CSS variables + `prefers-color-scheme`, manual toggle persisted in
	  localStorage (mirrors the app's theme-override preference pattern).
- [x] 4.4 Error handling: AJAX failure → toast/banner with the server's JSON error; 401 →
	  token prompt (stored sessionStorage); never swallow errors silently.
- [ ] 4.5 Manual verification checklist (Windows): every tab loads, CRUD round-trips, live logs
	  update, theme switch, auth flow with token. **Deferred to user browser click-through**
	  (no browser in the agent environment); automated serving/syntax verified instead.
- [x] 4.6 Commit Phase 4.

**Verify (automated):** solution build 0/0; suite **1046 passed / 1 skipped** incl. 2 new
static-asset tests (index at `/`, app.js/css/jQuery served); headless runtime smoke: `/`,
`/js/app.js`, `/css/app.css`, `/lib/jquery-3.7.1.min.js`, `/api/status` all HTTP 200; app.js
parsed clean (Esprima); linux-x64 + osx-arm64 publish carry the full wwwroot. Interactive
browser click-through (no console errors, all tabs functional) pending user Windows runtime.

**Notes:** wwwroot ships as transitive `Content` from the Web project into every host output;
`UseDefaultFiles` added so `/` serves index.html. Model edit dialog preserves advanced fields
via a full-JSON merge; settings form is schema-driven and omits blank write-only secrets.
Request log `status`/`upstreamType` enums arrive as numbers (no string-enum converter) — the
UI maps them. MCP tab is read-only (settings managed via tray/settings file).

## Phase 5 — Windows tray integration + polish

- [x] 5.1 Tray context menu: "Open Web Dashboard" (disabled until the host is listening; tooltip
	  shows the URL), existing item renamed "Open Desktop Dashboard"; WinForms dashboard remains
	  fully functional (both UIs coexist; web is additive).
- [x] 5.2 Settings dialog (WinForms): new WebDashboard group (enabled/port/address/scheme/cert/
	  cert-password/require-key/api-key + live URL preview + explicit Save). Follows the existing
	  Designer/system-color pattern (the VS-theme-brush GUI rule targets the VS Extension; the tray
	  app has no custom theme and no hardcoded colors were added). Validation: port 0–65535,
	  address required, Https requires PFX path, RequireApiKey requires a key; TryPersist revert on
	  failure; restart-application notice (dashboard is host-owned).
- [x] 5.3 First-run: tray logs "Web dashboard available at {Url}"; headless prints `[dashboard] {url}`
	  (both landed with Phase 3 host wiring).
- [x] 5.4 Full suite + Windows build green: solution 0 warnings/0 errors; suite **1058 passed / 1
	  skipped** (1046 baseline + 12 new ModuleSettingsJsonTests). User tray/browser click-through
	  deferred to user.
- [x] 5.5 Commit Phase 5.

**Module JSON retrofit (Phase 3 deviation, landed here):** all four modules now implement
`IModuleSettingsJson` via shared `ModuleSettingsJson` helper (Core): camelCase + string enums,
full-object round-trip, range/enum validation before persist. CodeVector copies onto the live
settings instance (engines hold the reference), saves all 23 keys in one transaction
(`CodeVectorRepository.SaveSettings`, shared `SettingsToValues` mapping now also used by the
WinForms page and including `default_collection`), then runs the same engine invalidations as
the config page. Dashboard modules PUT maps IOException/DbException → 503.

## Phase 6 — Module packaging, signing & upload

Room made now; default policy stays `AllowUnsigned` until the user flips it — no behavior
change on day one, but the format, seam, and upload path all exist.

- [x] 6.1 `ModulePackageLoader` seam (Infrastructure) + ModuleHost retrofit: ImportAsync routes
      packages through PreparePackage and loose DLLs through CheckLooseAssembly; startup reload
      re-verifies extracted packages (VerifyRegisteredAssembly) so post-install tamper blocks load.
- [x] 6.2 `.kaeomod` reader/validator: manifest schema + path-segment validation, per-file SHA-256,
      zip-slip rejection (name + containment checks), 256 MB package / 128 MB entry / 512 MB
      uncompressed / 4096 entry caps, manifest-coverage exactness, extraction to
      `Modules/{id}/{version}/` (sanitized segments).
- [x] 6.3 ECDSA P-256 (IEEE P1363 signatures) keygen/sign/verify; key id = SHA-256(SPKI)[..16];
      trust list `TrustedModuleKeys` (base64 DER SPKI); headless CLI `--module-keygen`,
      `--module-pack`, `--module-sign` (offline verbs, run before host startup).
- [x] 6.4 `ModuleLoadPolicy` (AllowUnsigned default / Warn / RequireSigned) + registry columns
      signature_state/signer_key_id (schema + migration); states in import logs, /api/modules,
      and dashboard badges. Invalid/untrusted signatures always rejected regardless of policy.
- [x] 6.5 `ModuleBuild.targets` PackModulePackage target: net10.0 module output →
      `bin\{Config}\packages\{Assembly}.kaeomod` via headless CLI; `$(ModuleSigningKey)` signs;
      `$(PackModuleOnBuild)=false` opts out; skips gracefully until headless host is built.
      **Fix:** writer now overwrites an existing package (ZipArchiveMode.Create refuses existing
      files → every rebuild after the first failed with MSB3073).
- [x] 6.6 `POST /api/modules/upload` (multipart, per-endpoint body-cap lift + FormOptions cap,
      temp copy always deleted, IO/DbException → 503); Modules tab Upload button (FormData AJAX,
      401 re-prompt) + signed/unsigned/invalid badges + signer key row.
- [x] 6.7 Tests: 13 ModulePackagingTests (round-trip, signed trust + keyId, tampered payload,
      wrong key, tampered manifest, zip-slip, stowaway file, phantom hash, all 3 policies,
      post-install tamper, rebuild overwrite) + 4 ModuleUploadEndpointTests (real WebSearch DLL
      upload→verify→load round-trip, RequireSigned refusal, non-multipart, corrupt package).
      Suite **1075 passed / 1 skipped**.
- [x] 6.8 Commit Phase 6.

**Verify:** suite green; signed package loads; tampered package refused; policy flip is
config-only.

## Phase 7 — Remote runtime verification  ✅ done on macOS; Linux untested

- [x] 7.1 Mac provided (172.20.0.14, "Apple M5 Ultra (Virtual)", macOS 27.2.1 / Darwin 27.2.0,
	  arm64, user `test`). SSH **key** auth does not work on that host → used password auth via
	  `plink`/`pscp`. No Linux box was available, so `linux-x64`/`linux-arm64` stay untested.
- [x] 7.2 Published self-contained `osx-arm64`, tarred + `pscp` to `~/kaeo-run`. Verified:
	  dashboard login, all 13 authenticated GET endpoints, proxy `/api/tags` + `/v1/models`,
	  proxy/MCP/web-server start-stop-restart, web-traffic rows, HTTPS from a PEM credential,
	  MCP `initialize` + `tools/list` (13 tools).
- [x] 7.3 Natives confirmed on arm64: ONNX embedding load and sqlite-vec via the Code Vector
	  tools (`code_status`, `code_list_collections`), LibGit2Sharp mirror init via the same module.
	  SSH module reports `isRunning: true` (connect-out not exercised — no target host).
	  `kaeo.websearch` / `kaeo.codevector` report `isRunning: false` because their indexing engine
	  is created lazily — that is the lazy-start state, not a load failure.
- [ ] 7.4 Optional: install .NET SDK in user-space on the Mac and run the full xunit suite there.
	  Not done — the suite was run on Windows instead.
- [x] 7.5 CI: GitHub Actions skipped (user decision) — TeamCity to be set up by user later.
	  (A TeamCity pipeline definition can be added to the repo later when ready.)
- [x] 7.6 Two defects surfaced and fixed: `/api/status` reported `memoryMb: 0` off Windows
	  (`WorkingSet64` fallback) and a plain `dotnet publish` without `-o` left a `publish/`
	  subtree inside module output that the `.kaeomod` packer shipped twice (`RemoveDir` added to
	  `ModuleBuild.targets`). Committed as `320faa3`.

**Verify:** Mac smoke script green (`REVEAL_OK`, `REGEN_OK`, `/api/status` healthy); portable
module packages rebuilt and uploaded; `kaeo.ssh` running.

## Phase 8 — Docs

- [x] 8.1 README: cross-platform support matrix, headless usage (`Kaeo LLM Proxy Headless`),
	  dashboard guide (port, auth, tabs), IIS-hosting note for Windows.
- [x] 8.2 settings.jsonc template: new WebDashboard + ProxySecurity + ModuleLoadPolicy /
	  TrustedModuleKeys blocks with comments. Verified a fresh launch generates the template and
	  a second launch parses it with 0 warnings and 0 corruption entries.
- [x] 8.3 Module packaging/signing guide (`docs/Module-Packaging.md`): .kaeomod format, manifest
	  fields, hash/signature verification, keygen/sign CLI, trust list, upload, policy modes.
- [x] 8.4 Commit Phase 8.

## Phase 9 — Access security (users + API keys) ✅

User-requested feature (2026-11-25): API-key access security for the proxy with per-key model
access control, plus a Users tab in the web dashboard (name/email contact records, create/delete
keys). Separate from the dashboard's own X-Dashboard-Api-Key auth.

- [x] 9.1 Core models: `ProxyUser` / `ProxyApiKey` (`Core/Models/ProxyAccess.cs`);
      `ProxySecuritySettings.RequireApiKey` (default false) on AppSettings + Clone coverage.
- [x] 9.2 DB: `proxy_users` / `proxy_api_keys` tables (SHA-256 `key_hash` UNIQUE, prefix,
      allowed-models JSON), migration entries, CRUD with cascade delete.
- [x] 9.3 `ProxyAccessService`: keygen (`kaeo-` + 48 hex), SHA-256 hashing, 5 s auth cache
      (positive + negative), 60 s-throttled LastUsed writes, `IsModelAllowed` (empty list = all,
      case-insensitive), `InvalidateCache` on every dashboard mutation.
- [x] 9.4 Handler gate: 401 when RequireApiKey and no/invalid/disabled key (health `/`,
      `/api/version`, OPTIONS, scalar stay public); `x-api-key` or Bearer accepted; AsyncLocal
      principal; per-model 403 (`model_access_denied`) at client-model extraction points
      (tags/v1models/ps filtering, show, generate, chat, embeddings, compact, passthrough —
      passthrough checks the client's OriginalModel, rethrows denial past its 502 catch-all);
      `kaeo-` client credentials never relayed upstream.
- [x] 9.5 Dashboard API: `/api/users` CRUD, `/api/users/{id}/keys` (plaintext returned ONCE),
      `/api/keys/{id}` PUT/DELETE; `proxySecurity.requireApiKey` in settings view/PUT (live,
      no restart).
- [x] 9.6 Users tab UI: user cards, add/edit/disable/delete users, create key (one-time reveal
      + copy), per-key model checkboxes from mappings, edit/delete keys; settings toggle.
- [x] 9.7 Tests: ProxyAccessServiceTests (12), ProxyAccessGateTests (14), WebUsersEndpointTests (7);
      AppSettingsCloneTests extended. Full suite 1108 passed / 1 skipped; solution build clean.
- [x] 9.8 Commit Phase 9 — `07db63f`.
- [x] 9.9 Windows GUI parity follow-up (2026-11-25): native Users tab now supports user CRUD,
      enable/disable, key create (one-time reveal/copy), delete, per-key model permissions, and
      Require API Key setting; shares controller access service/cache and uses rollback-aware save.
      Full Release solution build: 0 warnings/errors; tests 1108 passed / 1 skipped.
- [x] 9.10 Web dashboard roles follow-up: separate Admin and Read Only keys, server-side log-only
      authorization for Read Only, role-aware UI, secure write-only settings/revocation, and key
      configuration validation. Endpoint tests cover allowed/denied access, revocation, and invalid
      key combinations; README documents loopback authentication behavior. (Commit `c70f545`.)
- [x] 9.11 Optional per-user dashboard login (username + password, Admin/Read Only role) reusing
      proxy users; PBKDF2 via PasswordHasher; cookie sessions; rate-limited login. Commit `78c6299`.
- [x] 9.12 Login-only dashboard gate (user request: real login page, everything locked; API keys
      are model-only and NEVER grant dashboard access; Modules merged under the MCP tab):
      - Dashboard key settings (ApiKey/ReadOnlyApiKey/RequireApiKey) removed everywhere
        (Core/Web/WinForms/tests/README); `DashboardAuth` is cookie-session only and re-validates
        the user (enabled/login-enabled/password-hash claim) on every API request.
      - `WebDashboardHost` gate: unauthenticated /api → 401 JSON (read-only violations → 403);
        unauthenticated page GET → 302 `/login.html`; public assets limited to login page,
        favicon, css/lib. Login rate limit 5/min per IP → 429.
      - New `wwwroot/login.html` + `js/login.js`: sign-in page + first-run loopback-only
        "create administrator" setup (POST /api/auth/setup, 409 once any login exists).
      - `index.html`/`app.js`: Modules tab removed, module cards + toolbar live inside the MCP
        tab (loaders.mcp loads both); 401 → redirect to login; Sign out button; read-only role
        hides all tabs except Requests/logs.
      - WinForms parity: Users tab editor gains Dashboard login fields (enable, username,
        password, role) + Dashboard column; MainForm dashboard key controls replaced by a
        login-only note.
      - Tests reworked to login-only (shared `DashboardTestSession` helper; anonymous +
        signed-in clients per bundle; new tests: anonymous 401/302, public login assets,
        proxy-key-never-grants-dashboard, first-run setup lockout, read-only revocation,
        upload without session 401). Suite **1115 passed / 1 skipped**; Release build 0 errors;
        app.js + login.js parse clean (Esprima).
- [x] 9.13 Multi-instance default + login toggle (user request: drop the 1-app limit, port
      settings in both GUIs, login screen on/off setting). Commit `fd5ec94`.
      - **Bug fixed:** `AllowMultipleInstances` is DB-backed ([JsonIgnore]) but both hosts
        checked it BEFORE `ApplyRuntimeSettings(database.LoadRuntimeSettings())` → the setting
        never worked and the mutex was always enforced. Runtime settings now load first.
      - Default flipped to **true**; new nullable `allow_multiple_instances_v2` column
        (NULL → true) because legacy rows only ever held the unreachable old default;
        both columns written on save. Checkbox in WinForms Settings + web Settings → Proxy.
      - New `WebDashboardSettings.RequireLogin` (default true): off = anonymous full admin,
        applies live (gate reads settings per request); login.js redirects to `/` when off;
        `/api/auth/me` → `loginRequired`, `/api/auth/status` → `requireLogin`, authMode
        login/open. Checkbox in WinForms Web dashboard group + web Settings → Web dashboard.
      - **Bug fixed:** web settings PUT only wrote settings.jsonc; DB-backed runtime settings
        now also persisted via SaveRuntimeSettings (IOException/DbException → warning, degrade).
      - Port settings already existed in both GUIs (WinForms `_txtWebDashboardPort`, web
        `webDashboard.port`) — no change needed.
      - Tests: clone non-default coverage, schema v2 column + save/reload theory + legacy-NULL
        fact, RequireLogin toggle endpoint test, runtime-settings persistence test.
        Suite **1120 passed / 1 skipped**; Release build 0 errors; JS parse clean (Esprima).
- [x] 9.14 Usage tab (user request: Read Only sees own token consumption day/week/month by
      model or aggregate with chart + this/last month; Admin sees everyone + usage-by-user
      all/selectable; both get by-day table with expandable per-model detail). Commit `7b8309c`.
      - **Core gap closed:** requests had tokens but no user attribution. New `user_id` column
        on all three request tables (baseline DDL + reconcile + INSERT); `RequestLog.UserId`
        set at the access gate from `ProxyAccessPrincipal.User.Id` (null = open proxy /
        pre-gate / historical → "Unattributed").
      - `AppDatabase.QueryTokenUsage(fromUtc, toUtc, userId?)`: GROUP BY local day/model/user;
        token-bearing rows only; total fallback prompt+completion; "O"-format lexicographic
        range. Existing SELECT readers untouched (no ordinal shifts).
      - `GET /api/usage` (DashboardEndpoints.Usage.cs): from/to yyyy-MM-dd (default this month,
        max 366 days), groupBy day|week|month (Monday weeks, continuous empty spans), model
        filter, userId all|me|<id>. Read Only forced to own callerId (401 if no identity);
        users list admin-only. Response: buckets/byModel, days/models detail (incl. cached +
        reasoning), byUser desc, totals. IOException/SqliteException → warning + 503.
      - Web: Usage nav + section; ES5 module in app.js (period presets, stacked SVG chart with
        nice-max gridlines/tooltips/label stepping/resize, stable model palette, legend,
        summary cards, admin by-user share bars, expandable day rows). Read-only role gating
        extended to Requests + Usage. CSS uses theme vars only.
      - Tests (11 new): schema baseline + legacy DROP COLUMN reconcile; query contract
        (grouping/sums, zero-token exclusion, total fallback, user filter, inclusive/exclusive
        range); endpoint read-only self-pinning, admin scopes/month buckets/model filter,
        400s; gate chat-log attribution via raw SQL poll.
        Suite **1131 passed / 1 skipped**; Release build 0 errors; app.js parse clean (Esprima).
- [x] 9.15 Requests overhaul (user request: newest at top; fresh load pulls the full logged
      time frame, not the ~7-row in-memory window; Read Only sees only their own requests).
      Commit `ca41381`.
      - Root cause: `/api/logs` served only the in-memory queue (capped ~500, bodies trimmed)
        and the web view fetched `after=0` oldest-first, appending at the bottom.
      - `/api/logs` without `after` → `AppDatabase.QueryRecent(take, source, userId?)`
        newest-first from the DB (full retention); `nextAfter` = newest ticks. With `after` →
        unchanged incremental in-memory contract (oldest-first, strictly newer).
      - Read Only: SQL `user_id` filter on fresh loads + `UserId` filter on polls; 401 without
        identity; MCP/non-proxied options hidden in the source picker (unattributed traffic).
      - New `GET /api/logs/detail?source=&timestamp=` → `LoadFullLogEntry` (full bodies/headers
        on demand); read-only gets 404 for others' entries; 400 bad timestamp; 503 IO/Sqlite.
        Web modal shows "Loading full entry…" then renders full or falls back to the summary.
      - `QueryRecent(count, source, userId?)` newest-first; `LoadRecent`/`LoadFullLogEntry`
        SELECTs append `user_id` (no ordinal shifts); `StatisticsService.CreateInMemoryCopy`
        now carries `UserId` (was dropped — would have broken live read-only filtering).
      - Web: initial rows appended newest-first; polls prepend reversed; trim removes oldest
        (bottom). `applyLogSourceRole()` rebuilds the source picker per role.
      - Tests (7 new): QueryRecent newest-first/user filter/source scoping, LoadRecent UserId
        round-trip; endpoint fresh-load-from-DB, read-only list+poll scoping, detail
        bodies/404/400. Existing incremental test switched to explicit `after=0`.
        Suite **1138 passed / 1 skipped**; Release build 0 errors; app.js parse clean (Esprima).

- [x] 9.16 Requests Requestor column (user request: after Time show who made each request,
      using the email local part instead of the API key; blank when unknown).
      Commit `b2265fb`.
      - `RequestLog.Requestor` is non-persisted (derived, not stored); resolved from
        `proxy_users.email` at serialization time and attached on fresh/incremental/detail
        responses.
      - `index.html` adds a `Requestor` header immediately after `Time`; `app.js` renders it
        (blank for unattributed requests).
      - Tests (1 new) + suite **1139 passed / 1 skipped**.

- [x] 9.17 Web GUI login recovery for disabled accounts (user bug: admin account locked out
      after an attempted password change). Commit `a4b1ed0`.
      - Root cause: the admin `proxy_users` row had `is_enabled = 0`, but login rejected
        disabled accounts with the same generic "username or password is not valid" message,
        so changing the password never fixed it. A temporary MSTest probe dumped the live DB
        to confirm `is_enabled = 0` / `dashboard_login_enabled = 1` (probe removed after use).
      - `AppDatabase.FindProxyUserByDashboardUsername` no longer filters on
        `dashboard_login_enabled = 1` so the login endpoint can distinguish account state.
      - Login verifies the password first (preserves anti-enumeration), then returns 403
        "This account is disabled…" or 403 "Dashboard sign-in is not enabled…".
      - Windows `UserEditorDialog` gains an "Account enabled" checkbox (bound to `IsEnabled`);
        `EditSelectedUser` no longer force-restores the stale enabled state after the editor
        returns; `ToggleSelectedUser` confirms before disabling a user that can sign in.
      - Tests (1 new): disabled accounts are 403 only after the correct password (wrong
        password stays 401); dashboard-login-disabled is distinctly 403.
        Suite **1140 passed / 1 skipped** (`KAEO_VERIFY_DB` unset → real-DB test skipped).
- [x] 9.18 Models tab UX overhaul + full-height table containers (user request: cap Upstream
      Model at ~48 chars, drop Upstream URL, restore Instruction Set for Windows-GUI parity,
      move the action buttons above the table with Refresh right-aligned, make containers fill
      the window and scroll on Y, single-click select / double-click edit).
      - `index.html`: Models toolbar is now Add / Remove / Duplicate / Configure / Toggle
        enabled (last four disabled until a row is selected) with `Refresh` in a
        `.toolbar-right` group; columns are Enabled, Proxy name, Upstream model, Instruction
        set, Type, Credential, Hidden. Requests / Models / Credentials containers gained
        `table-fill`. `<body class="dashboard">` scopes the full-height layout so the login
        page keeps its centered card.
      - `app.css`: `body.dashboard` is a 100vh flex column (`main` and the active tab are
        flex columns with `min-height:0`), `.table-wrap.table-fill` is
        `flex:1 1 auto; min-height:120px; overflow:auto`, `td.truncate` is
        `max-width:48ch; overflow:hidden; text-overflow:ellipsis; white-space:nowrap`, plus
        `#mapping-table tbody tr { cursor:pointer }` and a `.selected` accent tint. Row
        padding untouched so rows do not grow.
      - `app.js`: `mappingCache` + `selectedMappingId` (selection is Id-based, so it survives
        refresh) drive `updateMappingButtons()`; `truncateText()` clips to
        `UPSTREAM_MODEL_MAX_CHARS = 48` with the full value kept in `title`;
        `duplicateSelectedMapping()` mirrors the Windows GUI (`name - Copy`, `name - Copy 2`,
        `delete copy.id` so POST assigns the next Id); `toggleSelectedMapping()` PUTs a flipped
        `isEnabled`; delegated `click` selects and `dblclick` opens Configure.
      - The edit dialog gained an `Instruction set` input backed by a datalist fed from the new
        `instructionSets` projection on `GET /api/settings` (name + description only — the
        instruction text never leaves the app).
      - Verified in headless Edge (layout probe, no browser automation available): no
        page-level X/Y scrollbars on any of the 8 tabs, Requests/Models/Credentials tables end
        16px above the viewport bottom, `overflow-y:auto` on those containers, and
        `truncateText` turns a 69-char model name into exactly 48 chars ending in `…`.
      - Tests (1 new): `Settings_Get_ExposesInstructionSetNamesOnly` asserts the names/
        descriptions are exposed and the instruction text is not. Suite **1141 passed /
        1 skipped**.
- [x] 9.19 macOS validation (Phase 7 start). The test host has no internet and no .NET SDK, so
      the Windows box cross-published a self-contained `osx-arm64` build
      (`dotnet publish … -r osx-arm64 --self-contained true`), which was copied over and run
      directly — no SDK needed on the target.
      - Environment: macOS 27.2.1, arm64 (VM), 8 cores / 18 GB, 16 GB free.
      - Boots clean on macOS: proxy on `localhost:11434`, dashboard on `http://localhost:11435`,
        `Data/` created with `settings.jsonc`, the SQLite DB (+ WAL/SHM), and the Serilog
        app/startup logs. Nothing in `run.log` but the four normal startup lines.
      - Auth: anonymous `GET /` → 302 to `/login.html`; loopback `POST /api/auth/setup` creates
        the admin; cookie session then serves `index.html` (9323 bytes, contains the 9.18
        toolbar markup). `/api/auth/status` flips `setupRequired` → `loginEnabled`.
      - Access security: `/api/settings` now returns `instructionSets` (name + description, no
        instruction text). A key scoped to `["alpha-model"]` returns exactly one entry from
        `/v1/models`; requesting `beta-model` with it is `403 model_access_denied`; an
        unreachable upstream is `502`. `requireApiKey` is `false` by default (documented,
        deliberate — see `ProxySecuritySettings`), so an anonymous `/v1/models` still lists
        everything until the operator turns enforcement on.
      - Roles: a Read Only dashboard login gets 403 on `/api/settings` and `/api/users`, and
        `/api/logs` returns only its own 2 requests (newest first); `/api/usage` returns
        `scope: "self"` with the full `buckets`/`byUser`/`totals` shape, admin gets the same
        shape unscoped.
      - Log attribution: entries carry `userId` + the derived `requestor` (`alice`, the email
        local part). There is no `apiKeyId` column — `RequestLog` persists `UserId` only and
        resolves `Requestor` at serialization, which is what the user asked for (a link to the
        user, not the key).
      - Lifecycle: `/api/proxy/stop` closes 11434, `/api/proxy/start` brings it back.
      - Not testable there: the test project targets `net10.0-windows10.0.22000.0`, so the
        suite cannot run on macOS; `/api/modules` is empty because no `.kaeomod` packages were
        published for osx-arm64; the MCP server has no dashboard toggle (Windows GUI only).
      - README gained a "Running headless on Linux / macOS" section (cross-publish commands,
        `Data/` layout, loopback-only first-run setup, `--module-pack`/`--module-sign`), and
        `artifacts/` is now gitignored. Both documented publish commands were executed.
- [x] 9.20 Users tab key rows (user report: only one API key's Edit/Delete buttons were
      reachable, and the user-level Delete button escaped the card).
      - Cause: each key was one nowrap `kv` line — `.k` (label + prefix) and `.v` (scope list +
        last-used timestamp, `word-break:break-all`). The long `.v` text forced the line wider
        than the 280px card track, so the buttons were pushed outside the card and the card
        grid track overflowed, which also pushed the 4-button user-level `.actions` row out.
      - `app.css`: `.card .actions` gained `flex-wrap: wrap`; the key block is now two lines —
        `.key-head` (`.key-name` ellipsised + `.key-prefix` + right-pinned `.key-actions`) and
        `.key-meta` (models · last used, wraps). Dashed separator between keys.
      - `app.js`: `renderUsers` emits the new `key-head`/`key-name`/`key-prefix`/`key-actions`/
        `key-meta` structure; the `keyDialog` / delete-confirm handlers are unchanged.
      - Verified with a Chrome CDP probe (see 9.21) against 2 users / 4 keys including a long
        label and a 5-model scope list: every card and key row has `scrollWidth == clientWidth`,
        each key row exposes 2 visible buttons with both inside the card bounds, and 0
        user-level buttons fall outside the card (`actions` row wraps to 77px tall).
- [x] 9.21 Usage tab day-detail rows stopped expanding after a filter change (user report).
      - Cause: `renderUsageDays` used `$('#usage-day-table tbody')` — a *descendant* selector.
        The expanded detail row contains its own `.usage-model-table` with a `<tbody>`, so from
        the second render on the selector matched 3 tbodies. `.empty()` then `.append($row)`
        appends the same jQuery objects to every target, and jQuery **clones** for all but the
        last target — the clones land in the visible outer tbody *without* the click handler,
        while the originals go into the detached inner tbodies. Result: rows render but never
        toggle.
      - Fix: `$('#usage-day-table').children('tbody')` (direct child only) with a comment
        explaining why. No other renderer is affected — `log-table`, `mapping-table` and
        `credential-table` have no nested tables.
      - Verified with a Chrome CDP harness (headless Chrome + `Runtime.evaluate`, since
        `--dump-dom`/`--screenshot` reject a positional URL in Chrome 158 and PowerShell's
        `Start-Process` does not quote array arguments containing spaces): clicking a day row
        toggles the detail before *and* after changing Period and Group by
        (`detailHidden=false` / caret `▾` on open, `true` / `▸` on close). Before the fix the
        post-filter clicks did nothing at all.
      - Release build 0 warnings / 0 errors; suite **1141 passed / 1 skipped**. `app.js` and
        `app.css` redeployed to the macOS test host.
- [x] 9.22 Upstream `400 invalid_parameter_error` "The content field is a required field"
      (user report: started seeing it from the proxy).
      - Provider fingerprint: `{"error":{"code":"invalid_parameter_error","param":null,...},
        "id":"chatcmpl-..."}` is Alibaba DashScope / Qwen Cloud. The local `settings.jsonc` maps
        `QC Qwen 3.8 Flash` / `QC Qwen 3.7 Plus` to
        `https://token-plan.ap-southeast-1.maas.aliyuncs.com/compatible-mode/v1`.
      - Cause: OpenAI-shaped clients legitimately send `"content": null` (or omit the member) on
        an assistant turn that only carries `tool_calls`, and on the replay of such a turn.
        OpenAI and llama.cpp accept it; Qwen Cloud rejects the whole request. The proxy passed
        that shape through verbatim on both the legacy `NormalizeRequestBody` path and the IR
        pipeline (which additionally *dropped* null members via `WhenWritingNull`), and
        `AnthropicFormatTranslator.AnthropicRequestToOpenAi` actively *created* the shape for a
        tool-use-only Anthropic assistant turn.
      - Fix: new `Translation/MessageContentRepair.cs` (needs-repair detection + repair over
        `JsonArray`/`JsonElement`, plus a `WriteRepaired` writer that only touches `content`).
        Wired into: `NormalizeRequestBody` (new `repairedMessageContent` flag participates in the
        nothing-to-rewrite fast path and the messages branch, per-message writer keeps every
        other member byte-faithful); the IR pipeline as a new `MessageContentStep` after
        `ComposeMessagesStep`; and `AnthropicRequestToOpenAi`, which now always emits `content`
        (empty string) on the assistant tool-use turn.
      - Bodies that already carry content are untouched: `NormalizeRequestBody` still returns
        the client's exact text, and the repair only ever supplies `""`.
      - Debug mode records "added an empty content field to messages that had none (strict
        upstream compatibility)" in the debug summary on both paths.
      - Tests: `Tests/OpenAi/MessageContentRepairTests.cs` (14 cases: helper contract, legacy
        path incl. byte-identical fast path and debug note, IR step, and legacy/IR parity on a
        body with both a null and an absent content). Renamed
        `AnthropicRequest_ToolUseWithoutText_ContentOmitted` to
        `..._ContentIsEmptyString`, which now pins the required shape.
      - Release build 0 errors; suite **1155 passed / 1 skipped**.

      - [x] 9.23 Web GUI lost the system log and the live streams; no MCP lifecycle control
            (user report), and a model added in the Web GUI never reached the Windows GUI or the API
            (user report).
            - **Logging/lifecycle (web):** new `DashboardEndpoints.Observability.cs` with
              `GET /api/syslog` (`level`, `search`, `hideHeartbeats`, `limit` clamped 1–2000 default
              500; `IOException`/`SqliteException` → 503), `GET /api/streams`, and
              `GET /api/streams/detail?id=`. All three are admin-only by omission from
              `DashboardAuth.IsReadOnlyRequestAllowed` (log text and stream bytes can carry other
              users' payloads). New `StreamView` DTO.
            - New **Sys Log** tab (`#tab-syslog`): level checkboxes, 300 ms-debounced search, a
              hide-heartbeats toggle, DB-health line, 1000-row cap, row click → message/exception/
              source modal. Live **streams** moved onto the Requests tab as a collapsible
              `#streams-panel` with live/history panes and a detail viewer showing the raw upstream
              text next to what was forwarded.
            - Refresh is now **manual by default** for both log views, with 5/10/30/60 s auto options
              persisted per view in `localStorage` (`REFRESH_STORAGE`,
              `readRefreshSeconds`/`writeRefreshSeconds`). The 500 ms poll loop only fetches a log
              view when its stored interval > 0; the Dashboard status card keeps polling at 3 s.
            - Requests detail loading was already lazy (`logDetail` shows "Loading full entry…" then
              `GET /api/logs/detail`); confirmed and left as-is.
            - **Proxy/MCP lifecycle:** `ProxyHostController` gained `LastStartError` and
              `RestartProxyAsync()`; `DashboardEndpoints` gained `/api/proxy/restart` and
              `/api/mcp/start|stop|restart` plus a shared `McpState` payload. The dashboard drives the
              MCP server directly through `ProxyHostController.McpServer` — the web GUI is a sibling
              of the MCP server, not routed through it.
            - `renderStatus` rebuilt: Proxy card has Start/Stop/**Restart** and surfaces
              `proxy.error`; MCP card has Start/Stop/Restart; Dashboard card shows the resolved
              database path and warns when `databaseDegraded`.
            - **Model-visibility bug — two independent causes, both fixed:**
              1. *Windows GUI clobbered dashboard edits.* `MainForm.TryCommitMappings` rebuilds
                 `AppSettings.ModelMappings` **from its own grid rows**, so the first mapping edit in
                 the Windows GUI silently dropped every mapping the dashboard had added; and
                 `Program.cs` copies `database.LoadModelMappings()` into settings only once at
                 startup. Fixed with a new `AppDatabase.ModelMappingsSaved` event raised **after** the
                 `SaveModelMappings` transaction commits (outside the `lock`, to avoid re-entrancy on
                 the non-reentrant `_lock`), plus `MainForm.OnActivated`,
                 `OnModelMappingsSaved` (guarded `BeginInvoke` with an `InvalidOperationException`
                 catch for the dispose race), `SyncMappingsGridFromSettings()`,
                 `GridMappingSignature()`/`MappingSignature()` for a cheap no-change early-out, and a
                 Settings-tab resync in `TabControl_SelectedIndexChanged`. Selection is preserved by
                 `ModelMapping.Id`.
              2. *Per-build-output databases.* `AppSettings.GetApplicationDatabasePath()` falls back
                 to `Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Data", "Database",
                 "kaeo_llm_proxy.db")`, so every build output owns its own file. Confirmed copies on
                 this box: Debug `bin` (0.23 MB), Tests Debug (0.20 MB), Headless Debug (0.13 MB),
                 Debug `win-x64` (**113.84 MB**), repo root (**1352 MB**). `/api/status` now returns
                 `databasePath` and `databaseDegraded` and the Dashboard card renders them, so two
                 instances on different files are visible instead of looking like data loss.
            - The `/api/tags` and `/v1/models` **401**s seen while investigating were expected:
              `proxySecurity.requireApiKey` is on, so the model list needs a Users-tab API key.
            - Tests (`Tests/Web/WebDashboardEndpointTests.cs`): `Proxy_Restart_KeepsIsRunning`,
              `Mcp_Stop_ReturnsStateShape_EvenWhenNothingIsRunning` (asserts `status == "Stopped"` and
              that `endpointUrl` is omitted once stopped), `Streams_ReturnEmptyCollections_WhenNothingIsInFlight`
              (+ `detail` 400 without `id`, 404 for an unknown id),
              `SysLog_ReturnsShape_AndRejectsUnknownDetail`,
              `ObservabilityEndpoints_AreForbiddenForReadOnlySessions` (read-only session → 403 on all
              three), and `Mappings_WebMutation_RaisesModelMappingsSaved_SoTheWindowsGridResyncs`.
              `Status_WhenSignedIn_ReturnsShape_AndLoginAuthMode` now also pins `databasePath` /
              `databaseDegraded`. Also fixed two pre-existing CS8600/CS8601 warnings in
              `MessageContentRepairTests.cs`.
                  - Release build 0 errors / 0 warnings; suite **1161 passed / 1 skipped**.

            - [x] 9.24 Requests view appeared to reset when returning to the tab; add a compact Date column.
                  - Cause of the visible reset: `activateTab()` invokes the Requests loader each time, and the
                    loader previously emptied the table and reloaded the newest 500 persisted rows. Re-entry
                    now keeps the rows visible and fetches only newer entries using the existing cursor. A
                    fresh database load still occurs on first visit or when changing source. A generation
                    guard prevents a response for a prior source from populating the current table.
                  - Fresh loads still use the active database and configured retention (default 72 hours),
                    but the dashboard table is bounded to the newest 500 rows. If history is missing after a
                    full page reload, check the Dashboard database path and retention setting; a separate
                    build-output database or prior Clear Logs action cannot be repaired by tab-state handling.
                  - Requests table now has Date before Time; date is local `M/DD` without a year. Model text
                    is constrained to 18 characters with ellipsis to make room.

            - [x] 9.25 Per-key MCP permissions, edited next to the model permissions (user request: "put
                  permissions around the MCP as well... Admin always gets everything, Read Only users need
                  to be granted models, mcps, etc.").
                  - MCP previously authenticated with one shared bearer credential and had no user identity,
                    so a UI-only checkbox would have protected nothing. Each API key now carries a persisted
                    `mcp_access` grant (`ProxyApiKey.McpAccess`, `proxy_api_keys.mcp_access`), surfaced as
                    `KeyWrite.McpAccess` / `KeyView.mcpAccess` and edited in the same dialog as the model
                    checkboxes in both the web Users tab and the WinForms key editor.
                  - `ProxyAccessService` now owns the decision: `IsModelAllowed` returns true for anonymous
                    (open proxy) and Admin principals and otherwise requires an explicit model grant;
                    `IsMcpAllowed` returns true for anonymous/Admin or a key with `McpAccess`. Admin is the
                    `admin` dashboard role (case-insensitive).
                  - **Intentional behavior change:** an empty allowed-model list used to mean "all models".
                    It now means "no models" for Read Only users, which is what the request asked for but
                    means existing Read Only keys must be re-granted after upgrading.
                  - `McpServerHost` accepts either the configured shared credential (full access, unchanged)
                    or a proxy API key as the bearer token. Unknown/absent tokens return 401, a valid key
                    without the grant returns 403 with `WWW-Authenticate: Bearer`. The OpenAPI spec and
                    Scalar explorer pages use the same gate.
                  - Windows MCP tab gained a hint label; the web MCP tab and Users tab hints explain the
                    grant model. README documents the grants and the upgrade note.
                  - Release build 0 errors / 0 warnings; suite **1170 passed / 1 skipped**, including new
                    `McpAccessAuthorizationTests` (real HTTP: 401 missing/unknown, 403 ungranted, pass for
                    granted and Admin keys) and rewritten model/MCP grant unit tests.

            - [x] 9.26 HTTPS certificate from a Credential, web-server lifecycle in both GUIs, CPU/RAM on
                  the dashboard, and web traffic logging (user request: "for HTTPS Certificate I would
                  prefer that it be loaded into Credentials and Selected as a Credential in Settings... Web
                  Server information added to the Dashboard... Stop and Restart from the Web GUI, and in the
                  Windows GUI Stop Start and Restart... CPU and RAM... logging web traffic and display Web
                  Traffic as part of the Traffic table").
                  - **Certificate**: `WebDashboardSettings.CertificateCredentialName` replaces the old
                    path/password pair. `WebDashboardHost.LoadCertificateFromCredential` resolves the
                    credential and accepts a PFX (base64 in `Certificate`, password in `Secret`) or a PEM
                    chain plus `PrivateKey`. The web Settings field is a `credentials`-type select that
                    stays disabled until `/api/credentials` resolves, so Save can never blank the stored
                    name. The WinForms Settings row is a DropDownList combo repopulated from
                    `RefreshCredentials`.
                  - **Lifecycle**: new `WebDashboardService` (in *Services*, so the tray app can use it via
                    `InternalsVisibleTo`) owns start/stop/restart with a `SemaphoreSlim` gate and a
                    `StatusChanged` event; each host entry point registers a `() => new WebDashboardHost(...)`
                    factory and a host started directly calls `Attach`/`Detach` itself. Stop/Restart are
                    deferred (`StopAfter`/`RestartAfter`, 300 ms `Task.Run`) because stopping inside the
                    handling request deadlocks. `/api/webdashboard/{start,stop,restart}` drive the web GUI;
                    `_grpDashWeb` drives the Windows Dashboard tab. Read Only sessions get 403.
                  - **Performance**: `/api/status` gained `dashboard` (path/degraded) and `performance`
                    (`cpuPercent`, `memoryMb`, `gen2Collections`, `lohMb`) blocks, rendered as a
                    *Performance* card next to the existing status card.
                  - **Web traffic**: `LogSource.Web` + a `web_requests` table, written by middleware placed
                    after `UseAuthentication()` and before the inline auth gate so 401/403 are captured.
                    `ShouldSkipWebTraffic` skips static assets, the login page, and GET polling of
                    `/api/status|stats|logs|syslog|streams|usage` — never when `StatusCode >= 400`.
                    `StatisticsService` pruning/SSE bookkeeping is scoped to `LogSource.Proxy`, so web rows
                    are untouched by proxy-specific maintenance. Surfaced as a **Web** row in `/api/stats`,
                    a *Web* option in the web Traffic source picker (Admin only), and a **Web** sub-tab on
                    the Windows app's Logs tab (`MainForm` now takes the controller's `WebStats`; the
                    sub-tab has its own filter, virtual-mode list, Clear Logs, and details lookup).
                  - **Credential editing** (needed to rotate a certificate without re-pasting it): the web
                    Credentials tab gained an Edit button, and `POST /api/credentials` now preserves the
                    stored `Secret`/`PrivateKey`/`Certificate` when the incoming field is null. Also fixed
                    `#btn-add-credential`, which was passing the click event as the dialog's argument.
                  - Release build 0 errors / 0 warnings (the `MSB3026` copy retries seen mid-work were a running
                    headless instance holding its own output DLL, not a code problem). Suite **1173
                    passed / 1 skipped**, including `WebTraffic_RecordsDashboardCalls_AndSkipsStatusPolling`,
                    `WebTraffic_RecordsRejectedRequests_EvenThoughTheyArePollingEndpoints`, and
                    `Https_WithCertificateFromCredential_ServesStatus`.

                                - [x] 9.27 Usage query speed + This Week default, bottom-aligned server-card buttons, and
                                      stream detail in a dialog (user request) — commit `e44cf32`.
                                      - Usage: the model filter moved into SQL (`COLLATE NOCASE`); a covering index
                                        `idx_requests_usage` is created after `ReconcileExistingTables` because it names
                                        `user_id`, which a pre-attribution database only gains during reconciliation; the
                                        redundant `ORDER BY day` is gone; bucket assignment uses a precomputed day-to-span
                                        map instead of a rows x spans scan. `EXPLAIN QUERY PLAN` confirms
                                        `SEARCH requests USING COVERING INDEX idx_requests_usage`.
                                      - Default period is This week (Monday-first; server default Monday -> today) and the
                                        picker lists This week / Last week first.
                                      - Dashboard status cards are flex columns with the Start/Stop/Restart row pushed to
                                        the bottom, so the three server cards line up.
                                      - Live streams cap at 15 rows with scroll; detail moved into a wide dialog with a
                                        Close button, and `openModal`/`closeModal` gained an `onClose` hook so the row
                                        highlight clears on every dismissal path.
                                      - **Platform status: Windows only so far.** Release build 0 warnings / 0 errors;
                                        suite **1288 passed / 1 skipped**. The xunit suite still cannot run on macOS (the
                                        test project targets `net10.0-windows10.0.22000.0` + WinForms), so the macOS check
                                        is the Phase 7 runtime smoke test. `artifacts/osx-arm64` and
                                        `artifacts/kaeo-osx-arm64.tar.gz` were re-published from `e44cf32` (publish clean,
                                        updated `wwwroot` assets present, no stray `publish/` subtree), but the tarball was
                                        **not** copied to or run on the Mac in this session: the host
                                        (`test@172.20.0.14`, key `SHA256:58ouNauPzsiDrGjQleGaq9bv2LLaGq/Rsj78gI06npE`)
                                        only accepts password auth and no password was available. Pending: run the smoke
                                        script there.

                                ---

                    ## Estimates (agent execution time)

| Phase | Estimate |
|---|---|
| 1 | ~1–1.5 h |
| 2 | ~1–1.5 h |
| 3 | ~1.5–2 h |
| 4 | ~2–3 h |
| 5 | ~0.5–1 h |
| 6 | ~1.5–2 h |
| 7 | ~1–2 h (after machines are available) |
| 8 | ~0.5 h |

## Decisions (user answers, 2026-11-24)

1. **Dashboard port** — configurable (default `ListenPort + 1` = 11435). **HTTPS is a given:**
   HTTP by default (TLS terminated at the user's load balancer), optional HTTPS via a supplied
   certificate (PFX path + password credential). Both modes supported on every OS.
2. **Auth** — ~~separate `DashboardApiKey` setting~~ **Superseded (9.12):** dashboard is
   login-only (username/password cookie sessions); proxy API keys grant model access only.
3. **Module contract** — object-typed `IModuleUi` + multi-targeted modules approved.
4. **SSH machines** — provided later; **Windows version must be up and running first**
   (Phases 1–5 complete and verified) before remote verification starts.
5. **CI** — GitHub Actions skipped; user plans TeamCity later.
6. **Signing** — `AllowUnsigned` stays the default and remains a permanent option (dev speed,
   user-built modules). Trust-list model so users can add their own publisher keys;
   `Warn`/`RequireSigned` available when wanted.