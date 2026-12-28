# Open Plan Items — 20261227 cleanup

Result of the full plan scan: every plan file in the repository was checked against its own
checkboxes/status lines and, where those were stale, against the actual code. Complete plans now
live in [Archive](Archive/) (61 files). This file lists everything that is **not** complete.

## Layout after cleanup

- `docs/Plans/` — active plans only (the 7 files listed below).
- `docs/Plans/Archive/` — 61 completed plans: all dated plans through 20260915, the loose
  `PLAN-*.md` files from the repo root and `docs/`, `VS-Extension-CodeReviewPlan.md`, and the
  three session plans that previously lived only in the gitignored `session-state/files/`
  (`plan-builtin-tool-gaps.md`, `plan-harness-features.md`, `plan-crossplatform-web.md` — now
  tracked in git so they can't be lost).
- Deleted: `docs/Plans/20260117-fix-libgit2sharp-embedding.md` (0-byte stub, no content).
- Corrected stale status lines: `PLAN-usage-chunk-fix.md` and `PLAN-usage-tab-improvements.md`
  said "not yet implemented" but were shipped (commit `191b34b` and the dashboard sort/filter
  work); the stale user-action checkbox in `20260826-sqlitevec-native-search.md` was closed with
  a verification note (native sqlite-vec search confirmed working, including macOS arm64).
- `SECURITY-REVIEW.md` plan-path references updated for the two moves it pointed at.

## Incomplete plans (active, in this folder)

### 1. `20261227-per-model-running-hours.md` — not started
Per-model time-window scheduling (`RunningHoursEnabled/Start/End/TimeZoneId` on `ModelMapping`):
refuse chat requests outside a model's configured running hours (motivated by Qwen Cloud
off-peak pricing). Design only — nothing implemented; 16 open steps. Override is planned as
in-process runtime state only; refusals should surface on the dashboard alert bar, not just the
log. Heartbeats and discovery are unaffected by design.

### 2. `PLAN-endpoint-security.md` — two deliberate deferrals awaiting a user decision
- **W2** — `GET /api/mappings/discovery` still advertises capability `None`. Scan metadata only,
  no model data; deferred because exposing it is a product decision.
- **P3** — `/scalar` and the OpenAPI spec are served in the clear when enabled.
  `EnableApiExplorer` now defaults `false`, so this is off unless an operator turns it on.
Both are tracked as "Still present" in `SECURITY-REVIEW.md`.

### 3. `PLAN-chat-playwright-teamcity.md` — one proposed tranche never built
Everything delivered (Chat security hardening A.2, configuration conveniences A.3, the Web
Browsing module, and the TeamCity module beyond its planned phases) except **A.4**, the
proposed chat test tranche: `ChatBridgeTests` (waiter matching, cursor advance, backoff,
one-failing-channel isolation), `ChatRepositoryTests` (`ReplaceChannels` diff semantics, blank
webhook round-trip), provider send/poll tests against a stub `HttpMessageHandler` (Slack, Teams,
Google Chat, Zoom), and `ChatToolsTests` (tool gating, fail-closed, truncation). Only
`ChatSendModeTests.cs` and `ChatTestSendTests.cs` exist today.

### 4. `20260905-implement-extension.md` — superseded; two leftovers
The extension has long outgrown this plan (tool calling, harness features, and the code-review
plan all landed later). Of its original "Remaining work" list: pkgdef generation, settings-window
theming, stdio MCP transport, and the Interactive permission dialog were all delivered by later
plans. Still open:
- **Command-bar buttons** — register Agent/Ask/Plan in `Commands.vsct` and wire them to the tool
  window. `Commands.vsct` still carries only the "Kaeo Assistant" open-window button.
- **OpenAI upstream support** — explicitly deferred by design ("not now"); the extension is
  Ollama-protocol only. Non-trivial: `UpstreamClients.cs` already stubs `UpstreamKind.OpenAi`
  and `ToolWindowViewModel` refuses non-Ollama chat clients with a clear message.

### 5. `20260908-vs-settings-window-theming.md` — code done, user verification pending
All code steps complete (themed `DialogWindow`, themed styles, owner-HWND modality, error
popups, `System.Text.Json` VSIX payload fix, themed tab content). Two open steps are **user**
runtime checks in the experimental VS instance: step 5 (first F5 pass: dark/light theme + live
theme switch on the settings window) and step 10 (rebuild/reinstall pass: dark content area, no
load error popup).

### 6. `20260914-extension-interaction-features.md` — code done, one manual test open
Steps 1–5 complete (transcript formatter labels, build + tests green). Open step 6 is a manual
pass: Interactive-mode approval card including "Always", stopping mid-stream, and confirming a
redirect mid-tool-loop lands in the next iteration.

### 7. `20260914-proxy-gui-feature-sync.md` — two deferred GUI items never picked up
Steps 1, 2, and 6 shipped (sanitizer/system-merge notes in the log detail view, shared
thinking-source naming table, extension-traffic tagging). Step 3 (UpstreamKind selector) is
effectively covered by the existing Upstream Type combo in `ModelMappingDialog`. Still open —
both were deferred to Phase-B steps that have since landed, but the GUI work itself was never
done:
- **Dashboard "thinking delivered vs stripped" per-model stat** (deferred to B3; B3 shipped the
  IR rewriter but no such dashboard stat exists).
- **Compliance tab** (deferred to B6; B6 shipped the spec-driven conformance harness, but the
  Web GUI has no results surface for it — no "compliance" anything in `wwwroot`).

## Deferred by design (not open work — recorded so they aren't lost)

- **Sandbox execution** (Podman/Docker) for harness tool runs — later phase, user decision
  (`plan-harness-features.md`).
- **Multi-model routing** — evaluating decision models (`plan-harness-features.md`).
- **Perf-report questions Q1–Q3** — awaiting user answers (`plan-harness-features.md`).
- **CDP fallback for Web Browsing** — the `browse_*` surface stays backend-neutral so a
  hand-rolled CDP driver can replace Playwright if the ~180 MB module payload ever matters
  (`PLAN-chat-playwright-teamcity.md` D2).
- **Empty `AllowedMcpModules` meaning "no modules"** — a breaking host change noted, not
  proposed, in `PLAN-chat-playwright-teamcity.md` D.2.
- **`ci_trigger` ships disabled by default** — decided and implemented that way (D5, done).