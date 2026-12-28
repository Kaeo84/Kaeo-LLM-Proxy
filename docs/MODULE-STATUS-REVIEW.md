# Module Status Review — Chat Interface WebGUI & TeamCity

Reviewed at `331cc35` on `main`.
Working tree clean at review time.

Full suite after the fix below: **2146 tests — 2145 passed, 0 failed, 1 skipped** (the skip is the
pre-existing `KAEO_VERIFY_DB` opt-in check).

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

### Current MCP surface (17 tools)

| Group | Tools | Gated by |
|---|---|---|
| Read / status | `ci_status`, `ci_builds`, `ci_build`, `ci_wait`, `ci_queue`, `ci_log`, `ci_projects`, `ci_config` | `statusToolEnabled` |
| Trigger | `ci_trigger` | `triggerToolEnabled` |
| Write | `ci_provision`, `ci_project_create`, `ci_vcs_root_create`, `ci_step_add`, `ci_parameter_set`, `ci_trigger_add`, `ci_artifacts_set`, `ci_delete` | `provisioningToolEnabled` |

`ci_projects` and `ci_config` deliberately follow the *status* switch, so a model can always
describe a server it is not allowed to change.

### Requirement-by-requirement verdict

| # | Requirement | Verdict | Evidence |
|---|---|---|---|
| 1 | **Create** projects | ✅ Present | `ci_project_create`, `ci_provision` |
| 2 | **Update** projects | ❌ **Missing** | No rename, no re-parent, no project-level parameters or settings. Only create and delete exist. |
| 3 | **Delete** projects | ✅ Present | `ci_delete kind=project` |
| 4 | **Define** builds (create) | ✅ Present | `ci_provision` builds project → VCS root → build type → steps → parameters → triggers → artifacts → agent requirements in one call; `ci_step_add`, `ci_parameter_set`, `ci_trigger_add`, `ci_artifacts_set`, `ci_vcs_root_create` do it incrementally. |
| 5 | **Update** a build definition | ⚠️ **Partial** | Parameters genuinely update (PUT-or-POST). Artifact paths update the existing `BuildArtifacts` feature rather than adding a second. But there is **no** rename / description / pause for a build type, **no** edit of an existing VCS root (URL or `branchSpec`), **no** edit of an existing step, **no** edit of an existing trigger. `TeamCityProvisioner.SetSettingAsync` exists and is the right primitive, but is only reachable through `ci_provision`'s single `buildNumberPattern` argument. |
| 6 | **Delete** build parts | ✅ Present | `ci_delete` handles `build`, `vcsRoot`, `step`, `trigger`. Detaching a VCS root *entry* from a build type is not exposed (deleting the root itself is). |
| 7 | **Kick off builds** | ✅ Present | `ci_trigger` (with parameter map), `ci_wait` for completion, `ci_queue` for the pending queue. |
| 8 | **Pull back build logs** | ⚠️ **Tail only** | `ci_log` returns the last N lines, capped by `logTailLines` (50–5000) and `maxLogBytes`. `GetLogTailAsync` streams and abandons past the cap, and **throws** rather than truncating when the log exceeds the limit. There is no full-log fetch, no log-tree / flow-node selection, no search inside a log, and no search across builds. |
| 9 | **Pull back application logs** | ❌ **Missing entirely** | There is no artifact listing and no artifact file download anywhere in the module. `ci_artifacts_set` only configures *publishing* paths — it never reads them back. A log file written by the application under test is unreachable through TeamCity today. |
| 10 | Agent requirements | ⚠️ Add-only | `AddAgentRequirementAsync` exists; no remove, no list. Only the `linux` / `windows` presets are reachable, via `ci_provision runsOn`. |

### The two real gaps

**A. "Update" is the weak verb across the whole write surface.** Five separate create-only tools
(`project`, `vcs root`, `step`, `trigger`, plus build-type settings) with no matching edit path. The
only workaround today is delete-and-recreate, which loses ids, ordering and history.

**B. "Application logs" do not exist as a concept in the module.** This is the largest gap against
the stated requirement.

### Assumption about "application logs"

The phrase is not defined anywhere in the repo, `docs/Notes.txt` or `docs/TEAMCITY-CI.md`. I have
assumed it means **log files produced by the application being built, tested or deployed** — as
opposed to TeamCity's own build console output. Those reach TeamCity as **build artifacts** (which
`ci_artifacts_set` already configures but nothing can read), or live on a target machine the build
pushed to. Both routes are unimplemented. If you meant something narrower — e.g. TeamCity server's
own `teamcity-services.log` — say so and I will redirect the work.

---

## 3. Proposed work (not started)

| Priority | Change | Closes |
|---|---|---|
| 1 | New `ci_artifacts` tool: list a build's artifact files, and fetch one file's content (size-capped, new setting alongside `maxLogBytes`). This is the practical route to application logs. | Gap 9 |
| 2 | New `ci_update` tool covering: project name/parent, build type name/description/paused, any build setting via the existing `SetSettingAsync`, VCS root `url`/`branchSpec`, and step / trigger property edits. One tool closes five gaps rather than shipping five more. | Gaps 2, 5 |
| 3 | Deepen `ci_log`: log-tree / flow-node selection, an in-log search term, and graceful truncation instead of a hard error when the log is over the cap. | Gap 8 |
| 4 | Agent requirement list + remove, paired with the existing add. | Gap 10 |
| 5 | VCS root entry detach. | Gap 6 (minor) |
| 6 | ~~Chat: make the web test-send result list every channel like the console does.~~ | **Done** — see §1 |

Every new log- or artifact-reading tool must reuse `FrameUntrustedContent`, which wraps untrusted
server output in a random GUID-delimited block with an explicit anti-prompt-injection notice.

Constraints that hold for all of the above: modules reference only `Kaeo LLM Proxy Core`; nothing is
registered unless the operator installs the module; every load and call path degrades to a readable
string rather than throwing; `docs/copilot-instructions.md` §8 is updated for any contract change.
