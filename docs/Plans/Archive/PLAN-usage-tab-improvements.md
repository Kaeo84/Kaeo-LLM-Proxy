# Plan: Usage Tab — Constant-Height Graph + By Day Models/Users Toggle

**Repository:** `Kaeo84/Kaeo-LLM-Proxy` (C# / .NET 10)
**Date:** 2026-12-11
**Status:** Implemented (day view + per-user breakdown shipped with the dashboard sort/filter work; chart overflow fixed in app.css)

---

## 1. Problem Statement

Two UI improvements are requested for the **Usage** tab:

1. **Graph area scrolling** — The `#usage-chart` currently uses `overflow-x: auto` and sizes its SVG to the container width (or 320px minimum). When there are many buckets (e.g., a 366-day range), the chart overflows horizontally and scrolls inside its own box. The user wants the graph to always fit in with a **constant height** (no horizontal scroll), and the tab body of Usage to scroll if there is overflow.
2. **By Day table toggle** — The "By day" table currently shows a per-model breakdown when you click a day. The user wants to be able to toggle between **Models** (current behavior) and **Users** so they can see how many tokens a user used by day, or as it is now by Model.

---

## 2. Current State (verified)

### Graph area
- `index.html`: `<div id="usage-chart" class="usage-chart"></div>` (line ~155).
- `app.css`: `.usage-chart { overflow-x: auto; ... }` (line 609) and `.usage-chart svg { display: block; max-width: 100%; }` (line 617).
- `app.js`: `renderUsageChart(data)` (line ~2578) sizes the SVG to `width = Math.max($wrap.width() || 800, 320)` with `height = 260` and draws bars per bucket.
- The tab body (`body.dashboard .tab.active`) already scrolls vertically via `overflow-y: auto` (app.css line ~123), but the chart's `overflow-x: auto` creates a nested horizontal scrollbar.

### By Day table
- `index.html`: `<h2>By day</h2>` + `<div class="table-wrap"><table id="usage-day-table">...` (line ~165).
- `app.js`: `renderUsageDays(data)` (line ~2660) renders day rows with a caret that expands to show per-model breakdown (`d.models`).
- `DashboardEndpoints.Usage.cs`: `BuildDays(rows)` (line ~120) groups rows by Day and then by Model, returning `{ day, requests, promptTokens, completionTokens, totalTokens, models: [...] }`. It does **not** include per-user breakdown by day.
- The `byUser` data (from the same endpoint) groups rows by UserId across the whole range, but does not break down per day.

---

## 3. Proposed Fix

### Step 1 — Constant-height graph (no horizontal scroll)

**Files:** `src/Kaeo LLM Proxy Web/wwwroot/css/app.css`, `src/Kaeo LLM Proxy Web/wwwroot/js/app.js`

1. **CSS** (`app.css`): Remove `overflow-x: auto` from `.usage-chart` (line 609) so the chart never scrolls horizontally inside its box. Keep `max-width: 100%` on the SVG so it scales to fit.
2. **JS** (`app.js`, `renderUsageChart`): Change the SVG width to always equal the container width (no minimum 320px floor that forces overflow). The chart should fit within the available width and scale bars to fit — no horizontal scrollbar.
3. The tab body (`body.dashboard .tab.active`) already scrolls vertically via `overflow-y: auto`, so if the content is taller than the viewport (e.g., many days), the tab body scrolls — which is what the user wants.
4. Keep the `$(window).on('resize', ...)` handler that re-renders the chart on resize (it already exists at line ~2710).

**Result:** The graph always fits in with a constant height (260px), no horizontal scrollbar inside the chart box, and the tab body scrolls vertically when content overflows.

### Step 2 — By Day table: Models / Users toggle

**Files:** `src/Kaeo LLM Proxy Web/wwwroot/index.html`, `src/Kaeo LLM Proxy Web/wwwroot/js/app.js`, `src/Kaeo LLM Proxy Web/DashboardEndpoints.Usage.cs`

1. **Backend** (`DashboardEndpoints.Usage.cs`, `BuildDays`): Add a per-user breakdown to each day row. For each day, group rows by `UserId` and return a `users` array with `{ userId, name, requests, promptTokens, completionTokens, totalTokens }`. This mirrors the existing `byUser` shape but scoped per day.
   - The endpoint already has `userNames` (a dictionary of userId → name). Use it to resolve names; fall back to "Unattributed" for null userIds (consistent with the existing `byUser` logic).
2. **Frontend** (`index.html`): Add a toggle control near the "By day" heading — e.g., a `<select id="usage-day-view">` with options "Models" (default) and "Users".
3. **Frontend** (`app.js`):
   - Add `usageState.dayView = 'models'` (default) and a change handler for `#usage-day-view` that re-renders the By Day table.
   - Update `renderUsageDays(data)` to accept a view mode (`'models'` or `'users'`).
   - When view is `'models'` (default): keep the current behavior — click a day to expand per-model breakdown.
   - When view is `'users'`: click a day to expand per-user breakdown (using the new `users` array from the backend).
   - The expanded detail table should show either per-model or per-user rows depending on the toggle.
4. **CSS** (`app.css`): No new styles needed — reuse existing `usage-model-table` / `usage-day-detail` classes.

**Result:** The By Day table can be toggled between Models (current behavior) and Users, letting the user see how many tokens a user used by day.

---

## 4. What This Plan Does NOT Do

- No changes to the `/api/usage` endpoint's existing response shape (it already returns `buckets`, `days`, `byUser`, `totals`). The new `users` array is added to each day row — additive, non-breaking.
- No changes to the chart's data source or bucket logic — only its sizing/scroll behavior.
- No changes to the `byUser` table (it remains as-is).
- No commit until implementation is verified.

---

## 5. Validation Steps

1. Build the solution (`run_build`).
2. Run existing tests to verify no regressions.
3. Manually verify in the dashboard:
   - The graph fits without horizontal scrolling (constant height).
   - The tab body scrolls vertically when content overflows.
   - The By Day table toggle switches between Models and Users views.
