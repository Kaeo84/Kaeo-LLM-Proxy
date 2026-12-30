# Plan: Decision Model + Flow-Presented Models

Status: proposed
Scope: host (Core, Services, Web, WinForms) + optional Code Vector Store module contribution

## Goal

Let an operator pick a **Decision model** (a small, fast, deterministic model — e.g. an ANE-resident
model serving `max_tokens=1` verdicts) and define one or more **Flows**: composite models that the
proxy advertises on `/v1/models` / `/api/tags` like any other mapping, but which route each request
through a four-stage pipeline of cheap decision gates instead of always hitting the heavy model.

```
client ──> flow model "code-fast"
			 │
   Stage 1  Hybrid code search + rerank (CPU/SQLite)      ─ Gate 1: score >= 0.45
   Stage 2  Pre-flight complexity check (Decision model)  ─ Gate 2: ROUTE_FAST | ROUTE_STRONG
   Stage 3  Fast primary generation (stream + buffer)
   Stage 4  Post-response verification (Decision model)   ─ Gate 3: PASS | FAIL
			 └── FAIL → silent second pass on Strong model, or [Verification Warning] banner
```

## Current-state anchors

- Model exposure: `OllamaProxyHandler.Discovery.cs` serves `/v1/models`, `/api/tags`,
  `/v1/models/{id}` from the local mapping table; `ModelMapping` (AppSettings.cs) already carries
  `Hidden`, `Capabilities`, per-mapping toggles.
- Routing/streaming: `OllamaProxyHandler` + partials (`Passthrough`, `ApiTranslation`,
  `OllamaApi`, `Compaction`) already translate OpenAI/Anthropic/Ollama shapes and stream SSE back.
- Precedent for "pick another mapping by id": `AppSettings.ContextSummarizeModelId` (compaction
  target) — stable across renames, resolved via `FindModelMapping`.
- Modules are stand-alone plugins; `ModuleContext` (Core/Modules/ModuleContext.cs) today exposes
  Database/Secrets/Host/ActivityLog/DataDirectory only — no service contribution channel yet.
- Code search: Code Vector Store module owns the sqlite-vec + FTS5 store
  (`Core/CodeVectorDatabase.cs`).

## Design

### 1. Decision model selection (settings)

New `DecisionFlowSettings` block on `AppSettings`, mirroring the compaction-target pattern:

- `DecisionModelId` (int?) + `DecisionModelName` (string?, denormalized for UI) — the mapping used
  for all verdict calls (Gate 2 + Gate 3, optional Check A). Resolved by id, same as
  `ContextSummarizeModelId`.
- `DecisionMaxTokens` = 1, `DecisionTemperature` = 0, `DecisionWindowTokens` = 1024 (fixed
  verification window; prompt is truncated head-first to fit).
- `RerankThreshold` = 0.45 (Gate 1), `RerankTopK` = 30, `RerankKeep` = 8.
- `VerificationAction` enum: `SilentRetry` | `WarnBanner` | `Off`.
- Global `EnableDecisionFlows` master switch (default false → host behaves exactly as today).

### 2. Flow definition — "flow" mappings

Extend `ModelMapping` with an optional flow payload (new `FlowModelMapping` sub-object, null for
plain mappings so existing rows/settings JSON are untouched):

- `Flow.FastModelId` — Stage 3 primary (e.g. Qwen3.8-Flash-Next mapping).
- `Flow.StrongModelId` — Stage 2 escalation target and Stage 4 retry target (e.g. Nemotron).
- `Flow.CodeSearch` — bool, enable Stage 1 for this flow.
- `Flow.Preflight` / `Flow.Verify` — bool per gate, so an operator can run Stage 3 alone.

Presentation: a flow mapping is a normal row in the mapping table, so it appears on `/v1/models`,
`/api/tags`, `/v1/models/{id}` with its own `ProxyName`, `Capabilities`, and Hidden flag — clients
just see another model. No new discovery endpoint. `GET /v1/models/{id}` additionally reports
`kaeo.flow: { fast, strong, gates }` metadata so tooling can introspect it.

### 3. Pipeline execution (Services)

New `Services/DecisionFlows/` area:

- `IDecisionModelClient` — one chat call with `max_tokens=1, temperature=0`, strict system prompt,
  parses the single verdict token (`ROUTE_FAST`/`ROUTE_STRONG`, `PASS`/`FAIL`,
  `SUFFICIENT`/`EXPAND`); any parse failure, timeout, or upstream error degrades to the safe
  default (Route: Fast; Verify: PASS) and is logged — a broken decision model must never fail the
  request.
- `ICodeContextProvider` (Core interface) — `Task<IReadOnlyList<CodeChunk>> SearchAsync(query, topK, ct)`.
  Host calls it only when `Flow.CodeSearch` is on and an implementation is registered.
  **Module contribution:** extend `ModuleContext` with a `Services` bag
  (`RegisterService<T>()` / `TryGetService<T>()`); the Code Vector Store module registers an
  `CodeVectorContextProvider` implementing `ICodeContextProvider` (sqlite-vec KNN + FTS5 keyword,
  fused, top 20–30). Host keeps zero knowledge of the module — no provider registered means Stage 1
  is skipped silently.
