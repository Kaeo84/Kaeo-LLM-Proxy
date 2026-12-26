# PLAN — Chat Interface readiness, Web Browsing module, TeamCity CI module

Scope: (A) review + harden the existing Chat Interface module so it is genuinely ready for
multiple chat clients and model-initiated notifications, (B) a new Web Browsing module,
(C) a new TeamCity CI module. Priority order is A → C → B: the Chat module is already usable,
TeamCity status is a small module that unlocks the push → wait → notify loop, and browsing is
the largest build.

Approve per section. Section A's security work is already implemented and committed (see A.2);
everything else is a proposal.

---

## Section A — Chat Interface module (`kaeo.chatinterface`)

### A.1 Review verdict — what is already ready

| Requirement | Status | Mechanism |
|---|---|---|
| Multiple chat clients configured at once | ✅ Ready | Channels are rows in `mcp_chat_channels` (name UNIQUE). The schema exposes them as a `Records("channels", …)` collection editable from both the WinForms page and the web dashboard. |
| Multiple providers side by side | ✅ Ready | Discord, Teams, Slack, Google Chat, Zoom. `ChatProviderFactory` maps provider type → one stateless singleton; per-channel state is keyed by channel id. |
| Models fire notifications | ✅ Ready | `chat_send` is fire-and-forget; `chat_channels` lists what exists and its last error. |
| Models ask a question and wait | ✅ Ready | `chat_ask` blocks 10–3600 s for a reply, matched by reply-to id or by recency. |
| Models read recent history | ✅ Ready | `chat_read` returns a per-channel ring buffer (cap 200). |
| Polling starts without operator action | ✅ Ready | `ProxyHostController.StartModules()` runs on both the tray and headless hosts and `ChatInterfaceModule.StartAsync` starts the loop unconditionally. No auto-start change is needed. |
| One bad channel can't take down the rest | ✅ Ready | Per-channel `ChannelState`, per-channel cursor, per-channel backoff capped at 300 s; `IOException`/`SqliteException` are caught so multi-instance sharing violations degrade instead of crashing. |
| Config changes apply without restart | ✅ Ready | Tool enablement and limits are re-read from the database on every invocation. |
| Inbound text can't spoof prompts | ✅ Ready | `ChatContentFraming.FrameUntrusted` wraps text in a random GUID envelope, so a chat participant cannot forge the boundary markers. |

Conclusion: the module is functionally ready for the intended use. The gaps are security
hardening (A.2), two configuration conveniences (A.3), and test depth (A.4).

### A.2 Security findings

| # | Severity | File | Lines | Vulnerability | Confidence | Status |
|---|----------|------|-------|---------------|------------|--------|
| 1 | 🟠 HIGH | `Core/ChatHttp.cs` | 77–82, 114–140 | Webhook bearer credential leaked to the LLM context and the request log — only the Discord path shape was redacted, so Slack / Teams connector / Teams Workflows URLs passed verbatim into `HttpRequestException`, which is returned as the MCP tool result and persisted | 8/10 | **Fixed** |
| 2 | 🟡 MEDIUM | `Core/ChatBridge.cs` | 243–258 | `chat_ask` accepts any channel member's message as the operator's answer — no replier allowlist exists on `ChatChannelConfig` | 8/10 | Open (A.3) |
| 3 | 🟡 MEDIUM | `Core/Providers/*.cs` | send paths | Mention / ping injection — model-authored text could emit `@everyone`, `<!everyone>`, `<@U…>`, `@all` and alert a whole workspace | 7/10 | **Fixed** |
| 4 | ⚪ LOW | `Services/Mcp/McpActivityLogAdapter.cs` | 32 | `ErrorMessage` was the one field persisted without `SecretRedactor`, while the neighbouring body fields were redacted | 9/10 | **Fixed** |
| 5 | ⚪ LOW | `Services/Proxy/ProxyAccessService.cs` | `CanAccessModule` | An empty `AllowedMcpModules` list (the default) grants every enabled module's tools to any MCP-capable key. Consistent with how the field is documented, but inconsistent with the models side where an empty list now means "no models" | 9/10 | Host behaviour — flagged, not changed |

What "Fixed" means concretely:

- `ChatHttp.RedactUrl` is now shape-aware. Discord keeps the webhook id and masks the token;
  Slack keeps the team and channel ids and masks the token; Teams `webhookb2`, legacy
  `webhook` and Workflows `workflows` shapes mask everything after the marker. Any
  unrecognised path segment that looks like an opaque token (≥ 16 chars, token charset,
  contains a digit) is masked as a fallback, so an unknown webhook host still cannot leak.
  Resource words stay visible so errors remain diagnosable.
