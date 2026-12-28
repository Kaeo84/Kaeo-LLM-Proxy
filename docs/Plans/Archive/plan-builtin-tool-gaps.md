# Plan: Close the built-in VS tool gaps

Scope: the extension's built-in tool surface (`src\Kaeo VS Extension\Core\BuiltInVsTools.cs`, 23 tools today).
Goal: cover the seven gaps from the agent self-assessment, in leverage order, without breaking the
existing read→edit→verify loop.

## Ground rules (apply to every phase)

1. **Honest or nothing** (the M11 principle): every tool reports what it actually did. If a capability
   is unavailable (no solution, no git repo, non-SDK project, debugger not running), say so explicitly —
   never silently substitute a different action.
2. **Permission gate**: every mutating tool goes through the existing AgentRuntime mode gate
   (Interactive card / Bypass / AutoPilot). Revert, debugger-continue, evaluate, and package mutation
   are always permission-classified; read-only tools are not.
3. **Testable logic lives in `Kaeo LLM Proxy VS Extension.Core`** (netstandard2.0, already referenced by
   the 762-test suite). Parsers (TRX, git output), the line-edit engine, and filter mapping go there
   with unit tests; DTE/COM/process plumbing stays in the extension project.
4. **net48 constraints**: no `WaitForExitAsync`, no `Kill(entireProcessTree)`, no
   `string.Contains(StringComparison)`. Reuse the exit-TCS + linked-CTS pattern from
   `VsTestConsoleRunner` — extract it into a shared `ProcessRunner` helper in Phase 1.
5. **Threading**: DTE on the UI thread only (`SwitchToMainThreadAsync`); processes awaited off-thread
   with `ConfigureAwait(false)`; switch back before any DTE access (the M11 wiring is the template).
6. **File conventions**: preserve BOM/line endings via the existing `FileIoWithRetry` + encoding helpers;
   tolerate `IOException` sharing violations (AllowMultipleInstances rule).
7. Each phase ends with: extension build clean + app test suite green + a commit.

---

## Phase 1 — Guard rails: git introspection + line-based edits (highest leverage)

Closes gap #2 (can't see/revert what I broke) and gap #1 (no arbitrary line-range edits).

### New file: `Core\GitTools.cs` (+ `ProcessRunner` extracted from `VsTestConsoleRunner`)

Working directory = `Path.GetDirectoryName(dte.Solution.FullName)`; detect repo with
`git rev-parse --show-toplevel` first and report "not a git repository" honestly if absent.

| Tool | Args | Behavior | Gate |
|---|---|---|---|
| `vs_git_status` | — | `git status --porcelain=v1` + branch/ahead-behind; parsed into structured text (staged / modified / untracked) | read |
| `vs_git_diff` | `paths?`, `staged?`, `contextLines?` | `git diff [--cached] [-U<n>] [-- <paths>]`; truncate huge diffs with an explicit note + per-file stat summary | read |
| `vs_git_log` | `maxCount?` (default 10), `path?` | `git log --oneline --no-decorate` for recent context | read |
| `vs_git_revert` | `paths[]` (required, non-empty) | `git checkout -- <paths>` ONLY for the listed tracked-modified files; refuses untracked paths, refuses empty list (never `checkout .`); returns the pre-revert diffstat so the model sees what was discarded | **mutating** |

Safety: `vs_git_revert` validates each path is inside the repo and currently modified (from porcelain
output) before touching anything; partial failures reported per-path. No commit/push/branch tools in
this phase — those stay with `vs_run_command` + permission gate.

### New file: `Core\VsEditTools.cs`; engine in `VS Extension.Core\LineEditor.cs` (unit-tested)

| Tool | Args | Behavior |
|---|---|---|
| `vs_edit_lines` | `filePath`, `startLine`, `endLine`, `newContent?`, `mode` (`replace`\|`insertBefore`\|`insertAfter`\|`delete`), `expectedFirstLine?`, `expectedLastLine?` | 1-based inclusive range. **Staleness guard**: when `expectedFirstLine`/`expectedLastLine` are supplied they must match the current trimmed content of those lines or the edit is refused with the actual content shown. Preserves BOM + dominant line ending. Returns the edited region ±3 context lines with new line numbers. |
| `vs_append_file` | `filePath`, `content` | Append with a leading newline when the file doesn't end with one; creates nothing (file must exist — `vs_create_file` owns creation). |
| `vs_apply_edits` | `filePath`, `edits[]` (same shape as above) | Batch applied **bottom-up by line number** so earlier ranges stay valid; validates all ranges/guards first, applies atomically (all-or-nothing), single write. |

Engine tests (in `Kaeo LLM Proxy.Tests`): range replace/insert/delete at BOF/EOF, CRLF/LF/BOM
preservation, stale-guard refusal, out-of-range refusal, batch ordering + atomicity, overlap detection.

