# Per-Model Running Hours (Time-Windows) with GUI Override

Design only. Nothing here is implemented.

## Understanding

Some upstreams price the same model differently by time of day — the Qwen Cloud tiers are
discounted roughly 08:00–20:00 local time and much more expensive outside that window. Today the
proxy has no notion of *when* a mapping may be used: a client that fires a request at 02:00 gets
routed to the expensive endpoint silently, and the only way to stop it is to switch the mapping off
by hand (which also hides it from discovery, kills its heartbeats, and stays off until somebody
remembers to switch it back on).

What is wanted is a per-model schedule: the mapping keeps existing, stays visible, keeps its
heartbeats, but requests outside its window are refused with a clear reason instead of being
billed. Two knobs on top of that:

1. **Override** — an operator can decide "I know it's outside the window, send it anyway", for one
   model or for the whole proxy, without editing the schedule.
2. **Disable** — the schedule itself can be switched off per model without throwing the configured
   window away.

Default for every mapping, including every existing row: **no schedule, no limiting**. The feature
is strictly opt-in and must be a no-op for anyone who never touches it.

## Assumptions

- The window is a **daily** start/end wall-clock pair. Weekly/day-of-week selection is explicitly
  out of scope (see Non-goals) — the discount case is the same hours every day.
- "My time" means the **machine's local time zone** unless the mapping names a time zone
  explicitly. A container deployment has no operator's wall clock, so the named-zone path matters
  there.
- Outside the window the model is **refused, not queued**. Buffering a request until the window
  opens would hold a client socket open for hours; that is a different feature.
- Refusal is a *client-visible routing outcome*, not a failure of the proxy: it belongs in the
  request log like any other answered request, and must **not** appear on the dashboard alert bar
  (which reports components that are broken, not models that are intentionally off-hours).
- Heartbeats and SSE keep-alive are unaffected. The heartbeat is a liveness ping, not a completion,
  and turning it off would make the model look dead for reasons unrelated to the schedule.
- Discovery (`/v1/models`, `/api/tags`) keeps listing an off-hours model. Hiding it would make a
  scheduled model indistinguishable from a disabled one and would surprise clients that cached the
  list.
- Overrides are **in-process runtime state only**. They are never written to `settings.jsonc` or
  `model_mappings`, so a restart always returns to the configured schedule and an override can
  never silently become permanent.

## Approach

### 1. Model (`Kaeo LLM Proxy Core\Models\AppSettings.cs`, `ModelMapping`)

Four persisted properties, all opt-in:

| Property | Type | Default | Meaning |
|---|---|---|---|
| `RunningHoursEnabled` | `bool` | `false` | The only switch that matters. `false` ⇒ no limiting, regardless of the other three. |
| `RunningHoursStart` | `TimeOnly?` | `null` | Inclusive window start, wall clock. |
| `RunningHoursEnd` | `TimeOnly?` | `null` | Exclusive window end, wall clock. |
| `RunningHoursTimeZoneId` | `string?` | `null` | Time zone id; null/empty ⇒ `TimeZoneInfo.Local`. |

Plus one **non-persisted** runtime field, mirroring how `AutoMissingSinceUtc` sits beside the
persisted members:

- `DateTime? ScheduleOverrideUntilUtc` — `[JsonIgnore]`, not a database column. Set by the override
  controls, cleared on restart.

Semantics to implement as a single helper on `ModelMapping` so every caller agrees:

```
bool IsWithinRunningHours(DateTimeUtc nowUtc)
  !RunningHoursEnabled                      -> true
  ScheduleOverrideUntilUtc > nowUtc         -> true
  start/end not both set                    -> true   (incomplete schedule = no limiting)
  zone = ResolveZone(RunningHoursTimeZoneId)
  local = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone)
  start < end   -> local.TimeOfDay >= start && local.TimeOfDay < end
  start > end   -> local.TimeOfDay >= start || local.TimeOfDay < end   // crosses midnight
  start == end  -> true (treated as "no window configured"; the GUI refuses to save it)
```

`ResolveZone` uses `TimeZoneInfo.TryFindSystemTimeZoneById` and falls back to
`TimeZoneInfo.Local` with a one-time `Log.Warning` — a Windows id must not throw inside the Linux
container image.

`Clone()` must copy the four persisted members and must **not** copy the override.

### 2. Persistence (`Kaeo LLM Proxy Infrastructure\Data\AppDatabase.cs`)

Four columns appended last in `CREATE TABLE model_mappings` (the reader uses positional
ordinals, so new columns go at the end, after `enable_include_usage`):

```
running_hours_enabled     INTEGER NOT NULL DEFAULT 0,
running_hours_start       TEXT NULL,
running_hours_end         TEXT NULL,
running_hours_time_zone   TEXT NULL
```

