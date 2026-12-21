# Plan: Add "Requests Read-Only" role

> **Status: implemented.** New capabilities are `BrowseLogs = 1 << 13` and
> `BrowseStreams = 1 << 14` (the `1 << 9` / `1 << 10` slots below were already
> taken by `ViewModels` / `ViewOwnModels`). See commits for the exact diffs.

## Goal

Add a new dashboard role, **Requests Read-Only**, that lets its holders:

- **See the full dataset** in the Requests table (every row, all columns — not just their own).
- **See the full Live Streams list** (every live + recent stream).
- **Open the details modal only for rows/streams that are theirs**
  (requests.user_id == their user id, and the equivalent for streams).
- **Not** touch System Logs, User/Model/Registration management, or
  clear-history (those stay Admin-only, unchanged).

Admin behavior is unchanged: Admins still see the full dataset and can open
details on every row and stream.

## Current behavior (the things we are changing)

Today the dashboard collapses two distinct concepts into a single boolean,
DashboardAuth.IsAdmin(context):

1. **List visibility** — /api/logs returns all rows for Admin, only the
   caller's own rows for everyone else. /api/streams is entirely Admin-only
   (both list and detail).
2. **Detail visibility** — /api/logs/detail returns the full record for Admin,
   a 404 for anyone whose row is not theirs. /api/streams/detail is Admin-only.

So a non-Admin today sees only their own request rows and can only open their
own details, and cannot see streams at all. The new role needs to decouple
list from detail for both requests and streams: list = full dataset,
detail = own-only (unless Admin).

Key files:

- src\Kaeo LLM Proxy Core\Models\DashboardRoles.cs — role vocabulary + capability [Flags] enum.
- src\Kaeo LLM Proxy Web\DashboardAuth.cs — middleware gate, RequiredCapability(), IsAdmin().
- src\Kaeo LLM Proxy Web\DashboardEndpoints.cs — MapLogs (/api/logs list + /api/logs/detail).
- src\Kaeo LLM Proxy Web\DashboardEndpoints.Observability.cs — /api/streams, /api/streams/detail, /api/streams/clear-history.
- src\Kaeo LLM Proxy Web\wwwroot\js\app.js — logRow/logDetail, renderStreams/openStreamDetail, TAB_CAPABILITY.
- src\Kaeo LLM Proxy Core\Models\RequestLog.cs — UserId (owner), Requestor (display name).
- src\Kaeo LLM Proxy Infrastructure\Data\AppDatabase.cs — QueryPage / QueryRecent (list), ReadRequestLogDetail (detail).

## Design decision: two new capability bits, not just ViewLogs

A plain ViewLogs capability is not enough, because today ViewLogs means
"list = Admin-only-else-self" — the list/detail split is hard-coded to
IsAdmin. We need bits that grant list visibility of all rows without
granting detail visibility.

Proposed new capabilities (DashboardCapability [Flags] enum):

- BrowseLogs (1 << 13) — "the Requests list shows the full dataset."
- BrowseStreams (1 << 14) — "the Live Streams list shows the full dataset."

Detail visibility for both stays exactly as it is today for non-owners: Admin
or row/stream owner, else 404.

Alternative considered: a single BrowseAll bit covering both lists. Rejected
— the two lists live in different endpoints and tabs, and separate bits keep
each resource's visibility independently assignable in future.

## Changes

### 1. Capabilities + role definition — DashboardRoles.cs

- Add BrowseLogs = 1 << 13 and BrowseStreams = 1 << 14 to DashboardCapability.
- Add a role key constant, e.g. requestsReadOnly = "requestsReadOnly".
- Add to DashboardRoles.All:
    new DashboardRoleDefinition(
        requestsReadOnly,
        "Requests Read-Only",
        "See the full request and live-stream lists but open details only for your own items.",
        DashboardCapability.ViewLogs | DashboardCapability.BrowseLogs | DashboardCapability.BrowseStreams)
  (ViewLogs is required so the Requests tab is reachable.)
