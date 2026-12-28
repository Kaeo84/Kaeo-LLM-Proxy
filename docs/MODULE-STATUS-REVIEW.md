# Module Status Review — Chat Interface WebGUI & TeamCity

Reviewed at `331cc35` on `main`.
Working tree clean at review time.

Full suite at the time of writing: **2183 tests — 2182 passed, 0 failed, 1 skipped** (the skip is the
pre-existing `KAEO_VERIFY_DB` opt-in check). §1 was verified at 2146; §3's work took the suite to 2183.

---

## 1. Chat Interface — WebGUI multi-channel test send (Priority 1)

### Status: ✅ Feature complete — one reporting defect found and fixed

The multi-channel test send described at the end of the last context session was finished and
committed before this review. Nothing was half-done. It landed in two commits:

| Commit | Subject |
|---|---|
| `8be1884` | Add a multi-channel test message to the Chat Interface module |
| `331cc35` | Let the web dashboard tick several channels for a test send |

### What was delivered

**Core module contract** (`Kaeo LLM Proxy Core/Modules/`):
- `ModuleSettingsAction.AllowMultipleRecords` — set with `.MultipleRecords()`. It lives on the
  *action*, not on `ModuleSettingsKind`, so a multi-select never leaks into the saved settings
  payload.
- `.AskFor(prompt, default)` — adds a free-text box whose value arrives as the action `parameter`.
- `IModuleSettingsActions.RunAction(actionId, parameter, recordKeys)` — a new three-argument
  overload with a **default interface implementation** that folds onto the two-argument form.
  Modules built against the older contract keep compiling and keep working untouched.

**Web host** (`Kaeo LLM Proxy Web/`):
- `POST /api/modules/{id}/config/action` accepts `recordKeys` (array) *or* the legacy `recordKey`
  (string), so an old dashboard against a new host — or a new dashboard against an old host — both
  still work.
- Fan-out is capped at `MaxActionRecordKeys = 200`.
- `ParseActionRequest` type-checks every property through `ReadString`; `GetString()` throws on
  numbers and objects, so a hand-crafted body must not fault the endpoint.
- The action runs inside `Task.Run(...).WaitAsync(TimeSpan.FromMinutes(5))` — a channel that stops
  answering holds a request thread open for five minutes, which is the deliberate trade-off.

**Dashboard UI** (`wwwroot/js/app.js`, `app.css`):
- `checklist(a)` renders a tick-list with *Select all* / *Clear*.
- Ticks are carried over by key when the list is refilled, so a re-scan doesn't silently drop the
  operator's selection.
- The list refills on `focusin`, so channels added after the dialog was opened still appear.
- Empty state reads "(nothing in the list yet)".

**Bridge** (`ChatInterface/Core/ChatBridge.cs`):
- `TestSendAsync(channelNames, text, IProgress<ChatSendResult>, ct)` is the single fan-out used by
  **both** the WinForms panel and the web dashboard.
- Legs run **sequentially on purpose** — parallel sends trip provider rate limits and make healthy
  channels look like failures.
- Failures are captured per leg, never thrown; only genuine cancellation propagates.
- Test sends deliberately **bypass the `chat_send` enable toggle** (a diagnostic has to work when
  the tool is switched off) but still write the same MCP activity entries.

### One real defect found while reviewing it — now fixed

The WinForms panel streams live per-channel lines:

```python
OK   ops-alerts (412 ms): Message sent successfully
FAIL backup (3005 ms): A task was canceled.
```

The web dashboard shows one aggregate toast, and `ChatInterfaceModule.SettingsActions.cs` built it
from `results[0].Detail` only:

```csharp
$"Sent to all {results.Count} channel(s): {results[0].Detail}"
```

`ChatSendResult.Detail` is **the message id on success** (see the record's own doc comment in
`ChatBridge.cs`), and a message id belongs to exactly one channel. So on a successful multi-channel
send the dashboard reported the *first* channel's message id as though it were the answer for all of
them — actively misleading, not merely terse.

