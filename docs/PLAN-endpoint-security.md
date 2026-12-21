# Plan: Lock Down Endpoint Security (Web Dashboard + Proxy + MCP)

> **Status: P1 IMPLEMENTED (see §4a). W1/W2/P3 still for review — no code changes made for those.**
> This document inventories every endpoint across the three network surfaces, states each one's
> current authentication, flags what is over-broad, and proposes fixes.

## 4a. Decisions & status (2026-12-21)

- **P1 — DONE.** `ProxySecurity.RequireApiKey` now defaults to **`true`** (secure by default; a fresh
  install or a settings file predating the section requires a key). Both GUIs now require an explicit
  acknowledgement before the requirement can be turned **off**:
  - **Windows** (`ProxyUsersControl.RequireApiKey_CheckedChanged`): a `MessageBox` Yes/No warning; a
    refusal snaps the box back to checked.
  - **Web** (`app.js` settings bool renderer): a `confirmOff` `window.confirm`; declining re-checks
    the box.
  - Tests updated: `ProxyAccessGateTests` fixture pinned to open mode; the two controller-driven
    proxy tests (instruction injection, mapping propagation) opt out of the gate; the default-assertion
    test renamed to `Settings_ProxySecurity_DefaultsOn_AndTogglesViaPut`.
- **W1 — DONE.** `GET /api/mappings` is now scoped to the caller's accessible models. The full
  catalog is returned only to roles meant to see or manage it — **Admin, Models Read Only
  (`ViewModels`), Model Admin (`ManageModels`), User Admin (`ManageUsers`, whose user editor needs
  every name to grant access), and the registration service accounts (`ViewRegistration`/
  `ManageRegistration`)**. Every other signed-in role (Read Only, Requests Read-Only, Dashboard
  Read Only/Read-Write, Test Console, Own Models Read Only) now sees only the models in their
  `AllowedModels` grant — empty when they have none. The Windows GUI reads mappings in-process and
  is unaffected. (Note: the capability was already named `ViewModels`/`ViewOwnModels`; no rename
  needed — "ViewModels" here is a capability bit, unrelated to the MVC pattern this app does not use.)
- **W2 — DEFERRED.** `GET /api/mappings/discovery` still requires only `None`; it exposes scan
  metadata (interval, last-scan time/result), not model data. Low risk; left as-is pending your call.
- **P3 — DEFERRED.** API explorer/spec gating left as-is pending your call.

---

## 1. How security works today (the architecture)

The app exposes **three independent listeners**, each with its **own, decoupled** auth model. They
share the same process and database, but a credential for one surface does **not** grant access to
another. This is the "wise design" you noted — the proxy really is logically separate from the GUI.

| Surface | Listener | Auth model | Credential |
|---|---|---|---|
| **Web Dashboard** | ASP.NET app on its own port (`WebDashboard.Url`) | Session cookie → role bundle → capability bitmap | Browser login session |
| **Proxy (LLM API)** | Raw `HttpListener` on `ListenPort` | Single global `RequireApiKey` switch + per-key model grants | `Authorization: Bearer kaeo-…` or `x-api-key` |
| **MCP server** | Raw `HttpListener` (MCP port) | Always requires a key with MCP access (no global toggle) | `Authorization: Bearer kaeo-…` |

### Web Dashboard auth
- Middleware (`WebDashboardHost.cs`) gates every `/api/*` request through
  `DashboardAuth.RequiredCapability(request)` → a role→capability map. Unknown route ⇒ **Admin
  (fail-closed)**.
- Static assets (index.html, app.js, …) require a signed-in session unless `WebDashboard.RequireLogin`
  is off.
- A **proxy API key** presented to the dashboard is confined to the registration/mapping surface only
  (`IsRegistrationApiRequest` = path under `/api/mappings`) and is further clipped to the half of
  capabilities its holder's roles carry. A leaked key can never reach users, settings, logs, or streams.

### Proxy auth
- One switch, `ProxySecurity.RequireApiKey` (**defaults to `false`** — see §3, finding P1).
- When **on**: every model-surface request must present a valid API key (401 otherwise). Each key maps
  to a user whose `AllowedModels` grant is enforced per request (`EnsureClientModelAccess` → 403) on
  **all** model routes (chat, generate, embeddings, passthrough, discovery, compaction). Admin keys
  bypass the grant.