`TimeOnly?` is stored as the round-trippable `"HH:mm"` string so the column stays readable in a
SQLite browser. Add the matching `ALTER TABLE` entries to the migration list, and wire the values
through the `SELECT`, the `INSERT`/UPSERT, its parameters, and the reader — the same six touch
points every previous mapping column went through (`redirect_manual_compaction` is the most recent
worked example).

### 3. Enforcement (`Kaeo LLM Proxy Services\Proxy\`)

A new exception beside `ModelResolutionException` / `ModelAccessDeniedException`:

```
private sealed class ModelOutsideWindowException(string message, TimeSpan retryAfter) : Exception(message)
```

and a gate that mirrors the existing `EnsureClientModelAccess` seam — a sibling, deliberately
*not* folded into `ResolveMapping`, for the same reason the access gate isn't: internal callers
resolve their own mappings and need to react differently.

```
private void EnsureModelWithinRunningHours(ModelMapping mapping)
```

Call sites: every place a **client** request resolves the mapping it is about to forward to —
`OllamaProxyHandler.OllamaApi.cs` (chat/generate/stream, embed),
`OllamaProxyHandler.ApiTranslation.cs:156`, and `OllamaProxyHandler.Passthrough.cs:558`. Placing
it next to the existing `EnsureClientModelAccess` calls keeps one obvious gate region per path.

Response mapping, handled where the other two exceptions are already caught:

- **HTTP 429**, `Retry-After` set to the whole seconds until the window opens.
- Ollama body: `{"error": {"message": "Model 'qwen-x' is only available 08:00-20:00 (UTC+8);
  available again in 3h 12m.", "type": "model_outside_running_hours"}}`
- OpenAI body: same message with `"type": "rate_limit_error"` and
  `"code": "model_outside_running_hours"`, so the two wire formats stay in step the way the
  existing 404/403 pair is.

Compaction (`OllamaProxyHandler.Compaction.cs`): if the resolved compaction **target** is outside
its window, skip compaction and return `(false, null)` — exactly the existing "no resolved target"
behaviour. Compaction is a proxy-internal cost; refusing the user's real request because a
summariser was off-hours would be the wrong trade.

Discovery (`OllamaProxyHandler.Discovery.cs`): unchanged for the wire format. Optionally add a
`running_hours` object to `/api/mappings/discovery` so the GUIs can badge a row without
re-implementing the window math.

### 4. Override surface

Two levels, both in-memory, both surfaced through the existing host so the WinForms process, the
headless process and the Web dashboard all see the same state:

- **Per mapping** — `POST /api/mappings/{idOrName}/override` with `{"minutes": 120}` (or
  `{"minutes": 0}` to clear). Sets `ScheduleOverrideUntilUtc = now + minutes`.
- **Global** — `POST /api/running-hours/override` with `{"minutes": N}` and
  `POST /api/running-hours/disable` / `enable` for the whole feature, backed by
  `AppSettings.RunningHoursGloballyDisabled` (`[JsonIgnore]`, runtime only). Checked first in
  `IsWithinRunningHours` so one flag turns the whole feature off during an incident.

`GET /api/status` gains the current state (which models are off-hours, when they reopen, whether an
override is active and for how long) so both GUIs render the same truth from one call.

### 5. WinForms (`src\Kaeo LLM Proxy\UI\`)

`ModelMappingDialog.cs` — a "Running Hours" group following the shape of the existing compaction
group:

- `_chkRunningHours` ("Limit this model to a daily window"), bound to `RunningHoursEnabled`.
- Two `DateTimePicker`s in `ShowTimeOnly` format (start/end) plus a `_cboRunningHoursZone`
  populated from `TimeZoneInfo.GetSystemTimeZones()` with "(machine local)" first.
- A status label that recomputes on every change, themed like `_lblCompactionStatus`:
  `Currently inside the window — closes 20:00` / `Currently outside the window — opens 08:00
  tomorrow` / `Start and end are the same time, so no window is applied`.
- Load/save wired the same way `RedirectManualCompaction` is, with the same immediate-save idiom
  (`_settings.Save(); _database.SaveRuntimeSettings(...)` inside an
  `IOException or DbException` filter) on the mappings grid.
- A "Bypass 2h" action on the Models grid row when the mapping is currently off-hours.

### 6. Web dashboard (`src\Kaeo LLM Proxy Web\`)

- Model editor form (the block around `app.js:1900-2300`): a Running Hours section with an enable
  checkbox, two `<input type="time">`, a time-zone select, and the same live status line. The
  editor already PUTs a whole `ModelMapping`, so the new fields ride along with no endpoint change.
- Models list row: an `outside window` badge with the reopen time, and a "Bypass" button that
  calls the override endpoint. The badge is a normal row state, **not** an alert-bar entry.
- A small "Running hours" control in the MCP/Settings area showing the global override countdown
  and the disable-all switch. If it is added as a Settings field it belongs in `SETTINGS_SCHEMA`,
  which yields the input, the save payload and the reload for free.