**Fixed:** `DescribeSuccess` now names every channel with its own timing and message id, mirroring
the desktop panel, joined onto one line because the dashboard surfaces it in a transient toast rather
than a scrolling results box. Covered by three new tests in `ChatTestSendTests.cs`.

The failure path was already correct — it names each failing channel and its reason.

---

## 2. TeamCity module — capability review

Requirement under test:

> An AI model should be able to do everything to create/update/delete projects and define builds,
> kick off builds, pull back build logs and application logs if needed.

### MCP surface after this work (20 tools)

| Group | Tools | Gated by |
|---|---|---|
| Read / status | `ci_status`, `ci_builds`, `ci_build`, `ci_wait`, `ci_queue`, `ci_log`, `ci_artifacts`, `ci_projects`, `ci_config` | `statusToolEnabled` |
| Trigger | `ci_trigger` | `triggerToolEnabled` |
| Write | `ci_provision`, `ci_project_create`, `ci_vcs_root_create`, `ci_step_add`, `ci_parameter_set`, `ci_trigger_add`, `ci_artifacts_set`, `ci_update`, `ci_delete` | `provisioningToolEnabled` |

`ci_projects` and `ci_config` deliberately follow the *status* switch, so a model can always
describe a server it is not allowed to change.

### Requirement-by-requirement verdict

| # | Requirement | Verdict | Evidence |
|---|---|---|---|
| 1 | **Create** projects | ✅ Present | `ci_project_create`, `ci_provision` |
| 2 | **Update** projects | ✅ Closed | `ci_update kind=project` renames, re-parents and edits the description. Read-merge-write, so untouched fields survive TeamCity's replace-on-PUT. |
| 3 | **Delete** projects | ✅ Present | `ci_delete kind=project` |
| 4 | **Define** builds (create) | ✅ Present | `ci_provision` builds project → VCS root → build type → steps → parameters → triggers → artifacts → agent requirements in one call; `ci_step_add`, `ci_parameter_set`, `ci_trigger_add`, `ci_artifacts_set`, `ci_vcs_root_create` do it incrementally. |
| 5 | **Update** a build definition | ✅ Closed | `ci_update` covers build type name / description / paused, any build setting via `property` / `removeProperty`, VCS root `url` / `branchSpec` / properties, step name / enabled / command / properties, trigger name / enabled / properties, and VCS root entry checkout rules. Parameters and artifact paths already updated in place. |
| 6 | **Delete** build parts | ✅ Closed | `ci_delete` handles `project`, `buildType`, `vcsRoot`, `step`, `trigger`, `parameter`, `feature`, and now also `vcsRootEntry` (detach), `requirement` and a raw `setting`. |
| 7 | **Kick off builds** | ✅ Present | `ci_trigger` (with parameter map), `ci_wait` for completion, `ci_queue` for the pending queue. |
| 8 | **Pull back build logs** | ✅ Closed | `ci_log` returns a tail (default 400 lines), a `startLine`/`endLine` window, or every line matching `search`. Past the byte budget it now reports the shortfall and returns what it read instead of throwing. Log-tree / flow-node selection and cross-build search are still not exposed. |
| 9 | **Pull back application logs** | ✅ Closed | New `ci_artifacts` tool lists a build's artifact tree (directories recurse, with sizes and modification times) and reads one file back as text, capped by the new `maxArtifactBytes` setting. Binary content is detected and refused rather than dumped. |
| 10 | Agent requirements | ✅ Full CRUD | `ci_provision runsOn` and `ci_provision kind=requirement` add; `ci_delete kind=requirement` removes; `ci_config` already returns the list with each requirement's id, type and properties, so the id needed to remove one is always discoverable. |

### The two gaps that drove the work

**A. "Update" was the weak verb across the whole write surface.** Five separate create-only tools
(`project`, `vcs root`, `step`, `trigger`, plus build-type settings) had no matching edit path, so the
only workaround was delete-and-recreate — losing ids, ordering and history. **Closed** by one
`ci_update` tool rather than five more create-shaped ones.