Undo story: git revert is the undo. (Optional stretch: route edits through DTE `EditPoint` when the
document is open so VS's own undo stack works — rejected for now: it fights the BOM/line-ending
conventions and external-file writes.)

**Verification**: unit tests for the engine; manual smoke of git tools against this repo; build clean.

---

## Phase 2 — Structured test results + discovery (builds directly on M11)

Closes gap #4. Extends `VsTestConsoleRunner` — no new runner infrastructure needed.

1. **TRX logging**: add `/logger:"trx;LogFileName=<temp>.trx"` to the filtered run; parse with
   `System.Xml.Linq` in `VS Extension.Core\TrxParser.cs` (unit-tested against captured TRX samples):
   `{ total, passed, failed, skipped, durationMs, failures: [{ testName, className, message, stackTrace, durationMs }] }`.
   Return compact JSON from `vs_run_tests` when `structured: true` (new optional arg); default stays
   the current human-readable tail. Delete the temp TRX after parsing.
2. **`vs_list_tests`** `{ project?, filter? }`: `vstest.console <assembly> /ListTests` (reuse test-project
   detection + filter mapping); cache per assembly keyed by file write-time; return names grouped by class.
3. **Failure detail on demand**: `vs_get_test_failure` is NOT needed — the TRX failures array already
   carries message + stack trace; keep the surface small.
4. **Hang diagnosis (stretch)**: `/Blame:CollectHangDump` option on `vs_run_tests` when a run times out;
   report the dump path. Heavy — off by default.

Fallback honesty: when vstest is unavailable (the M11 fallback path), `structured: true` degrades to
text with an explicit note — never fabricate structure from pane scraping.

**Verification**: TrxParser unit tests (pass/fail/skipped/theory/stack-trace cases); live filtered run
against this repo's test assembly asserting the JSON counts match the text summary.

---

## Phase 3 — Debugger control (observe → interact)

Closes gap #3. New file: `Core\VsDebuggerTools.cs`, using the already-referenced `EnvDTE.Debugger`
(no new packages). All tools check `dte.Debugger.CurrentMode` first and report
"debugger is in design mode — start with vs_debug_start" honestly instead of throwing COM exceptions.

| Tool | Args | Behavior | Gate |
|---|---|---|---|
| `vs_debug_start` | `noDebug?` | `Debug.Start` / `Debug.StartWithoutDebugging` on the startup project; poll until run/break mode (ceiling ~60s) | mutating |
| `vs_debug_stop` | — | `Debugger.Stop()` | mutating |
| `vs_debug_break` | — | `Debugger.Break()` (break-all); wait for break mode | mutating |
| `vs_debug_continue` | — | `Debugger.Go()` | mutating |
| `vs_debug_step` | `kind` (`into`\|`over`\|`out`) | `StepInto/StepOver/StepOut`; wait for break mode | mutating |
| `vs_debug_set_breakpoint` | `filePath`, `line` OR `functionName` | `Debugger.Breakpoints.Add(File:, Line:)` / `(Function:)`; returns hit-condition support later | mutating |
| `vs_debug_remove_breakpoint` | `id?` / `filePath`+`line` / `all?` | remove one or all | mutating |
| `vs_debug_list_breakpoints` | — | file/line/function/enabled/hit-count | read |
| `vs_debug_get_state` | `frameIndex?` (default 0) | mode + call stack (module!function, file:line per frame) + selected frame's locals (`Debugger.CurrentStackFrame.Locals`) | read |
| `vs_debug_evaluate` | `expression`, `frameIndex?`, `timeoutMs?` | `Debugger.GetExpression(expr, Timeout:)`; returns value/type; **evaluation can execute code — always gated** | mutating |

Implementation notes:
- Break-mode waits: poll `CurrentMode` on the UI thread with `Task.Delay` off-thread hops (the
  `BuildAsync` polling pattern), 30s ceiling, explicit "did not break within…" partial result.
- Locals/expressions: cap depth (no recursive expansion of object graphs in v1; `DataMember` count +
  truncated `Value` strings, expand-on-demand via `vs_debug_evaluate "obj.Member"`).
- The debugger runs the *user's* app — document that `vs_debug_start` may launch UI/processes.

**Verification**: build clean; manual smoke in the VS experimental instance (breakpoint in the proxy
app, inspect a frame, evaluate). No unit tests possible for COM plumbing — keep logic (frame formatting,
value truncation) in `VS Extension.Core` with tests.

---

## Phase 4 — Project & package mutation

Closes gap #5. New file: `Core\VsProjectMutationTools.cs`, dotnet CLI via the shared `ProcessRunner`.
SDK-style projects only — detect via `<Project Sdk=` in the project file; classic/packages.config
projects get an explicit "not supported; edit manually" refusal (honest, not silent).

