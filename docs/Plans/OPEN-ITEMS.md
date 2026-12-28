# Open Plan Items — review summary (20261227)

Every plan file in the repository (68 total) now lives in [Archive](Archive/). **Seven of them
still contain unfinished work**; this file is the single consolidated list for review. Each entry
states what remains, the current code reality, and what deciding it requires. Everything else in
Archive is verified complete against its own checkboxes and the shipped code.

## At a glance

| # | Plan (in `Archive/`) | State | What's left | Decision needed |
|---|---|---|---|---|
| 1 | `20261227-per-model-running-hours.md` | Not started | Whole feature (16 steps) | Build now, or park |
| 2 | `PLAN-endpoint-security.md` | Mostly done | W2 + P3 deferrals | Accept risk or close each gap |
| 3 | `PLAN-chat-playwright-teamcity.md` | Delivered except A.4 | Proposed chat test tranche | Build tests or drop the proposal |
| 4 | `20260905-implement-extension.md` | Superseded | Command-bar buttons; OpenAI upstream | Add buttons? start OpenAI? |
| 5 | `20260908-vs-settings-window-theming.md` | Code done | 2 user runtime checks | You verify in VS, then close |
| 6 | `20260914-extension-interaction-features.md` | Code done | 1 manual test pass | You verify, then close |
| 7 | `20260914-proxy-gui-feature-sync.md` | Partially done | Thinking-stats + Compliance tab | Build the GUI items or drop |

---

## 1. Per-model running hours — `20261227-per-model-running-hours.md` (not started)

Per-model time-window scheduling: `RunningHoursEnabled` / `Start` / `End` / `TimeZoneId` on
`ModelMapping`; chat requests outside the window are refused (motivated by Qwen Cloud off-peak
pricing). Design only — nothing implemented, 16 open steps. Key design points already settled in
the plan: the override is in-process runtime state only (no DB write), refusals must surface on
the dashboard alert bar (not just the log), and heartbeats/discovery are unaffected.

**Decision:** implement now (largest open item), or park it until the off-peak pricing matters.

## 2. Endpoint security deferrals — `PLAN-endpoint-security.md`

P1 and W1 from that plan are fixed and verified. Two items were deliberately deferred and are
tracked as "Still present" in `SECURITY-REVIEW.md`:

- **W2** — `GET /api/mappings/discovery` advertises capability `None`. It carries scan metadata
  only, no model data. Closing it means deciding what capabilities discovery should honestly
  report.
- **P3** — `/scalar` and the OpenAPI spec are served in the clear when enabled.
  `EnableApiExplorer` now defaults `false`, so the exposure only exists if an operator turns it
  on. Closing it means putting those routes behind auth.

**Decision:** accept both as documented risks, or greenlight small fixes for either/both.

## 3. Chat test tranche (A.4) — `PLAN-chat-playwright-teamcity.md`

Everything that plan delivered is shipped (chat security hardening, replier allowlist + default
channel, the Web Browsing module, and the TeamCity module beyond its planned phases). The one
unbuilt piece is **A.4**, a *proposed* test tranche that was never committed to:

- `ChatBridgeTests` — waiter matching (reply-to vs recency, the 5 s window, bot/self-authored
  messages ignored), per-channel cursor advance, backoff growth and cap, one failing channel not
  stopping the loop.
- `ChatRepositoryTests` — `ReplaceChannels` diff semantics (add/update/delete), blank
  `webhookUrl` keeps the stored value, settings round-trip.
- Provider send/poll tests against a stub `HttpMessageHandler` for Slack, Teams, Google Chat and
  Zoom (payload shape, auth header placement, id extraction, error mapping).
- `ChatToolsTests` — tool gating returns a clear refusal when disabled, database unavailable
  fails closed, truncation at `maxMessageChars`.

Today only `ChatSendModeTests.cs` and `ChatTestSendTests.cs` exist under
`src/Kaeo LLM Proxy.Tests/ChatInterface/`.

**Decision:** build the tranche (medium effort, real regression protection for the chat module),
or formally drop the proposal.

## 4. VS extension leftovers — `20260905-implement-extension.md` (superseded)

The extension long outgrew this plan; its "Remaining work" list was since delivered by later
plans (pkgdef generation, settings-window theming, stdio MCP transport, Interactive permission
dialog). Two items were never picked up:

- **Command-bar buttons** — register Agent/Ask/Plan in `Commands.vsct` and wire them to the tool
  window. `Commands.vsct` still carries only the "Kaeo Assistant" open-window button; the
  Agent/Mode/Model controls live inside the tool window UI.
- **OpenAI upstream support** — explicitly deferred by design ("not now"). The extension is
  Ollama-protocol only: `UpstreamClients.cs` already stubs `UpstreamKind.OpenAi` (and Anthropic),
  and `ToolWindowViewModel` refuses non-Ollama chat clients with a clear message.

**Decision:** add the command-bar buttons (small), and separately decide whether OpenAI upstream
support is wanted at all (larger; the stubs are ready for it).

## 5. Settings-window theming — `20260908-vs-settings-window-theming.md` (user verification)

All code steps are complete: themed `DialogWindow` root, themed implicit styles for
buttons/tabs/grid, owner-HWND modality, themed error popups, the `System.Text.Json` VSIX payload
fix, and the themed tab content area. What remains are two **user** runtime checks in the
experimental VS instance:

- Step 5 — first F5 pass: dark/light theme and live theme switch on the settings window.
- Step 10 — rebuild/reinstall pass: dark content area, no load-error popup.

**Decision:** run the two checks (instructions are in the plan); if both pass, the plan closes
with no code changes.

## 6. Extension interaction features — `20260914-extension-interaction-features.md` (manual test)

Steps 1–5 complete (transcript formatter labels for permission/redirect kinds, build + full test
suite green). Open step 6 is a manual pass:

- Interactive-mode approval card including the "Always" choice.
- Stopping mid-stream behaves correctly.
- A redirect issued mid-tool-loop lands in the next iteration.

**Decision:** run the manual pass; close the plan on success.

## 7. Proxy GUI feature-sync — `20260914-proxy-gui-feature-sync.md` (two GUI items)

Steps 1, 2 and 6 shipped (sanitizer/system-merge notes in the log detail view, the shared
thinking-source naming table, extension-traffic tagging in the request log). Step 3 (UpstreamKind
selector) is effectively covered by the existing Upstream Type combo in `ModelMappingDialog`.
Still open — both were deferred to Phase-B steps that have since landed, but the GUI work itself
was never done:

- **Dashboard "thinking delivered vs stripped" per-model stat** — B3 shipped the IR rewriter,
  but no such dashboard stat exists.
- **Compliance tab** — B6 shipped the spec-driven conformance harness, but the Web GUI has no
  results surface for it (no "compliance" anything in `wwwroot`); the plan envisioned
  spec-validated endpoints with pass/fail grouped per provider folder (openai/gemini/mistral/
  cohere).

**Decision:** build these two GUI surfaces, or drop them from the sync plan.

---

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

## Archive layout note

`Archive/` holds all 68 plans: the 61 verified-complete ones plus the 7 flagged above. The seven
incomplete plans keep their open checkboxes/status lines intact — nothing was edited to make
them look finished. `SECURITY-REVIEW.md` points at the archived paths for the two plans it
references.