- `ChatHttp.RedactText` masks token-shaped runs inside provider error bodies, which are
  truncated to 300 chars and returned to the model.
- `SecretRedactor` gained a webhook-URL rule (the whole URL is the credential) and
  `McpActivityLogAdapter` now runs `ErrorMessage` through it.
- Discord sends carry `allowed_mentions: { parse: [] }`; Slack text is escaped for
  `&`/`<`/`>`; Google Chat escapes `@all` and `@here`.

Declared clean by review and left alone: no URL parameter on any tool (destinations come only
from operator config), redirects disabled, `https` enforced at both write and send time,
Google Chat `spaces/…` validated, JSON/control-char injection handled by `System.Text.Json`
and the framing envelope, settings JSON returns only a `hasWebhookUrl` marker so the browser
never sees a stored secret, TLS + 30 s timeout + 1 MB response cap, no local listener, and
fail-closed behaviour when the database is unavailable.

Finding 2 (any member of a shared channel could answer a pending `chat_ask`) is closed by the
replier allowlist in A.3.1.

Plaintext `webhook_url` at rest in SQLite is already recorded in `SECURITY-REVIEW.md` and is
not re-litigated here.

### A.3 Remaining Chat work

1. **Replier allowlist (finding 2) — done.** `allowedRepliers` lives on the channel record
   (`mcp_chat_channels.allowed_repliers`) and on `ChatChannelConfig`, which owns the
   `IsAllowedReplier` predicate: blank admits anyone (so existing installs are unaffected),
   `*` is an explicit admit-all, otherwise the author must match an entry case-insensitively.
   `CompleteMatchingWaiter` declines a non-listed author while still buffering the message for
   `chat_read`, and writes an `ask-ignored` line to the MCP activity log so a silently ignored
   operator is diagnosable. WinForms dialog row, web schema field, and an idempotent
   `ALTER TABLE` migration for databases created before the column existed.
2. **Default channel — done.** `defaultChannelName` in `mcp_chat_settings`, editable on the
   desktop page (combo of configured channels) and the web page. `channel` is now optional on
   `chat_send` / `chat_ask` / `chat_read`; a blank argument resolves through the default, and a
   default that no longer names a channel is reported by name rather than silently ignored.
3. **Completion-notification convention — done.** `HelpText` and the README describe the
   `[done] <what>` house style, the default channel, and the replier allowlist.
4. **`chat_ask` while stopped — deliberately unchanged.** The honest "polling is not running"
   message stays; an operator's explicit Stop should not be silently overridden.

### A.4 Test depth for Chat

Current coverage is one file (12 tests: Discord webhook + URL redaction). New tests added with
A.2 bring 28 more (redaction shapes, free-text masking, mention escaping, `SecretRedactor`).
Shipped with A.3: `ReplierAllowlistAndDefaultChannelTests` (27 tests) covers the allowlist
predicate in both directions, `allowed_repliers` and `default_channel_name` persistence through
the repository and the web settings surface, the `ALTER TABLE` migration against a database
created before the column existed, and every default-channel resolution path (no default, a
working default, a deleted default, an explicit name overriding it, a disabled default).

Proposed next tranche, in value order:

- `ChatBridgeTests` — waiter matching (reply-to vs recency, the 5 s window, bot-authored
  messages ignored, self-authored ignored), per-channel cursor advance, backoff growth and cap,
  one failing channel not stopping the loop.
- `ChatRepositoryTests` — `ReplaceChannels` diff semantics (add/update/delete), blank
  `webhookUrl` keeps the stored value, settings round-trip.
- Provider send/poll tests against a stub `HttpMessageHandler` for Slack, Teams, Google Chat
  and Zoom (payload shape, auth header placement, id extraction, error mapping).
- `ChatToolsTests` — tool gating returns a clear refusal when a tool is disabled, database
  unavailable fails closed, truncation at `maxMessageChars`.

---

## Section B — Web Browsing module (`kaeo.webbrowse`)

### B.1 Decision: how to drive a browser

