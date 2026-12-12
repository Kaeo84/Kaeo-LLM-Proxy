# Plan: Include-Usage Setting for Upstream Requests

**Repository:** `Kaeo84/Kaeo-LLM-Proxy` (C# / .NET 10)
**Date:** 2026-12-11
**Status:** Implemented (commit `e0c0bad`, follow-up adds the Windows GUI toggle and DB persistence)

---

## 1. Problem Statement

After the recent fix for the dropped synthesized usage chunk in OpenAI SSE streams (commit `191b34b`), token counts are no longer being captured reliably — possibly because LM Studio (and other local OpenAI-compatible servers) only reports usage when the request carries `stream_options.include_usage: true`.

The proxy currently strips `stream_options` from the upstream-bound request (Copilot compatibility) and synthesizes a terminal usage chunk from timings-derived totals. When the upstream never reports usage, the synthesized chunk can carry zero/incorrect counts.

**Goal:** Add a setting feature that injects `{"include_usage": true}` into the upstream-bound request so the upstream reports real usage, restoring token counts.

---

## 2. Current State (verified)

### Request normalization path
- `OllamaProxyHandler.Passthrough.cs` → `NormalizeRequestBody(...)` (line ~2466):
  - Reads `stream_options` from the client body via `ReadStreamOptions`.
  - When Copilot compatibility is on (default), strips `stream_options` from the upstream-bound body and captures `StreamOptionsInfo(Present, IncludeUsage, Stripped)`.
  - The response path then synthesizes a terminal usage chunk via `OpenAiStreamTerminator`.
- `OpenAiStreamTerminator` (`Translation/OpenAiStreamTerminator.cs`):
  - `_usageEmitted` flag + `BuildPendingUsageFrame(promptTokens, completionTokens)` — injects the synthesized usage frame just before the upstream's `[DONE]`.
  - `BuildTerminalFrames(...)` appends the usage chunk + `[DONE]` when the upstream omitted them.
- `FillTokenStats` (`OllamaProxyHandler.Helpers.cs`, line ~1300):
  - Reads `timings` from llama.cpp-style chunks and derives `PromptTokens`/`CompletionTokens` when `usage` is absent.

### Settings flow
- `AppSettings` (`Core/Models/AppSettings.cs`): persisted to `Data/settings.jsonc`; `UseIrTranslation` and `HideHeartbeatLogs` are runtime-only settings.
- `DashboardEndpoints.Settings.cs`: `GET/PUT /api/settings` — `BuildSettingsView` + `SettingsUpdate` DTO + `ApplySettings`.
- `DashboardDtos.cs`: `SettingsUpdate` (partial update, non-null fields applied).
- Web GUI (`wwwroot/js/app.js`): settings tab renders bool toggles from a `{ path, label, type }` list.

### Gap
- There is no setting to force `stream_options.include_usage: true` into the upstream-bound request. When the upstream (e.g. LM Studio) only reports usage when asked, the proxy synthesizes a chunk from timings — which can be zero/incorrect.

---

## 3. Proposed Fix

### Step 1 — New setting: `EnableIncludeUsage`

**Files:** `Core/Models/AppSettings.cs`, `Services/Proxy/OllamaProxyHandler.Passthrough.cs`, `Web/DashboardDtos.cs`, `Web/DashboardEndpoints.Settings.cs`, `Web/wwwroot/js/app.js`, `Web/wwwroot/index.html`

1. **`AppSettings`**: Add `public bool EnableIncludeUsage { get; set; } = false;` (default off — preserves current behavior).
   - Persisted through `RuntimeSettings.EnableIncludeUsage` (`[JsonIgnore]` in `settings.jsonc`), matching `UseIrTranslation`: the value lives in the `runtime_settings` SQLite table (`enable_include_usage`) and must also be copied by `AppSettings.Clone()` — the handler serves requests from that private snapshot, so a missed clone silently disables the feature.
2. **`NormalizeRequestBody`** (`OllamaProxyHandler.Passthrough.cs`):
   - When `settings.EnableIncludeUsage` is true, inject `stream_options: { "include_usage": true }` into the upstream-bound body (even if the client did not send `stream_options`).
   - This ensures the upstream reports real usage; the proxy's `OpenAiStreamTerminator` will then observe `UsageSeen` and skip synthesizing a zero-count chunk.
   - Do NOT strip the client's own `stream_options` when the setting is on — forward it (or merge) so the upstream sees the request.
3. **`SettingsUpdate` DTO** (`DashboardDtos.cs`): Add `public bool? EnableIncludeUsage { get; set; }`.
4. **`DashboardEndpoints.Settings.cs`**:
   - `BuildSettingsView`: include `enableIncludeUsage = s.EnableIncludeUsage`.
   - `ApplySettings`: `if (u.EnableIncludeUsage is { } eiu) s.EnableIncludeUsage = eiu;`.
   - `ValidateSettings`: no range check needed (bool).
5. **Web GUI** (`app.js` + `index.html`):
   - Add `{ path: 'enableIncludeUsage', label: 'Include usage in upstream requests', type: 'bool', hint: 'Inject stream_options.include_usage: true into upstream requests so the upstream reports real token counts.' }` to the settings tab toggle list.
   - Serve dashboard assets with `Cache-Control: no-cache` so a rebuilt proxy never keeps showing a browser-cached `app.js` with the toggle missing.
6. **Windows GUI** (`UI/MainForm.cs` + `MainForm.Designer.cs`):
   - `_chkIncludeUsage` checkbox on the Settings tab directly below the IR-translation toggle, wired into the load, save, and immediate-persist paths.
7. **Database** (`Infrastructure/Data/AppDatabase.cs`): `enable_include_usage INTEGER NOT NULL DEFAULT 0` on `runtime_settings` — baseline `CREATE TABLE`, migration list, `LoadRuntimeSettings` SELECT/ordinal, and the `SaveRuntimeSettings` INSERT/upsert/parameters.
8. **Tests**:
   - Unit test: `NormalizeRequestBody` injects `stream_options.include_usage: true` when the setting is on.
   - Unit test: when the setting is off, the body is unchanged (current behavior preserved).
   - Web endpoint test: `GET/PUT /api/settings` round-trips `enableIncludeUsage`.
   - Schema test: the column exists in a brand-new database and the value survives a save/reload.
   - Clone test: `AppSettings.Clone()` carries the toggle.

### Step 2 — Verify token counts restore

- After the setting is wired, verify that LM Studio (or the local upstream) reports usage when the setting is on, and that the Usage tab shows real counts.

---

## 4. What This Plan Does NOT Do

- No changes to the `OpenAiStreamTerminator` logic — it already handles `UsageSeen` correctly once the upstream reports usage.
- No changes to the `/api/usage` endpoint shape — the new setting is additive.
- No changes to the existing `stream_options` stripping behavior when the setting is off.

---

## 5. Validation Steps

1. Build the solution (`run_build`).
2. Run existing tests to verify no regressions.
3. Manually verify:
   - With `enableIncludeUsage` off (default): current behavior preserved.
   - With `enableIncludeUsage` on: upstream receives `stream_options.include_usage: true` and token counts are captured.