- When **off**: the proxy is fully open; a request that happens to present a known key still gets that
  key's model restrictions.

### MCP auth
- `McpServerHost.IsAuthorized` **always** requires a Bearer token when a key store exists, validates it
  against the same API keys, and additionally requires the user's `McpAccess` flag (403 otherwise).
- It does **not** consult `RequireApiKey` — so MCP stays locked even when the proxy is open. (More
  restrictive than the proxy; noted, not a bug.)

---

## 2. Endpoint inventory & current auth (review list)

Legend — Auth: **Public** = no credential; **Session** = signed-in dashboard session; **Cap** = a
dashboard capability (name shown); **Key** = valid proxy API key; **Key+Mcp** = key with MCP access.

### 2a. Web Dashboard (`/api/*`) — capability map

| Endpoint | Method | Current auth | Notes |
|---|---|---|---|
| `/api/mappings` | GET (non-spec) | Cap: None (content now scoped) | Any signed-in user may call it, but the list is now filtered to their accessible models — see §4a W1. |
| `/api/mappings/discovery` | GET | **Cap: None** ⚠️ | Any signed-in user. **Finding W2** (minor). |
| `/api/mappings` | POST | ManageRegistration | |
| `/api/mappings/{id}` | PUT/PATCH/DELETE | ManageRegistration | |
| `/api/mappings/discover` | POST | ManageRegistration | |
| `/api/mappings/fetch-models` | POST | ManageRegistration | |
| `/api/mappings/model-info` | POST | ManageRegistration | |
| `/api/mappings/detect-capabilities` | POST | ManageRegistration | |
| `{RegistrationApiSpec.Path}` | GET | **Public** (opt-in) | Docs spec; only served when `EnableRegistrationApiSpec`. Intentional. |
| `/api/auth/login` `/api/auth/logout` `/api/auth/me` `/api/auth/roles` `/api/auth/change-password` | — | **Public / None** | Login bootstrap. Intentional. |
| `/api/proxy/start` `/api/proxy/stop` `/api/proxy/restart` | POST | DashboardControl | Dashboard control, not the proxy itself. |
| `/api/webdashboard/start` `/stop` `/restart` | POST | DashboardControl | |
| `/api/settings` `/api/settings/validate` `/api/settings/backup` `/api/health` `/api/health/{id}` | GET | ReadSettings | |
| `/api/settings/restore` `/api/models` (POST) `/api/models/{id}` (DELETE) `/api/health/{id}` (PUT/PATCH/DELETE) | — | ManageSettings | |
| `/api/users` `/api/users/{id}` | — | UserAdmin | |
| `/api/usage` (+ exports/summary/peak) | GET | Usage | |
| `/api/logs` `/api/logs/export` `/api/logs/detail` | GET | BrowseLogs | `detail` is owner-gated (Admin-or-owner). |
| `/api/logs/clear-history` | POST | Admin | |
| `/api/syslog` (+ export) | GET | Admin | |
| `/api/streams` `/api/streams/detail` | GET | BrowseStreams | `detail` is owner-gated. |
| `/api/streams/clear-history` | POST | Admin | |
| `/api/testchat/models` `/api/testchat` | GET/POST | TestConsole | |

**Unknown `/api/*` route** ⇒ Admin (fail-closed). Good.

### 2b. Proxy (`HttpListener`, Ollama/OpenAI/Anthropic-compatible)

| Endpoint | Current auth | Notes |
|---|---|---|
| `/` (GET/HEAD) | **Public** | Health probe. Fine to leave open. |
| `/api/version` (GET) | **Public** | Version string. Minor info leak. |
| `OPTIONS` (CORS preflight) | **Public** | Only when `EnableCors`. |
| `/scalar`, `/scalar/`, OpenAPI spec | **Public** (opt-in) | Only when `EnableApiExplorer`. Exposes API docs. **Finding P3 (optional).** |
| `/api/chat` `/api/generate` `/api/embeddings` `/api/embed` `/api/tags` | **Key** (when `RequireApiKey`) | Per-key model grant enforced (403 if not allowed). |
| `/api/ps` `/api/show` | **Key** (when `RequireApiKey`) | Local stubs, no upstream call. |
| `/api/pull` `/api/push` `/api/create` `/api/copy` `/api/delete` | **Key** (when `RequireApiKey`) | Return 501 (unsupported). |
| `/v1/chat/completions` `/v1/responses` `/v1/responses/{id}` `/v1/responses/compact` | **Key** (when `RequireApiKey`) | Per-key model grant enforced. |
| `/v1/models` `/v1/models/{id}` | **Key** (when `RequireApiKey`) | Local mapping lookup. |
| `/models` `/models/` `/models/{id}` | **Key** (when `RequireApiKey`) | Local mapping lookup. **This is your "open /models" — open only because `RequireApiKey` defaults off (P1).** |
| `/messages` `/v1/messages` `/v1/messages/{id}` | **Key** (when `RequireApiKey`) | Anthropic-compatible. |