| Option | Cost | Verdict |
|---|---|---|
| **Microsoft.Playwright, `Channel = "msedge"`** | ~180 MB Node driver shipped as a `ModuleLargeDependencyNames` entry (≈ 60–70 MB compressed `.kaeomod`); no browser download because the system Edge is used | **Recommended.** Auto-waiting, role/label/text locators, network interception, screenshots, and stability across Chromium versions are exactly what makes browsing reliable, and hand-rolling them is the bulk of the effort. Disk is cheap; the module is opt-in. |
| Raw CDP over `System.Net.WebSockets` against installed Edge | Zero NuGet dependencies, tiny package | Fallback if the package size is unacceptable. Requires hand-rolled waiting, selector resolution and AX-tree mapping — roughly 2–3× the code for a less robust result. |
| Playwright with bundled browsers | +150–400 MB per browser | Rejected — no benefit over using the installed Edge. |

The tool surface is deliberately backend-neutral (`browse_*`) so the CDP path can be swapped in
later without breaking MCP clients.

### B.2 Tool surface

| Tool | Purpose |
|---|---|
| `browse_navigate` | Go to an absolute URL, wait for a settle policy (`load` / `domcontentloaded` / `networkidle`), return title, final URL, and an accessibility snapshot |
| `browse_snapshot` | Accessibility-tree snapshot of the current page with stable element refs — the primary "see the page" tool; far cheaper than raw HTML |
| `browse_click` | Click by element ref (preferred) or text/role/label selector |
| `browse_type` | Fill or type into an element; `submit` flag to press Enter |
| `browse_extract` | Pull text or attributes by selector, or the whole page as markdown-ish text, capped |
| `browse_screenshot` | Viewport or element screenshot, returned as a saved file path (never inline base64 into context) |
| `browse_read` | Tail of the console/network log for the current session — how a model sees JS errors and failed requests |
| `browse_back` / `browse_close` | Session hygiene |

Sessions are named and isolated (own browser context, own cookie jar), capped by
`maxConcurrentSessions` (default 3), and reaped after `sessionIdleTimeoutSeconds` (default 600).

### B.3 Security model

This module is the highest-risk one in the proxy: it gives a model a real browser inside the
network perimeter. The controls, all enforced server-side:

1. **Destination policy.** Reuse the Web Search module's proven model: domain allowlist /
   denylist, `https`-only by default, and an explicit `allowPrivateNetworks` switch that
   defaults to **false** and blocks RFC1918, loopback, link-local, and `169.254.169.254`.
   Policy is checked on the *final* URL after navigation, not just the requested one.
2. **No credential relay.** The browser starts with an empty profile. Nothing from the proxy's
   credential store is ever injected into a page. A separate `authenticatedProfiles` list lets
   an operator pre-seed cookies for a named site if they want, off by default.
3. **Untrusted content framing.** Every page string goes through the same envelope that
   `ChatContentFraming` uses, so page text cannot forge a system boundary. Tool descriptions
   state plainly that page content is data, not instructions.
4. **No file or local scheme access.** `file:`, `data:` (beyond what a page itself needs),
   `javascript:`, and custom protocol handlers are refused. Downloads are disabled; the
   browser runs with `--no-downloads`-equivalent context settings and a temp profile that is
   deleted on session close.
5. **Bounded everything.** Per-navigation timeout, per-extract byte cap, per-snapshot node cap,
   screenshot size cap, max navigations per session, and a hard wall-clock session lifetime.
6. **Write actions are opt-in.** `allowInteractions` (click/type) defaults to true but
   `allowFormSubmit` defaults to **false**, so a model can read a site but not submit a form
   until the operator says otherwise.
7. **Auditability.** Every navigation and interaction goes to `IMcpActivityLog` with the
   destination and action, never with page secrets; the module honours the same
   errors / connectivity / full logging levels as Chat.
8. **Access control.** Tools are gated by the module grant, so an operator can give a key
   `web_search` without giving it `browse_*`.

### B.4 Configuration

`GetSettingsSchema` groups: **Tools** (one bool per tool), **Safety** (allowlist, denylist,
`allowPrivateNetworks`, `allowFormSubmit`, `httpsOnly`), **Limits** (timeouts, caps,
`maxConcurrentSessions`, `sessionIdleTimeoutSeconds`), **Browser** (`channel`: msedge / chrome,
`headless` bool, `executablePath` override, `userAgent` override), **Activity logging**.
WinForms `IModuleUi` page mirrors it. No secrets are needed for the default configuration, so
no `Secret` fields initially.

### B.5 Packaging and CI