| Tool | Args | Behavior | Gate |
|---|---|---|---|
| `vs_add_package` | `project`, `packageId`, `version?` | `dotnet add <proj> package <id> [-v <ver>]`; omit version → latest stable; returns the resolved version + restore output tail | mutating |
| `vs_remove_package` | `project`, `packageId` | `dotnet remove package` | mutating |
| `vs_add_project_reference` | `project`, `referencedProject` | `dotnet add reference` | mutating |
| `vs_remove_project_reference` | `project`, `referencedProject` | `dotnet remove reference` | mutating |
| `vs_create_project` | `template` (console/classlib/xunit/…), `name`, `framework?`, `addToSolution?` (default true) | `dotnet new <template> -n <name> -o <dir>` under the solution root + `dotnet sln <sln/slnx> add` (.NET 10 SDK handles .slnx — verify at implementation; if the installed SDK can't, report honestly and skip the add) | mutating |
| `vs_set_target_framework` | `project`, `framework` | surgical `XDocument` edit of `<TargetFramework(s)>` (preserve formatting/comments), then `dotnet restore` | mutating |

Notes:
- Resolve project by name via the existing DTE enumeration (reuse `VsTestConsoleRunner.CollectTestProjects`
  generalized to `CollectProjects`), then operate on its `FullName` path.
- After mutation, VS auto-reloads SDK projects; follow with `vs_build` guidance in the result text.
- Version pinning: respect `Directory.Packages.props` (central package management) — if present,
  `dotnet add package` handles it; surface the CPM note in the result.

**Verification**: unit tests for the csproj TFM edit (formatting preservation, multi-TFM); live smoke
adding/removing a trivial package on a scratch project; build clean.

---

## Phase 5 — Task memory + non-blocking inquiry

Closes gaps #6 and #7. Smallest phase; mostly convention + two small tools.

1. **Agent notes convention**: `.kaeo/notes.md` at repo root (gitignored by default suggestion, but the
   user decides — do NOT auto-edit .gitignore).
   - `vs_append_note` `{ text, tags? }`: appends `- [yyyy-MM-dd HH:mm] (tags) text` entries; creates the
	 file/folder on first use; IOException-tolerant.
   - `vs_read_notes` `{ maxEntries? }`: newest-first tail.
   - Prompt wiring: inject the last ~10 entries into the agent system prompt (the extension's prompt
	 composer) under "Recent session notes" so decisions survive compaction and new sessions.
   - Compaction hook: when the VM compacts context (existing flow), append the compaction summary as a
	 note automatically — task context persists without manual calls.
2. **`vs_inquiry` timeout/default**: add optional `timeoutSeconds` and `defaultOption`. In **AutoPilot**
   mode only, on timeout proceed with the default and return "(no answer within Xs; proceeded with
   default: Y)" — explicit, never silent. Interactive/Bypass keep current behavior (a human is assumed
   present in Interactive; Bypass already auto-answers).
3. **`vs_notify`** `{ text }`: fire-and-forget status line in the transcript (reuses the status ChatLine
   kind) so the model can inform without blocking on a question.

**Verification**: notes formatting/IO-tolerance unit tests; manual check of prompt injection and
AutoPilot timeout path; build clean.

---

## Ordering & effort

| Phase | Closes | Size | Depends on |
|---|---|---|---|
| 1. Git + line edits | #2, #1 | M (2 tool files + engine + ProcessRunner extraction + tests) | — |
| 2. Structured tests | #4 | S–M (TRX parser + /ListTests + cache) | M11 runner (done) |
| 3. Debugger | #3 | L (10 tools, mode polling, manual smoke) | ProcessRunner not needed; DTE only |
| 4. Project mutation | #5 | M (6 tools + TFM edit + CPM awareness) | ProcessRunner (Phase 1) |
| 5. Notes + inquiry | #6, #7 | S | — |

Phases 1→2→3→4→5 is the recommended execution order (matches the assessment's leverage ranking);
Phase 5 can be slotted anywhere after Phase 1 if desired.

## Explicit non-goals (v1)

- No git commit/push/branch/merge tools (stay via `vs_run_command` + gate).
- No recursive object-graph expansion in the debugger (evaluate-on-demand instead).
- No Test Explorer extensibility API integration (vstest.console path already proven in M11).
- No classic (non-SDK) project mutation.
- No automatic .gitignore edits.

## Runtime-state notes (the two "right now" asks in the assessment)

- "No solution open" is a runtime state of the extension's VS instance, not a code gap — every tool
  already returns "No solution is open." honestly. New tools follow the same guard.
- Git IS present for this repo (Kaeo84/Kaeo-LLM-Proxy); `vs_git_status` will confirm per-solution at
  runtime via `rev-parse` rather than assuming.