- Rerank: Stage 1b runs `[prompt + chunk]` pairs through the reranker (same upstream as decision
  model, or its own `RerankModelId`; bge-reranker-v2-m3 / Qwen3-Reranker-0.6B shape). Gate 1 drops
  < 0.45; zero survivors ⇒ no RAG injection at all.
- `DecisionFlowRunner` — orchestrates the four stages inside the existing chat-completions path
  (hooked in `OllamaProxyHandler` right after model resolution, before passthrough):
  1. Stage 1 (optional): search + rerank + Gate 1; surviving chunks injected as a system/context
	 block.
  2. Stage 2: compact prompt summary + retrieved-file count/types → decision model →
	 ROUTE_STRONG goes straight to `StrongModelId`; otherwise Fast.
  3. Stage 3: stream the chosen model's SSE to the client unchanged (reuse existing streaming and
	 keep-alive machinery) while buffering prompt + injected context + full assistant text in
	 memory (bounded by `DecisionWindowTokens`).
  4. Stage 4: verification prompt (query + top reranked chunks + draft) → decision model.
	 FAIL + `SilentRetry`: run Strong model with draft + fix instructions and stream the retry as
	 a continuation (or replace, per `VerificationAction`); FAIL + `WarnBanner`: append
	 `[Verification Warning: Possible incomplete code—retrying on Nemotron...]` into the stream.
- Checkpoints A/B live in the same runner: Check A (retrieval sufficiency, optional, only when
  Stage 1 ran) may trigger one broader search before Gate 1; Check B is the core Gate 3 prompt.

### 4. Strict verdict prompts (fixed constants, not operator text)

- Gate 2 system prompt: classify multi-file refactor / architectural design → `ROUTE_STRONG`,
  else `ROUTE_FAST`. Single token output.
- Check B system prompt: flag `// TODO` / `// rest of code here` placeholders, invented
  methods/types absent from provided context, repetition loops, unclosed code blocks →
  `PASS`/`FAIL`. Single token output, temperature 0, 1024-token window.

### 5. UI

- **Web Settings** (new "Decision Flows" group): master switch, decision-model picker (dropdown of
  mappings, reusing the compaction-target picker), thresholds, verification action.
- **Model Mapping dialog (WinForms) + Web mappings UI**: per-mapping "Flow" section — fast/strong
  pickers, gate toggles, code-search toggle. Flow rows get a distinct badge in the mapping list.
- **Dashboard**: request log rows for flow requests gain a `flow` column/tooltip showing
  gate verdicts (route, chunks kept/dropped, verify result, retry taken) so the operator can see
  why a request escalated.

### 6. Observability & failure behavior

- Every gate writes to the request log (existing log row extended, not a new table):
  `gate2=ROUTE_FAST, gate1=12/30 kept, gate3=FAIL→retry(strong)`.
- Decision-model calls are logged as child entries with latency (target sub-100ms visible).
- All gates fail-open (see §3); a disabled/missing decision model downgrades the flow to
  "stream the fast model, no verification" with a warning in the log, never a 5xx.

## Phases

1. **Settings + flow mapping model** — `DecisionFlowSettings`, `FlowModelMapping` on
   `ModelMapping`, persistence, clone/round-trip tests. No behavior change.
2. **Decision client + prompts** — `IDecisionModelClient`, verdict parsing, fail-open defaults,
   unit tests with a stub upstream.
3. **Runner + handler hook** — `DecisionFlowRunner` stages 2–4 (no RAG yet), wired into
   `OllamaProxyHandler` after model resolution; E2E tests with fake fast/strong/decision upstreams
   covering: route-strong, stream+buffer, PASS, FAIL-silent-retry, FAIL-banner, decision-model-down.
4. **Module contribution channel** — `ModuleContext.Services`, `ICodeContextProvider`,
   Code Vector Store provider (sqlite-vec + FTS5 fusion), rerank + Gate 1; tests for
   threshold-drop, zero-survivors skip, no-provider skip.
5. **UI** — Web settings group, mapping dialog flow section, discovery metadata, dashboard log
   columns.
6. **Docs** — README flow section, help.js entry, module packaging note for the new service hook.

## Risks / open questions

- Stage 4 replacement-vs-append streaming: appending a retry mid-SSE is visible to clients that
  already rendered the draft; `SilentRetry` should buffer-and-swap only when the client hasn't
  consumed frames yet, else append. Decide per client capability flag during implementation.
- Reranker transport: assume OpenAI-compatible `/v1/score`-style or chat-logprob endpoint on the
  same upstream as the decision model; confirm against the operator's reranker server before
  Phase 4.
- Check A ("EXPAND" → broader search) adds latency; keep it off by default.