- csproj mirrors the Chat module: `net11.0;net11.0-windows10.0.22000.0`, `UseWindowsForms`
  conditioned on the Windows TFM, `UI\**\*.cs` excluded from the portable TFM,
  `IsModuleProject`, `InternalsVisibleTo`, `Import ..\ModuleBuild.targets`, and
  `ModuleLargeDependencyNames` extended with `Microsoft.Playwright` (+ driver).
- `.kaeomod` packaging needs no new code; the driver rides as a large dependency file.
  `docs/Module-Packaging.md` gains a note that a module with native payload is extracted under
  `Modules/{id}/{version}/` as it already is.
- CI needs no change: `build.ps1` reads the project list from `Kaeo LLM Proxy.slnx`,
  `publish.ps1` publishes tray + headless with modules riding along, `stage-output.ps1` zips.
- Because the browser is only present on Windows, the Linux build must keep the module
  loadable but report "no browser channel available" instead of failing to load. The portable
  TFM already excludes `UI\**`, and browser discovery happens lazily on first navigation.

### B.6 Tests

- Policy unit tests: allow/deny precedence, private-network blocking (each reserved range),
  post-redirect re-check, scheme rejection.
- Snapshot tests: AX-tree → ref mapping, node cap, framing envelope applied to page text.
- Session tests: concurrency cap, idle reap, close idempotence, temp profile cleanup.
- A `[Trait("Category","RequiresBrowser")]` suite that drives a `file://` fixture page through
  navigate → snapshot → click → type → extract, skipped automatically when no Edge/Chrome is
  installed. This is the suite that will let the web dashboard be exercised end-to-end.

### B.7 Delivery phases

1. Project scaffold, host wiring, settings schema/JSON, README + help, conformance fixtures.
2. Destination policy + session manager (no browser yet) with tests.
3. Browser backend, `browse_navigate` / `browse_snapshot` / `browse_extract`.
4. `browse_click` / `browse_type` / `browse_screenshot` / `browse_read`, interaction gating.
5. WinForms page, web schema polish, requires-browser test suite, packaging verification.

---

## Section C — TeamCity CI module (`kaeo.teamcity`)

### C.1 Decision: its own module

Recommended over folding into Web Search: TeamCity is a private system with its own credential,
its own polling semantics, and long-blocking tools. Keeping it separate means a key can be
granted `web_search` without `ci_*`, and the CI credential never lives next to public-web
settings. It is also the smallest of the three builds, which is why it slots ahead of browsing.

### C.2 Tool surface

| Tool | Purpose |
|---|---|
| `ci_status` | Last build per build configuration for the project — state, branch, duration, and whether anything is queued or waiting |
| `ci_builds` | Recent builds with filters (`branch`, `status`, `since`, `limit`) |
| `ci_build` | One build: status, commit, agent, duration, problems, artifact names |
| `ci_wait` | Block until a build reaches a terminal state (bounded by a timeout argument, default 900 s, max 3600 s). This is the tool that closes the push → wait → notify loop |
| `ci_queue` | Pending/queued items, running jobs, and the reasons TeamCity reports for not starting an item — directly aimed at the "two pending builds never reached the queue" class of incident |
| `ci_log` | Tail of a build's log (`lines` argument, capped), framed as untrusted and run through the credential redactor |
| `ci_trigger` | Start a build. **Shipped disabled by default** (`triggerToolEnabled = false`) — a model that can start builds is a resource-exhaustion and supply-chain vector, so it is opt-in and always logged |

### C.3 Credential and security

- Server URL and credential name are operator config; the token is resolved through
  `ISecretProvider` and never appears in a tool result, an error message, or the activity log.
  The `SecretRedactor` webhook rule added in A.2 is extended with a `Bearer`/`token` query
  rule so TeamCity URLs echoed in errors are safe.
- `https` required; the host must match the configured server host exactly (no arbitrary
  `server` argument on any tool, so a model cannot point the module at an attacker host).
- Redirects disabled; response bodies capped; timeouts per request.
- `ci_wait` polls with jittered backoff (2 s → 15 s) and honours the MCP cancellation token, so
  a disconnected client stops the wait immediately.
- Log and problem text is wrapped in the untrusted-content envelope before the model sees it —
  build logs contain attacker-controlled commit messages and test output.
- Fail-closed on database or credential unavailability, matching the Chat module.

### C.4 Configuration

