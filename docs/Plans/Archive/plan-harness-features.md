# Plan: Harness feature coverage — close the gaps

Audit date: 2026-11-22. Scope: the VS extension agent harness (`src\Kaeo VS Extension`),
with the proxy/modules as supporting infrastructure. Every "covered" claim below was
verified against current source, not prior reports.

User constraints:
- Core features are the priority.
- Advanced features: **keep current behavior; add toggles** to turn new behavior on/off.
- Honest-or-nothing (M11): every tool reports what it actually did; no silent substitutes.

## Coverage matrix (verified)

### Core features

| Feature | Status | Evidence |
|---|---|---|
| Context assembly & retrieval | ✅ mostly | `InstructionFileLoader` (settings entries + `.kaeo-instructions.md`), recent-notes injection in `AgentRuntime.LoadInstructionFilesAsync`, `vs_find_symbol` (Roslyn), Code Vector Store semantic search (MCP), file/project enumeration. Gap: no auto-detection of `AGENTS.md` / `.cursorrules` / `copilot-instructions.md` conventions (manual entries only). |
| Tool orchestration & MCP | ✅ | 40+ built-in `vs_*` tools (file/line edits, search, shell, build, tests, debugger, git, project mutation, notes); `McpServerManager` http+stdio client; per-agent tool scoping (`BuiltinAgents`). |
| ReAct / execution loop | ✅ | `AgentRuntime.RunTurnAsync`: streaming, tool-call parse/execute/feedback, configurable `MaxToolIterations` (50), AutoPilot continuation budget, mid-run steering (`DrainRedirects`), partial-text retention on stream failure. |
| Context window management | ⚠️ partial | Token estimate + context meter (`UpdateContextBar`), manual compaction (`CompactAsync`, tool-less + permission-denied), shell/git output truncation. **Gaps:** (a) `MessageContentChars` counts only `TextContent` — tool-call args and tool results are invisible to the meter (tool-heavy turns under-counted); (b) compaction is manual-only, no threshold trigger; (c) single-shot summary, no hierarchical/map-reduce; (d) compaction uses the current model, not a fast/small one. |
| HITL guardrails | ⚠️ partial | Interactive/Bypass/AutoPilot modes, permission cards, per-tool "always allow", workspace confinement (S1), SSH guarded policy. **Gap:** no risk-tier defaults — Interactive prompts for read-only tools too unless manually always-allowed. |
| Checkpointing & rollbacks | ⚠️ partial | `vs_git_revert` (tracked-modified files, from index, diffstat reported) + git status/diff/log. **Gap:** no automatic per-turn snapshots; no one-shot "undo the agent's last turn" across many files incl. newly created ones. **The user's read is correct — this is the main missing core feature.** |

### High-value features

| Feature | Status | Evidence / gap |
|---|---|---|
| AST-aware editing & patching | ⚠️ partial | Roslyn symbol nav + `LineEditor` (staleness guards, atomic bottom-up batches, BOM/EOL preservation). No syntax validation before write; no AST-level method swap. |
| Auto-LSP / compiler feedback | ⚠️ partial | `vs_get_diagnostics` / `vs_get_errors` exist but are manual; nothing runs after an edit automatically. |
| Sandbox execution | ❌ missing | `vs_run_command` runs on the host behind the permission gate. Windows/VS context makes container sandboxes heavy — see Q1. |
| Hierarchical / map-reduce summarization | ❌ missing | Single-shot compaction only. |
| Persistent episodic memory | ✅ mostly | `.kaeo/notes.md` + auto compaction notes + prompt injection; Code Vector Store for semantic memory. Optional gap: automatic "lessons learned" extraction. |
| Sub-agent delegation (context isolation) | ❌ missing | Agent profiles exist (Agent/Ask/Plan/Performance) but no isolated-context spawning; all runs share one history. |
| Multi-model tiered routing | ⚠️ partial | Per-agent `DefaultModel`, proxy model mapping/translation. No complexity-based routing; compaction uses the current model. |
| Deterministic replay & trajectory logging | ⚠️ partial | `DebugLog` ring buffer (debugger-gated except errors) + transcript UI. No structured per-turn trace (prompt/tools/latency/tokens) persisted for replay. |
| Doom-loop detection | ❌ missing | Iteration cap only; identical failing calls repeat until the cap. |

---

## Ground rules (same as the built-in-tool-gap plan)