### 2c. MCP server (`HttpListener`)

| Endpoint | Current auth | Notes |
|---|---|---|
| All JSON-RPC (`initialize`, `tools/list`, `tools/call`, session lifecycle) | **Key+Mcp** (always, when keys exist) | 401 no token, 403 no MCP access. Per-module allow-list enforced. **Already locked.** |

---

## 3. Findings

| # | Sev | Surface | Endpoint | Issue |
|---|---|---|---|---|
| **W1** | 🟡 Med | Web | `GET /api/mappings` | **RESOLVED (§4a).** Previously capability `None` returned the full mapping list to every signed-in role. Now the list is filtered to the caller's `AllowedModels` unless their role is meant to see the whole catalog (Admin, Models Read Only, Model Admin, User Admin, registration roles). |
| **W2** | ⚪ Low | Web | `GET /api/mappings/discovery` | Same `None` capability; discovery metadata. Minor. |
| **P1** | 🔴 High | Proxy | whole surface incl. `/models`, `/api/chat`, `/api/tags` | `ProxySecurity.RequireApiKey` **defaults to `false`** → the proxy is **open by default**. If `ListenAddress` is ever anything other than `localhost`, that's network-exposed. This is the root cause of "the model list is open." |
| **P3** | ⚪ Low | Proxy | `/scalar`, OpenAPI spec | API docs served in the clear even when `RequireApiKey` is on (only when the explorer is enabled). Optional to gate. |

**Verified already-secure (no change):** MCP auth (2c); proxy per-key model grants on every model
route; dashboard detail endpoints owner-gated; API-key confinement to the registration surface;
fail-closed default for unknown `/api` routes; `/api/auth/*` and the registration spec being public by
design.

---

## 4. Proposed changes (for your approval)

### W1/W2 — Gate the mapping reads behind a capability
Two options; **need your decision on which roles may read mappings**:

- **Option A (recommended): add a new `ViewModels` capability** (`1<<15`) and map
  `GET /api/mappings` + `GET /api/mappings/discovery` to it. Then assign it explicitly. Suggested
  default: Admin, DashboardReadOnly, SettingsReadOnly, TestConsole, RequestsReadOnly, UsageReadOnly.
  (Leaves it off for SyslogReadOnly, LogsReadOnly, UserAdmin.)
- **Option B (less code): reuse `ReadSettings`** for those two routes. Gains you everything
  `ReadSettings` roles already have; no new enum bit. Coarser than A.

### P1 — Stop the proxy being open by default
Three options; **need your decision** (this is the important one):

- **Option A (most secure): default `RequireApiKey` to `true`.** Existing open-proxy clients must add
  a key. Cleanest long-term posture.
- **Option B: keep default `false` but add a loud in-app warning + docs** when the proxy runs with
  `ListenAddress != localhost` and `RequireApiKey=false`.
- **Option C: make `/models`, `/v1/models`, `/api/tags` always require a key** even when
  `RequireApiKey` is off (per-endpoint lock), leaving the heavy model routes behind the toggle.

### P3 — Gate the API explorer/spec (optional)
Require a valid key for `/scalar` and the OpenAPI spec when `RequireApiKey` is on. Leave `/` and
`/api/version` public (health/version).

---

## 5. Open questions for you

1. **P1 is the big one.** Default `RequireApiKey` to **true** (A), warn (B), or per-endpoint lock the
   model-list reads (C)? Or a combination?
2. For **W1**, do you want a dedicated `ViewModels` capability (A) or reuse `ReadSettings` (B)? And
   which roles should see the mapping list?
3. Any concern about **P3** (gating the API explorer/spec), or leave as-is?
4. Confirm scope: implement proxy + web + MCP, or web + proxy only?