- No change to Admin (already implies every capability via CapabilitiesFor).

### 2. Requests: list vs detail decoupling — DashboardEndpoints.cs (MapLogs)

- List (/api/logs): return all rows when the caller holds either Admin or
  BrowseLogs:
    bool fullList = DashboardAuth.IsAdmin(context)
        || DashboardAuth.HasCapability(context, DashboardCapability.BrowseLogs);
    filterUserId = fullList ? null : callerId;
- Detail (/api/logs/detail): unchanged. It already returns the full record for
  Admin and 404 for non-owners, so a Requests Read-Only caller still only
  opens their own rows.

### 3. Live Streams: list vs detail decoupling — DashboardEndpoints.Observability.cs

Currently all three stream routes require Admin via
DashboardAuth.RequiredCapability. Change them so the list is reachable by
BrowseStreams holders while detail stays owner-gated:

- /api/streams (list): lower the required capability from Admin to
  BrowseStreams (Admin still passes — it implies every bit). The endpoint
  already returns the full live + history list and already omits the heavy
  tails (RawUpstreamText/ForwardedText), so a BrowseStreams caller gets the
  full list with no payload-size change. No per-stream filtering here.
- /api/streams/detail: lower the required capability from Admin to
  BrowseStreams, then gate the detailed fields inside the endpoint:
    bool canSeeDetail = DashboardAuth.IsAdmin(context)
        || snapshot.UserId == callerId;   // callerId via DashboardAuth.ResolveUserId(context)
    if (!canSeeDetail) return 404;        // no existence/owner leak
  The lightweight list view (no tails) is what the poll sees; only the
  owner/Admin gets the raw upstream/client bytes. This mirrors the logs
  detail 404 behavior.
- /api/streams/clear-history: unchanged — stays Admin (mutating shared state
  must remain Admin-only).
- System Logs (/api/syslog): unchanged — stays Admin.

### 4. Tab reachability — app.js (TAB_CAPABILITY)

The Live Streams panel currently lives inside the Syslog tab, which is gated
by Admin. A BrowseStreams holder must be able to reach the streams list
without also seeing Admin-only System Logs. Two options:

- Option A (recommended): move the Live Streams panel out of the Syslog tab
  into its own tab (or into the Requests tab, which the role already reaches
  via ViewLogs), and gate it with BrowseStreams. Keeps System Logs Admin-only
  and gives the role a clean place to see streams.
- Option B (minimal): add BrowseStreams to the Syslog tab's capability list
  so the tab appears; the System Logs portion then needs graceful handling
  for non-Admins (the /api/syslog call returns 403). Messier — the tab would
  show an error panel for a role that legitimately cannot see system logs.

Recommend Option A. This is the largest UI chunk; flag it if a smaller
footprint is preferred.

### 5. Frontend row/stream gating — app.js

Today every request row and stream row is unconditionally clickable, and a 404
detail just falls back to the summary. For a clean UX, render rows the caller
cannot open as non-clickable (a subtle "own only" state) when the caller holds
BrowseLogs/BrowseStreams but not Admin:

- Identity capabilities already arrive at boot via /api/auth/me
  (setIdentity() / can()).
- In logRow, when can('BrowseLogs') && !can('Admin'), mark rows whose owner
  is not the current user as non-clickable.
- In renderStreams, when can('BrowseStreams') && !can('Admin'), mark
  non-owned streams as non-clickable.
- This is polish: the server already blocks detail for non-owners, so even
  without it a Requests Read-Only user clicking another user's item gets the
  current 404-fallback behavior.

The Requests table already shows a Requestor column (email local part) and
stream views carry Requestor, so non-owned items are visually distinguishable.
Confirm the row/stream carries enough to identify "mine" on the client, or
gate purely server-side and rely on the 404 fallback.

### 6. Role assignment UI — no change