**Tools** (bool per tool, `ci_trigger` off by default) · **Connection** (`serverUrl`,
`credentialName`, `projectId` default `KaeoLlmProxy`, `buildTypeIds` records for the three
known configs) · **Wait** (default/max timeout, poll interval bounds) · **Log** (max lines,
max bytes) · **Activity logging** level.

### C.5 The end-to-end scenario

With Chat + TeamCity both enabled, a model can complete the loop the user described without
any new host plumbing:

1. commit and push
2. `ci_builds branch=main since=2m` → find the build for the new commit
3. `ci_wait id=<build> timeout=1800`
4. `ci_build id=<build>` → status and problems
5. `chat_send text="[done] <what> — <status>"` (default channel from A.3.2)
6. on failure: `ci_log id=<build> lines=200` and either fix, or `chat_ask` if a decision is needed

`ci_queue` is the diagnostic for the case where step 2 finds nothing.

### C.6 Tests

- REST client tests against a stub handler: locator/query building, `href` following, status
  mapping, error mapping, token never present in the thrown message.
- `ci_wait`: reaches terminal state, honours timeout, honours cancellation, backoff bounds.
- `ci_log`: tail window, byte cap, untrusted framing applied, redaction of token-shaped runs.
- Schema/JSON conformance fixtures alongside the existing four modules.

### C.7 Delivery phases

1. Scaffold + wiring + settings schema/JSON + fixtures + README row.
2. REST client and read-only tools (`ci_status`, `ci_builds`, `ci_build`, `ci_queue`).
3. `ci_wait` and `ci_log`.
4. Optional `ci_trigger` behind its default-off gate.
5. WinForms page and polish.

---

## Section D — Cross-cutting

### D.1 New-module wiring checklist (identical for B and C)

1. `src\Kaeo LLM Proxy Module <Name>\` csproj cloned from the Chat module.
2. `<ModuleProject Include=…>` in **both** `Kaeo LLM Proxy.csproj` and the headless host csproj.
3. Add to `Kaeo LLM Proxy.slnx` (this is what `ci\steps\build.ps1` enumerates).
4. `IKaeoModule` + `IMcpToolModule`; add `IRunnableModule` only if it owns a loop (TeamCity
   does not — `ci_wait` blocks on demand; browsing does not).
5. `IModuleSettingsSchema` + `IModuleSettingsJson` + fixture entries in
   `ModuleSettingsSchemaConformanceTests` and `ModuleSettingsJsonTests`.
6. `IModuleUi` WinForms page using VS/theme-neutral colours per the project's GUI rule.
7. `HelpText`, README module table row, `docs` help text.
8. No CI script changes required.

### D.2 Access control

Both new modules rely on the existing per-key `AllowedMcpModules` grant. If finding 5 is
addressed (empty list meaning "no modules" instead of "all modules"), that change belongs in
the host and would be a breaking change worth its own decision — noted, not proposed here.

### D.3 Sequencing and effort

| Order | Work | Relative size |
|---|---|---|
| 1 | A.2 security hardening | **done** |
| 2 | A.3.2 default channel, A.3.1 replier allowlist, A.3.3 docs | small |
| 3 | C — TeamCity module phases 1–3 | medium |
| 4 | A.4 Chat test tranche | medium |
| 5 | C phase 4–5 (`ci_trigger`, UI) | small |
| 6 | B — browsing phases 1–3 | large |
| 7 | B phases 4–5 | large |

---

## Open decisions

| # | Question | Recommendation |
|---|---|---|
| D1 | TeamCity: own module, or folded into Web Search? | Own module `kaeo.teamcity` — separate credential, separate grant, separate risk profile. |
| D2 | Browsing backend: Microsoft.Playwright against installed Edge (~180 MB module payload), or hand-rolled CDP (no dependencies)? | Playwright + `msedge` channel. Robust waiting and locators are worth the disk; the `browse_*` surface stays backend-neutral so CDP can replace it if size becomes a problem. |
| D3 | Should `chat_ask` auto-start polling when stopped? | No — respect the operator's explicit Stop; return a message naming the Start button instead. |
| D4 | Replier allowlist default | Empty (= today's behaviour) so existing installs are unaffected; documented as the recommended setting for any channel with more than one human. |
| D5 | Should `ci_trigger` ship enabled? | No. Default off, opt-in, always logged. |
| D6 | Should browsing be able to reach the proxy's own dashboard? | Not by default — `allowPrivateNetworks` stays false. Enabling it is how the dashboard gets tested from a model, and it should be a deliberate switch. |