### 7. Observability

- One `Log.Warning` per distinct refusal, throttled per mapping (a client polling every 30s must
  not flood `system_logs`); the full detail goes to the request log row with its own outcome so
  the Requests tab can filter on it.
- `/api/status` reports the schedule state; the alert bar stays out of it.

## Non-goals

- Day-of-week / per-weekday windows, holiday sets, and multiple windows per day.
- Queuing or deferring requests until a window opens.
- Cost or token *budgets* (a dollar/usage ceiling is a separate, larger feature; the window is the
  cheap approximation of it).
- Per-API-key schedules. The existing key allow-list already covers "who", this covers "when".
- Hiding off-hours models from discovery.
- Persisting overrides.

## Key Files

- `src\Kaeo LLM Proxy Core\Models\AppSettings.cs` — `ModelMapping` members, `IsWithinRunningHours`,
  `Clone`, and the runtime `AppSettings.RunningHoursGloballyDisabled`.
- `src\Kaeo LLM Proxy Infrastructure\Data\AppDatabase.cs` — four columns, migrations, SELECT,
  INSERT/UPSERT, parameters, reader.
- `src\Kaeo LLM Proxy Services\Proxy\OllamaProxyHandler.cs` — `ModelOutsideWindowException`,
  `EnsureModelWithinRunningHours`, and the 429/`Retry-After` response shape.
- `src\Kaeo LLM Proxy Services\Proxy\OllamaProxyHandler.OllamaApi.cs`,
  `…ApiTranslation.cs`, `…Passthrough.cs` — gate call sites.
- `src\Kaeo LLM Proxy Services\Proxy\OllamaProxyHandler.Compaction.cs` — skip compaction when the
  target is off-hours.
- `src\Kaeo LLM Proxy Web\DashboardEndpoints.Mappings.cs` — override endpoint, schedule fields in
  the discovery/status payloads.
- `src\Kaeo LLM Proxy Web\DashboardEndpoints.Settings.cs` / `DashboardDtos.cs` — global override
  and disable-all.
- `src\Kaeo LLM Proxy Web\wwwroot\js\app.js` + `wwwroot\index.html` — editor section, row badge,
  bypass button, global control.
- `src\Kaeo LLM Proxy\UI\ModelMappingDialog.cs` (+ Designer) — the Running Hours group.
- `src\Kaeo LLM Proxy\UI\MainForm.cs` (+ Designer) — Models grid badge and bypass action.

## Steps

- [ ] Add the four persisted members plus `IsWithinRunningHours` and the non-persisted
	  `ScheduleOverrideUntilUtc` to `ModelMapping`; copy the persisted ones in `Clone()`.
- [ ] Add `running_hours_enabled` / `_start` / `_end` / `_time_zone` to the `model_mappings`
	  baseline schema and the migration list.
- [ ] Wire the four columns through SELECT, INSERT/UPSERT, parameters and the reader.
- [ ] Add `AppSettings.RunningHoursGloballyDisabled` (runtime-only) and the global override
	  timestamp.
- [ ] Add `ModelOutsideWindowException` and `EnsureModelWithinRunningHours` to the handler.
- [ ] Call the gate from the Ollama, API-translation and passthrough client paths.
- [ ] Emit 429 + `Retry-After` in both the Ollama and OpenAI error shapes.
- [ ] Skip compaction when the resolved target mapping is outside its window.
- [ ] Add the per-mapping and global override/disable endpoints and the `/api/status` schedule node.
- [ ] Build the WinForms Running Hours group with the live status label and wire load/save.
- [ ] Add the WinForms Models-grid off-hours badge and bypass action.
- [ ] Add the web editor section, row badge, bypass button and global control.
- [ ] Throttle the refusal log line and record the outcome on the request log row.
- [ ] Tests: window math (inside, outside, exactly at start, exactly at end, wrap-around,
	  start == end, incomplete schedule), time-zone resolution including an unknown id falling
	  back to local, override honoured and expired, global disable, 429 + `Retry-After` on both
	  wire formats, compaction skip, and the four columns' round-trip.
- [ ] Build the solution and run the mapping, proxy-routing and settings suites.
- [ ] Commit.

## Notes

- Ordering matters in `AppDatabase`: `LoadRuntimeSettings`/`LoadModelMappings` read by ordinal, so
  appending a column in the middle silently shifts every later field.
- `TimeOnly` round-trips cleanly as `"HH:mm"`; do not store a full ISO timestamp for a wall-clock
  value — it invites the reader to apply the wrong offset.
- The container image runs Linux while the desktop host runs Windows, so any time-zone id an
  operator can pick must survive `TryFindSystemTimeZoneById` on both, or degrade to local time with
  a warning rather than throwing on the request path.
- The gate must stay outside `ResolveMapping`: that method is documented as the single routing
  authority shared by internal callers, and the existing per-request gates already sit beside it
  rather than inside it.