1. Testable logic in `Kaeo LLM Proxy VS Extension.Core` (netstandard2.0, unit-tested);
   DTE/COM/process plumbing in the extension project.
2. net48 constraints: no `WaitForExitAsync`, no `string.Contains(StringComparison)`,
   no `SocketsHttpHandler`; reuse `ProcessRunner`.
3. Every mutating tool goes through the mode permission gate; new behaviors ship behind
   settings toggles that preserve today's behavior when off.
4. IOException-tolerant file access (AllowMultipleInstances rule); BOM/EOL preservation.
5. Each phase: build clean (0/0) + test suite green + commit.

---

## Phase A — Checkpointing & rollbacks (CORE, top priority)

**Design: shadow-git snapshots stored OUTSIDE the repo** (`%LOCALAPPDATA%\Kaeo\Checkpoints\<repo-root-hash>\`),
so the user's real git index/HEAD/status are never touched and no `.gitignore` edits are needed.

- Engine `VS Extension.Core\CheckpointEngine.cs` (unit-tested with temp dirs + real git):
  - `git --git-dir=<shadow> --work-tree=<repoRoot>` with `info/exclude` for
	`.git/`, `.vs/`, `bin/`, `obj/`, `node_modules/`, `.kaeo/` (configurable additions).
  - `CreateAsync(label)`: `add -A` + `commit` (shadow index persists → only changed files re-hash;
	fast after the first snapshot). Returns `{ id, timestamp, label, fileCount }`.
  - `ListAsync()`: newest-first, capped retention (default 20, pruned).
  - `DiffAsync(id)`: `diff --stat <id>` vs current worktree.
  - `RollbackAsync(id, deleteNewFiles)`: restore files present in the snapshot
	(`checkout <id> -- <paths>`); files created AFTER the snapshot are **listed, not deleted**,
	unless `deleteNewFiles: true` is explicitly passed. Always reports what changed.
- Auto-checkpoint: `AgentRuntime` creates a snapshot at turn start when the agent has mutating
  tools and the toggle is on. **Toggle: `AutoCheckpoint` (default ON** — it's the safety net the
  user asked for; off = today's behavior). Failures degrade gracefully (log + continue, never
  block the turn) and are reported honestly in the turn status.
- Tools: `vs_checkpoint_create {label?}`, `vs_checkpoint_list`, `vs_checkpoint_diff {id}`,
  `vs_checkpoint_rollback {id, deleteNewFiles?}` (**gated**; Interactive shows the diffstat card).
- Safety: worktree confined to the solution root; rollback never touches the real `.git`;
  shadow store keyed by repo root so multiple solutions don't collide.

**Verification:** engine unit tests (create/list/diff/rollback, new-file handling, exclude rules,
retention pruning); live smoke on this repo (edit → rollback → confirm restored); build clean.

## Phase B — Context-management hardening (CORE partial gaps)

1. **B1 token-meter accuracy (bug fix, no toggle):** `MessageContentChars` must also count
   `FunctionCallContent` arguments (serialized) and `FunctionResultContent` results. Today a
   20 KB git diff costs ~5 K tokens that the meter never shows. Unit-test the estimator.
2. **B2 auto-compaction (toggle `AutoCompact`, default OFF; threshold setting, default 85%):**
   after `UpdateContextBar`, if `ContextPercent >= threshold` and not busy, run the existing
   tool-less `CompactAsync` path; explicit status line; never interrupts a running turn
   (queues for the next boundary). AutoPilot-safe (compaction already denies tools).
3. **B3 generic tool-result cap (toggle `CapToolResults`, default OFF):** in `AgentRuntime`,
   results above N chars (default 30 K) are truncated with an explicit
   `"[output truncated: X of Y chars — re-run with narrower scope]"` note. Per-tool truncation
   (git/shell) stays as-is; this is the backstop for MCP tools that return megabytes.

**Verification:** estimator unit tests; manual threshold smoke with a small-context model; build clean.

## Phase C — HITL risk tiers (CORE partial gap)

- Static classification of built-in tools: read-only (get/list/find/status/diff/log/notes-read…)
  vs mutating (edit/create/delete/run/build/test/debug-start/evaluate/revert/rollback/package…).
  MCP tools default to **mutating** (unknown surface = ask).
- **Toggle `AutoApproveReadOnly` (default OFF = today's behavior):** when ON, Interactive mode
  auto-approves read-only tools; mutating tools still show cards. "Always allow" still works.
- Classification lives in `VS Extension.Core` (unit-tested: every built-in tool name is classified;
  unknown names fall to mutating).

## Phase D — Advanced features, toggle-gated (independent, quick wins first)

| # | Feature | Toggle (default) | Shape |
|---|---|---|---|
| D1 | Doom-loop detection | `DoomLoopGuard` (**ON**) | In `AgentRuntime`: hash (name + canonical args); 3 consecutive identical calls whose results were errors/denied → inject a strategy-change system note once; 5 → stop the turn and ask the user (Interactive card / AutoPilot status). Only fires on pathological repetition, so ON preserves normal behavior. |
| D2 | Post-edit syntax feedback | `PostEditSyntaxCheck` (OFF) | After a successful C# edit via `VsEditTools`, Roslyn `CSharpSyntaxTree.ParseText` (cheap, in-proc) → append syntax errors to the tool result so the model sees them before claiming done. Semantic diagnostics stay manual (`vs_get_diagnostics`). |
| D3 | Trajectory logging | `TrajectoryLog` (OFF) | JSONL per turn in `.kaeo/traces/` (gitignore-suggested, not auto-edited): timestamp, model, mode, iteration, tool name + args hash + ok/denied + result chars, latency ms, token estimate. Bounded rotation (e.g. 10 MB). Replay viewer is a later phase. |
| D4 | Compaction model selection | setting `CompactionModel` (empty = current) | `CompactAsync` resolves the named model/connection when set; falls back to current with an honest note if unavailable. Enables fast/small-model compaction. |
| D5 | AGENTS.md / .cursorrules auto-detection | `DetectConventionFiles` (**ON**) | At instruction load, probe solution root for `AGENTS.md`, `.cursorrules`, `.github/copilot-instructions.md`; append existing ones after configured entries (dedup by path). Additive context only; off = today. |
| D6 | Hierarchical compaction | `HierarchicalCompaction` (OFF) | Chunk history into ~8 K-token blocks → summarize each (tool-less) → merge summaries into the final state block. Keeps early architectural decisions that single-shot drops. Uses D4's model when set. |
| D7 | Sub-agent delegation | `SubAgents` (OFF) | `vs_delegate {agent?, task, tools?}`: nested `AgentRuntime.RunTurnAsync` with FRESH history (system prompt + task only), parent sees only the final result string. Permission mode inherited; iteration budget separate (default 25). Depth cap 1 (no nested delegation) for v1. |

Larger / deferred (need user input — see questions):
- **Sandbox execution** (Q1): Windows options are Windows Sandbox (separate OS, heavy),
  restricted-token/job-object process isolation (partial), or status quo (host + permission gate).
- **AST-aware method swap** (Q2): Roslyn-based `vs_replace_method` / using-directive surgery.
  Line editor + staleness guards already cover most cases; D2 gives the syntax safety net cheaply.
- **Complexity-based model routing** (Q3): proxy already maps/routes models and agents have
  `DefaultModel`; automatic per-task routing is speculative — define the policy first.

## Ordering & effort

| Phase | Closes | Size | Depends on |
|---|---|---|---|
| A. Checkpoints/rollback | core gap | L (engine + 4 tools + auto-hook + tests) | ProcessRunner (exists) |
| B. Context hardening | core partial | S–M (estimator fix + 2 toggles) | — |
| C. Risk tiers | core partial | S (classification + toggle) | — |
| D1–D5 | advanced quick wins | S each | B1 for D3 token fields |
| D6–D7 | advanced larger | M–L | D4 for D6; AgentRuntime for D7 |

Recommended execution: A → B → C → D1 → D2 → D3 → D4 → D5 → D6 → D7, committing per phase.

## Decisions (user, 2026-11-22)

- **Q1 → cross-platform:** the harness must expand to Linux and (very soon) Apple Silicon macOS.
  Windows-oriented solutions are NOT preferred. Consequences:
  - All new engine logic stays in `Kaeo LLM Proxy VS Extension.Core` (netstandard2.0) — no
    Windows-only APIs; git CLI via an injectable process runner; storage via
    `Environment.SpecialFolder.LocalApplicationData` (maps to XDG on Linux/macOS);
    `Path.Combine` / `Path.DirectorySeparatorChar` everywhere.
  - Sandbox direction = optional Podman/Docker container execution (cross-platform), NOT Windows
    Sandbox / job objects. Deferred to a later phase; host + permission gate remains the default.
- **Q2 → AST editing: YES, build it.** Roslyn is cross-platform. Provide BOTH modes with a choice:
  line-edit (existing) and AST-aware (new), selectable per call and via a config default.
  AST mode doubles as a workaround when RPC/line-based editing misbehaves.
- **Q3 → routing: DEFERRED.** User is evaluating new decision models first. Keep manual per-agent
  `DefaultModel` + proxy mapping; no automatic routing work now.
- **Q4 → defaults approved, but ALL toggles/thresholds live in config** (`ExtensionSettingsStore`
  Defaults, JSONC, editable in the Settings window) — never hard-coded behavior. Code constants
  exist only as fallbacks when config is absent.

## Phase E — AST-aware editing (promoted from question; cross-platform)

- Engine `VS Extension.Core\AstEditor.cs` on Roslyn (`Microsoft.CodeAnalysis.CSharp`, netstandard2.0):
  parse → locate member by signature (type + method name + param list, or symbol path) → replace
  body/member with new code → validate the resulting tree parses cleanly → format with trivia
  preservation → single atomic write (BOM/EOL preserved via existing FileTextIo conventions).
- Tools: `vs_ast_replace_method {filePath, type, method, newCode}`,
  `vs_ast_replace_member` (properties/fields), `vs_ast_add_using`. All gated (mutating).
- Mode choice: `vs_edit_lines` gains nothing; new AST tools are separate. Config
  `Defaults.EditMode` = `line` | `ast` | `auto` (auto = prefer AST for C# member swaps, fall back
  to line edits with an honest note). Per-call `mode` override on a unified `vs_edit` facade if
  the surface stays small; otherwise the model picks the tool and the config default is guidance
  injected into the system prompt.
- Honesty: if the member isn't found or the replacement doesn't parse, refuse with the parse
  errors — never write broken code silently.
- Unit tests: method/property replacement, trivia/formatting preservation, multi-type files,
  not-found refusal, invalid-replacement refusal, CRLF/LF/BOM preservation.

## Execution progress (all planned phases complete)

| Phase | Commit | Notes |
|---|---|---|
| A — Checkpointing & rollbacks | `4f7e74b` | Core `CheckpointEngine` (shadow git outside the repo), 4 `vs_checkpoint_*` tools, auto-checkpoint hook, harness toggles in Defaults. |
| B/C/D1/D5 — context hardening, risk tiers, doom-loop, conventions | `32de938` | `DoomLoopDetector`, `ToolRisk` read-only tier, AGENTS.md/.cursorrules/CLAUDE.md detection. |
| E + D2 — AST editing + post-edit syntax check | `c10cf33` | Roslyn 5.12 pinned in Core; `AstEditor`, `SyntaxCheck`, 3 `vs_ast_*` tools, `Defaults.EditMode` guidance; VSIX ships no Roslyn DLLs (devenv redirects supply them). |
| D3 — trajectory logging | `9ffa1da` | Core `TrajectoryLog` (JSONL under `.kaeo/traces`), model/tool records with latency; `Defaults.TrajectoryLog` off. |
| D4 — compaction model | `fe61259` | Core `CompactionModelSelector`; honest fallback notice; `Defaults.CompactionModel`. |
| D6 — hierarchical compaction | `92b0205` | Core `HierarchicalCompactor` (map-reduce, delegate-injected); `Defaults.HierarchicalCompaction` off. |
| D7 — sub-agent delegation | (this commit) | Core `SubAgentPolicy` (validate + tool scoping, depth cap 1, budget 25); extension `VsDelegateTools` + `SubAgentContext` (AsyncLocal); `vs_delegate {task, agent?, tools?}`; `Defaults.SubAgents` off, `Defaults.SubAgentBudget` config-first. Nested run: fresh history, inherited permission mode/handler (AutoPilot→Bypass: approve-all without auto-continue), parent tool scope ceiling, vs_delegate always excluded. |

Suite after D7: 1009 passed / 1 skipped / 1010 total; extension build 0 warnings / 0 errors.

Deferred (user): sandbox execution (Podman/Docker direction, later phase), multi-model routing
(evaluating decision models). Perf-report Q1–Q3 still await user answers — not implemented.