**B. "Application logs" did not exist as a concept in the module.** **Closed** by `ci_artifacts`.

### How the update path works

TeamCity's `PUT` replaces an entity outright, so `ci_update` does a read-merge-write: it GETs the
entity with a narrow `fields=` projection, applies the change, and PUTs the whole thing back. Fields
the caller never mentioned survive. An unknown `kind`, and an edit with nothing to change, are both
refused before any network call.

Sub-resource endpoints are addressed **without** the `id:` prefix (`steps/RUNNER_1`,
`triggers/TRIGGER_1`, `features/…`, `parameters/…`), matching the convention the existing
`RemoveStepAsync` / `RemoveTriggerAsync` already used. Top-level entities keep `id:`.

### Assumption about "application logs"

The phrase is not defined anywhere in the repo, `docs/Notes.txt` or `docs/TEAMCITY-CI.md`. I assumed
it means **log files produced by the application being built, tested or deployed** — as opposed to
TeamCity's own build console output. Those reach TeamCity as **build artifacts**, which is the route
`ci_artifacts` now opens. The alternative reading — TeamCity server's own `teamcity-services.log` —
would be a different endpoint (`app/server/logs`) and a small addition on top of what is here; the SSH
module is the other way to reach it. **This assumption is still unconfirmed.**

---

## 3. Work done

| Priority | Change | Closes | State |
|---|---|---|---|
| 1 | New `ci_artifacts` tool: list a build's artifact files, and fetch one file's content (size-capped by a new `maxArtifactBytes` setting alongside `maxLogBytes`). The practical route to application logs. | Gap 9 | ✅ Done |
| 2 | New `ci_update` tool covering project name/parent/description, build type name/description/paused, any build setting, VCS root `url`/`branchSpec`/properties, VCS root entry checkout rules, and step / trigger edits. One tool closed five gaps rather than shipping five more. | Gaps 2, 5 | ✅ Done |
| 3 | Deepen `ci_log`: a `startLine`/`endLine` window and an in-log `search` term, plus graceful truncation instead of a hard error past the cap. | Gap 8 | ✅ Done |
| 4 | Agent requirement remove, paired with the existing add. | Gap 10 | ✅ Done — the read side needed no work: `ci_config` has projected `agent-requirements` since `5551820a`, asserted by `ConfigAndProjects_ReadWithoutTheProvisioningSwitch`. An earlier revision of this document claimed the list was unreadable; that claim was wrong. |
| 5 | VCS root entry detach. | Gap 6 (minor) | ✅ Done |
| 6 | ~~Chat: make the web test-send result list every channel like the console does.~~ | — | ✅ Done — see §1 |

A new setting, **`maxArtifactBytes`** (default 200 KB, validated 1 KB–2 MB), is wired through the four
places a limit has to be declared: `TeamCitySettings`, `TeamCityRepository` (persist + clamp),
`TeamCityModule.SettingsJson.cs` (`.kaeomod` validation) and `TeamCityModule.SettingsSchema.cs` (GUI).

### Design calls worth knowing

- **A partial log is evidence; a partial JSON document is not.** `GetLogAsync` and the artifact read
  report truncation and hand back what they got. JSON reads still throw when oversized — a
  half-parsed configuration would be worse than an error.
- **`maxLogBytes` now means "most of any one log the module reads", not "the largest tail".** The
  network work is bounded exactly as before; only the failure mode changed from throwing to reporting.
  The GUI hint was reworded to match.
- **Blank lines are dropped in tail mode only.** In a window or a search the line order *is* the
  contract, so blanks are kept and the heading counts what is actually shown.
- **Artifact paths are normalised and guarded**: backslashes become `/`, empty segments collapse, any
  `..` segment is refused before a request is made, and each segment is escaped independently.
- **Binary artifact content is detected and refused**, not dumped into the model's context.
- Both new read paths reuse `FrameUntrustedContent`, which wraps untrusted server output in a random
  GUID-delimited block with an explicit anti-prompt-injection notice.

### Still open

- Log-tree / flow-node selection, and searching across builds rather than inside one log.