Roles are assigned in the Users admin dialog (DashboardEndpoints.Users.cs),
which reads the vocabulary from /api/auth/roles. Adding the role to
DashboardRoles.All makes it appear automatically in the dropdown. The
client-side DASHBOARD_ROLES fallback in app.js is only used before
/api/auth/roles loads.

## Compression audit (sluggish Requests / Usage tabs)

Investigated whether the datatable/list queries are paying a decompression or
index-bloat cost. They are not. Findings:

- What is compressed (AppDatabase.cs, StoredBodyColumns): exactly six columns
  — request_body, upstream_request_body, response_body,
  upstream_response_body, request_headers, response_headers. Only values
  >= 256 UTF-8 bytes are gzipped (BodyCompressionThresholdBytes); everything
  else is stored plain. No other column is compressed.
- The Requests list query (QueryPage / QueryRecent) selects only the summary
  columns (timestamps, method, path, model, status, tokens, timings, user_id,
  user_agent, ...). It does not SELECT any of the six body/header columns, so
  no gzip decompression happens while rendering the table.
- The Usage query (QueryTokenUsage) selects only aggregate/token columns
  (COUNT, SUM(prompt_tokens), SUM(completion_tokens), ...) and is fully
  satisfied by the covering index idx_requests_usage, so it never reads the
  table row (and never the body columns) at all.
- Indexes avoid the compressed columns entirely. The only indexes on requests
  are idx_requests_timestamp_utc (timestamp_utc), idx_requests_exception_id
  (exception_id), and idx_requests_usage (timestamp_utc, model, user_id,
  prompt_tokens, completion_tokens, total_tokens, cached_prompt_tokens,
  reasoning_tokens). None include any body/header column, so the gzipped BLOB
  data lives only in the row storage and is never duplicated into a B-tree
  index (which would bloat the index and force rebuilds during the
  compression backfill).
- Decompression happens only in the detail read path (ReadRequestLogDetail),
  i.e. when an operator opens one specific request — exactly the intended,
  per-row cost.

Conclusion: compression is already correctly scoped to only the request/
response headers and bodies; the datatable column data is neither compressed
nor decompressed during list/Usage rendering, and no index touches the
compressed columns. The sluggishness in the Requests and Usage tabs is not
caused by compression. Likely culprits instead:

- Front-end rendering cost (row count, jQuery on('click') binding per row,
  re-render on every poll). Worth profiling renderLogWindow/renderStreams and
  the poll interval before changing anything.
- If a follow-up is wanted, options: render the list with event delegation
  instead of per-row handlers, page/throttle the poll, or virtualize rows.

No compression or index changes are planned in this role work.

## Tests

- DashboardRolesTests.cs — facts for the new role: Parse/Normalize accept
  requestsReadOnly; HasCapability(BrowseLogs) and HasCapability(BrowseStreams)
  are true; ViewLogs is true; Admin still implies both browse bits.
- Web endpoint tests (WebDashboardEndpointTests.cs / RequestLogQueryTests.cs)
  for a requestsReadOnly session:
  - /api/logs returns all rows (not just own).
  - /api/logs/detail returns the full record for an own row; 404 for a
    non-owned row.
  - /api/streams returns the full list (live + history).
  - /api/streams/detail returns the full view (with tails) for an own stream;
    404 for a non-owned stream.
  - /api/streams/clear-history and /api/syslog still return 403/401
    (Admin-only).

## Out of scope

- Making System Logs visible to non-Admins.
- Allowing non-Admin clear-history (mutating shared state stays Admin-only).
- Changing usage/traffic aggregation (Usage tab already scopes non-Admins to
  their own rows; leave as-is).
- Any DB schema change — user_id already exists on requests, and
  StreamSnapshot already carries UserId.
- Fixing the Requests/Usage tab sluggishness via rendering changes (see
  compression audit — separate follow-up).

## Rollout

All changes are additive (new capabilities + new role + branches in the list
queries and stream endpoints). No migration, no breaking change to existing
roles. Existing Admin and Read-Only behavior is preserved.
