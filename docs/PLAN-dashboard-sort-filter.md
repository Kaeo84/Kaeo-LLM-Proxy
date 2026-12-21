# Plan: Sortable Tables, Usage Row-Details, Models Filter, Reasoning-Effort Dialog

> **Status: IMPLEMENTED.** All work is in the web dashboard
> (`wwwroot/js/app.js`, `wwwroot/index.html`, `wwwroot/css/app.css`) plus one small backend
> addition in `DashboardEndpoints.Usage.cs` (per-user `models[]` breakdown, covered by
> `Usage_ByUser_IncludesPerModelBreakdown`). The Windows GUI is the reference for the
> reasoning-effort dialog behavior and is otherwise unchanged.

---

## 1. Scope (what you asked for)

1. **Column-title sorting (click header → asc, click again → desc)** on:
   - Dashboard tab: **Traffic**, **Heartbeat pings**, **SSE keep-alives** tables.
   - Usage tab: **Usage by User**, **By Day** (both the **Users** and **Models** breakdowns).
   - Models tab: the **mappings grid**.
2. **Usage by User expandable row-details** — click a user row to reveal that user's per-model usage.
3. **Usage: keep the existing filters and the current default sorts** (sorting is layered on top;
   the initial order must match today's server order).
4. **Models tab filter field** — one text box that filters rows by any value shown in the table.
5. **Add/Edit model dialog**: put **Allowed Effort Values before the Selected Effort value**, and make
   the **Selected Effort value a dropdown** populated from the allowed values (mirroring the Windows
   `ModelMappingDialog`).

---

## 2. Current state (file/line references)

All in `src/Kaeo LLM Proxy Web/wwwroot/js/app.js` unless noted.

| Area | Function | Line | Today |
|---|---|---|---|
| Traffic table | `renderTraffic` | 611 | Static `<thead>` built in JS; rows in server order (`traffic.sources`), no sort. |
| Heartbeat pings | `renderHeartbeats` | 666 (pings 694–714) | Sorted by `heartbeatSortDesc('lastPingUtc')` (newest first). |
| SSE keep-alives | `renderHeartbeats` | 717–728 | Sorted by `heartbeatSortDesc('lastKeepAliveUtc')`. |
| Usage by User | `renderUsageByUser` | 2894 | Rows in server order (`data.byUser`, already `totalTokens` desc). No expand. |
| By Day (main) | `renderUsageDays` | 2918 | Rows in server order (`data.days`, day asc). Already expandable (caret + detail row). |
| By Day breakdown | `renderUsageDays` inner | 2940–2970 | Inner model/user tables, server order (`totalTokens` desc). Not sortable. |
| Models grid | `loadMappings` | 1351 | Rows built straight from `mappingCache` (server order). Static `<thead>` in `index.html:249`. |
| Usage filters | `usageState` | 2729 | `{ period, group, model, user, dayView }` — must be preserved. |
| Reasoning effort (Web) | model dialog | 1771–1781 | Order: **value** (text) → priority → **allowed values** (text) → formats. Value is a free-text `<input>`. |
| Reasoning effort (Win) | `ModelMappingDialog.cs` | 1585–1593, 713–726 | Order: priority → **values** (row 2) → **selected** (row 3, editable combo). Combo repopulated from the values box via `PopulateReasoningEffortOptions()` on `TextChanged`. |

Backend usage shape (`DashboardEndpoints.Usage.cs`): `byUser[]` has no per-model breakdown today;
`days[].models[]` and `buckets[].byModel[]` do. `TokenUsageRow` carries `Day, UserId, Model, Requests,
PromptTokens, CompletionTokens, TotalTokens, CachedPromptTokens, ReasoningTokens, PromptTokensPerSecondSum/Samples`.

---

## 3. Shared design: a small sortable-table helper

Add one reusable helper near the top of `app.js` (after the existing `fmt`/`truncateText` helpers) so
every table sorts consistently and the code stays small.

```
// Per-table sort state lives in a module var so a poll re-render keeps the user's choice.
// makeSortable($thead, columns, onChange):
//   columns = [{ key, label, type: 'num'|'text'|'date'|'bool', get(row) }]
//   clicking a header sets {key, dir}; first click = the column's defaultDir, second toggles.
//   renders a caret (▲/▼) on the active column and calls onChange().
```

- **Sort state is stored per table** in module vars (e.g. `trafficSort`, `heartbeatPingSort`,
  `heartbeatKaSort`, `usageByUserSort`, `usageDaySort`, `mappingSort`) so the 3-second status poll and
  the heartbeat poll don't reset the user's sort.
- **Comparators**: `num` (numeric), `text` (`localeCompare`, case-insensitive), `date` (`Date.parse`),
  `bool` (false<true). Null/empty sorts last in both directions.
- **Default direction per column** so the *first* click matches intent (e.g. numeric columns start
  desc, text columns start asc).
- **Initial state = today's default order** (requirement 3): seed each sort var to the column +
  direction the server already returns, and render the caret accordingly, so nothing visibly changes
  until the user clicks.

---

## 4. Per-table changes

### 4a. Dashboard — Traffic (`renderTraffic`, 611)
- Convert the header cells to `makeSortable` columns: Source (text), Requests/Errors/Prompt/Completion/
  Total tokens/Avg ms/Avg C tok/s (num), Error % (num, computed).
- Keep the computed `Error %` as a sortable derived column (`get: row => requests>0 ? errors/requests : 0`).
- Default sort: preserve current order (server order) on first paint; sorting only changes on click.
- Store `trafficSort`; `renderTraffic` sorts a copy of `traffic.sources` before building rows.

### 4b. Dashboard — Heartbeat pings & SSE keep-alives (`renderHeartbeats`, 666)
- Pings columns: Model (text), Enabled (bool), Last status (text), Pings (num), Failures (num),
  Last ping (date), Last error (text).
- Keep-alives columns: Model (text), Enabled (bool), Keep-alives sent (num), Last keep-alive (date).
- **Default sorts preserved**: seed `heartbeatPingSort = {key:'lastPingUtc', dir:'desc'}` and
  `heartbeatKaSort = {key:'lastKeepAliveUtc', dir:'desc'}` (today's `heartbeatSortDesc`), so the first
  paint is identical; clicking a header takes over.
- Both tables share the same `rows` array but keep **independent** sort state.

### 4c. Usage — By User (`renderUsageByUser`, 2894)
- Sortable columns: User (text), Requests/Prompt/Completion/Total (num), Avg P tok/s (num), Cache hit
  (num — sort by the underlying ratio, display the %).
- **Default sort preserved**: `usageByUserSort = {key:'totalTokens', dir:'desc'}` (matches server).
- **Expandable row-details** (requirement 2): add a leading caret cell and a hidden detail row per
  user, mirroring the existing day-row pattern (2960–2975). The detail shows a per-model table for
  that user (Model, Requests, Prompt, Completion, Total, Cached prompt, Avg P tok/s, Cache hit,
  Reasoning) — same columns as the By-Day models breakdown.
  - **Backend**: extend `byUser` in `DashboardEndpoints.Usage.cs` (line 102) to add a `models`
	sub-list, grouping that user's rows by `Model` exactly like `BuildDays` does per day
	(`OrderByDescending(totalTokens)`). No new endpoint; the data is already in `rows`.
  - **Frontend**: render `u.models` in the detail row; click toggles `.hidden` + caret glyph.
  - The Share bar column stays; the caret column is added at the front (adjust `colspan`).

### 4d. Usage — By Day (`renderUsageDays`, 2918)
- **Main day rows** sortable: Day (date), Requests/Prompt/Completion/Total (num), Avg P tok/s (num),
  Cache hit (num). Default `{key:'day', dir:'asc'}` (matches server). Keep the existing expand.
- **Inner breakdown tables** (Models view and Users view) sortable too, with their own sort state:
  default `{key:'totalTokens', dir:'desc'}` (matches server). Because a detail table exists per
  expanded day, keep the sort state keyed by view mode (one `usageDayModelSort`, one
  `usageDayUserSort`) and re-apply on re-render. *(If you'd rather keep the inner tables simple, this
  is the one piece to drop — flagged in §8.)*
- **Filters untouched**: `#usage-period`, `#usage-group`, `#usage-model`, `#usage-user`,
  `#usage-day-view` all keep working; sorting is purely client-side on the returned data.

### 4e. Models grid (`loadMappings`, 1351 + `index.html:249`)
- Make the 8 static headers sortable (add `data-key`/class in `index.html`, wire in JS):
  Enabled (bool), Proxy name (text), Upstream model (text), Instruction set (text), Type (text),
  Credential (text), Hidden (bool), Auto (text/bool). Default: preserve current server order.
- **Filter field**: add a `<input id="mapping-filter">` to the Models toolbar (`index.html:240` area).
  On input, filter `mappingCache` by a case-insensitive substring match against the **displayed**
  values of every column (proxy name, upstream model, instruction set, type, credential, enabled,
  hidden, auto). Empty filter = all rows.
- Refactor `loadMappings` to store `mappingCache` then call a new `renderMappingRows()` that applies
  **filter → sort → build rows**. Selection/toolbar behavior (`selectMapping`, `updateMappingButtons`)
  stays keyed on `data-id`, so it survives filtering/sorting.

---

## 5. Add/Edit model dialog — reasoning effort (app.js 1771–1781)

Mirror the Windows `ModelMappingDialog` (values before selected; selected is a dropdown of the values):

1. **Reorder** the thinking/reasoning fields to: Reasoning effort **priority** → **Allowed effort
   values** (comma-separated text) → **Selected effort value** (dropdown) → wire formats. (This matches
   the Windows row order 1585–1593; today's Web order puts the selected value first.)
2. **Selected effort value → `<select>`** whose options are the parsed allowed values (dedup,
   case-insensitive), plus a leading empty option ("— none —"). Rebuild it whenever the allowed-values
   box changes (mirror `PopulateReasoningEffortOptions`), preserving the current selection; if the
   stored value isn't in the list, add it as an extra option so it isn't silently lost.
3. **Enable/disable parity**: Windows enables the values box + selected combo only when priority is
   "Proxy value wins" (`UpdateReasoningEffortControlStates`, 728). The Web dialog currently leaves them
   always enabled — recommend matching Windows (disable when priority ≠ Proxy) for consistency.
   *(Confirm — see §8.)*
4. Save path (1939–1941) is unchanged: `reasoningEffort` = selected value (or null),
   `reasoningEffortValues` = parsed list.

---

## 6. CSS (`wwwroot/css/app.css`)

- `.sortable` header cursor + a caret span; `.sort-asc`/`.sort-desc` indicator.
- Reuse the existing `.usage-caret` / `.usage-day-detail` / `.open` styles for the new Usage-by-user
  expand (it's the same pattern), so minimal new CSS.
- Style `#mapping-filter` like the other toolbar inputs.

---

## 7. Testing

- **Backend**: extend the usage tests (e.g. `Usage_Admin_ScopesByUser_FiltersByModel_AndBucketsByMonth`)
  to assert `byUser[].models[]` is present, correctly grouped, and `totalTokens` desc.
- **Frontend**: the repo has JS-behavior tests via the Web project (e.g. `UsageUi_RendersPromptSpeedFromTheUsageApi`).
  Add/extend a test that the usage response carries the per-user model breakdown the UI reads.
  Sorting/filtering is client-side; verify manually in the browser (no JS unit harness for DOM here).
- Build the Web project; run the usage + dashboard test classes.

---

## 8. Open questions / decisions

1. **By-Day inner breakdown tables sortable?** The main ask reads as "By Day Users and Models both."
   I've planned sortable inner tables (4d). OK to include, or keep inner tables as-is and only sort
   the main day rows?
2. **Reasoning-effort enable/disable parity** with Windows (disable values+selected unless priority =
   Proxy)? Recommended yes for consistency, but it's a behavior change — confirm.
3. **Selected-effort dropdown**: pure `<select>` (strict list) vs. editable combo like Windows
   (`DropDownStyle.DropDown` allows typing a value not in the list). I've planned a `<select>` that
   also carries the current value; say if you want free typing too.
4. **Traffic default sort**: today it's server order (Proxy/MCP/Non-proxied/Web). Keep that as the
   initial state, or default to Requests desc?

---

## 9. Suggested build order

1. Shared `makeSortable` helper + CSS.
2. Dashboard tables (Traffic, pings, keep-alives) — self-contained, low risk.
3. Models grid sortable + filter.
4. Usage by-user + by-day sorting (preserve filters/defaults).
5. Backend `byUser[].models[]` + Usage-by-user expandable details.
6. Reasoning-effort dialog reorder + dropdown.
