# Plan: Compress Stored Request Bodies/Headers + Automatic Space Reclamation (VACUUM)

**Repository:** `Kaeo84/Kaeo-LLM-Proxy` (C# / .NET 10)
**Date:** 2026-12-17
**Status:** Implemented

---

## 1. Problem Statement

The application database is **SQLite** (`kaeo_llm_proxy.db` via `Microsoft.Data.Sqlite`), so SQL
Server-style `PAGE`/`ROW` compression does not exist to switch on — stock SQLite has no built-in
page compression at all. Meanwhile production is moving to **90-day retention** (`LogRetentionHours
= 2160`) with full request/response bodies stored, so large bodies are the steady state, not an
anomaly.

Measured on a real 1.35 GB database:

| Finding | Number | Evidence |
|---|---|---|
| Dead space (never reclaimed) | **~563 MB — 40% of the file** | `freelist_count = 137,525` of `346,132` pages; `auto_vacuum = 0`; no `VACUUM` anywhere in the codebase |
| Live body/header text | **~789 MB in 444 rows** of `requests` | `request_body` 328 MB + `upstream_request_body` 355 MB + `response_body` 53 MB + `upstream_response_body` 53 MB + headers ~0.3 MB |
| Achievable gzip ratio | **~10.8% of original (~9x)** | Gzipped the 12 largest stored bodies: 1.73 MB → 188 KB |

Root causes in code:

1. **Bodies are stored raw.** `AddRequestLogParameters` (`AppDatabase.cs:2719`) binds the six large
   text columns as plain strings; nothing caps or compresses them.
2. **Deleted space is never returned to the OS.** Retention pruning (`DeleteOlderThan`,
   `PruneSystemLogs`) runs every 15 minutes and deletes rows, but with `auto_vacuum = 0` and no
   `VACUUM` the file stays at its high-water mark forever.

---

## 2. Goals / Non-Goals

**Goals**

1. Compress the six large per-request text columns at rest; decompress **only** when the operator
   views that specific request (`LoadFullLogEntry`).
2. Return freed pages to the OS as routine maintenance, including a one-time reclamation on upgrade.
3. Keep 90-day retention fully supported with no change to what is kept.

**Non-Goals**

- No change to redaction — `RedactRequestBodyForLog`/`RedactResponseBodyForLog` run in the proxy
  handler *before* the entry reaches the database, so compression is orthogonal.
- No SQL-level body search exists (verified: no `LIKE`/`instr` touches body columns), so none is
  preserved or broken.
- No compression of `system_logs`, `debug_summary`, `error_message`, or `stop_reason` (all tiny;
  metadata columns are read by list views).
- No vector-store changes — `codevector_chunks.embedding` is already a BLOB.

---

## 3. Design

### 3.1 Storage format — no schema change

SQLite type affinity keeps a BLOB value a BLOB even in a TEXT-declared column, so the existing
tables are reused as-is; no table rebuild.

- **Codec:** `System.IO.Compression.GZipStream` (in-box, `CompressionLevel.Optimal`). GZip's own
  `1F 8B` magic makes every stored value self-describing — no separate version column needed.
- **Threshold:** 256 UTF-8 bytes. Below it, store plain text (gzip overhead can exceed savings on
  tiny values).
- **Detection on read is by value type:** `byte[]` → decompress; `string` → return as-is. Legacy
  plain rows and new small values need no special casing and stay readable forever.

### 3.2 Write path

`AddRequestLogParameters` binds the six columns
(`request_body`, `upstream_request_body`, `response_body`, `upstream_response_body`,
`request_headers`, `response_headers`) through a new `BodyParameterValue(string?)` helper that
mirrors `DbValue` semantics (null/whitespace → `DBNull`) and gzips values at or above the threshold
into `byte[]` (bound as BLOB).

### 3.3 Read path — decompress on view only

`ReadRequestLog` (`AppDatabase.cs:2928`) is the **only** reader of the full body columns and is used
only by `LoadFullLogEntry` (`AppDatabase.cs:1376`) — whose only callers are the two detail views
(`DashboardEndpoints.cs:351`, `MainForm.cs:1441`). List/page queries use `ReadRequestLogSummary`,
which never selects bodies or headers. The six `GetString(...)` calls become
`ReadBodyText(reader, ordinal)`: `byte[]` → gunzip (a corrupt stream yields a short placeholder
marker rather than crashing the detail view), `string` → as-is.

In-memory entries (`StatisticsService`) come from the live pipeline and are never compressed, so
nothing changes there.

### 3.4 Back-data backfill — throttled background task, ledger `request-body-compression-v1`

Production already holds months of plain-text bodies; compressing only new rows would not shrink
the existing file. The rewrite runs as a **throttled background task** started during schema
reconcile, so a multi-gigabyte backlog never delays startup and never holds the write lock for
more than one small batch:

1. When the ledger row is absent, a fire-and-forget task opens its own connection and, per table,
   collects the ids of rows where any of the six columns is a non-null `text` value of length ≥
   threshold (`typeof(col) = 'text' AND length(col) >= 256`).
2. Rows are rewritten 10 per transaction (one `UPDATE ... SET col = $blob WHERE id = $id` per
   affected column) with a 250 ms pause between batches — a low duty cycle that is invisible next
   to normal request logging. Each batch commits independently, so an interruption (including
   shutdown) loses at most one batch.
3. `PRAGMA incremental_vacuum` runs after every batch, so pages freed by the rewrite are handed
   back to the OS continuously while the backfill progresses.
4. The ledger row is written only after a clean full pass; failure or interruption logs a warning
   and resumes on the next start (same logs-and-continues pattern as `MigrateBodyRedactionToOptIn`).
5. Rows inserted concurrently by an *old* binary during the window stay plain — the type-based read
   path handles them transparently; they simply remain uncompressed until pruned by retention.

The task is exposed internally (`BodyCompressionBackfillTask`) so tests await completion instead of
polling the database.

### 3.5 Space reclamation — VACUUM as normal maintenance

- **One-time migration `database-auto-vacuum-v1` (runs first, synchronously):** `PRAGMA auto_vacuum
  = INCREMENTAL;` then `VACUUM;` then `PRAGMA wal_checkpoint(TRUNCATE);`. It runs at startup before
  the process serves traffic — the one window where this instance is guaranteed not to be writing,
  since `VACUUM` needs brief exclusive access. It applies the new `auto_vacuum` mode and reclaims
  the accumulated dead space (the ~563 MB) in one pass; pages freed later by the background
  backfill are reclaimed continuously by its per-batch incremental vacuums. The ledger row is
  written **only if `VACUUM` succeeds** — a concurrent instance (`AllowMultipleInstances`) or a
  full disk makes it retry on a later start; the failure is logged, never fatal.
- **Ongoing:** after `DeleteOlderThan`, `ClearLogs`, and `PruneSystemLogs` commit, run
  `PRAGMA incremental_vacuum;` on the same connection. In `INCREMENTAL` mode this hands the freed
  pages back to the OS immediately and cheaply (page moves, no rebuild), so the file tracks live
  data instead of ratcheting to the high-water mark. Until the one-time migration succeeds it is a
  harmless no-op. Wrapped in `try/catch (SqliteException or IOException)` → log and degrade, per the
  concurrent-instance convention used throughout the file.

### 3.6 Retention at 90 days

`LogRetentionHours` already accepts any non-negative int everywhere it is validated
(`AppSettings.Normalize` line 1986, web validation `DashboardEndpoints.Settings.cs:167`, WinForms
parse `MainForm.cs:2931`) — 2160 hours works today. The prune `DELETE` is index-driven
(`idx_*_timestamp_utc`). No changes needed: with gzip bodies (~9x smaller) plus incremental vacuum,
the steady-state file tracks live data at any retention window.

---

## 4. Files Changed

| File | Change |
|---|---|
| `src/Kaeo LLM Proxy Infrastructure/Data/AppDatabase.cs` | Compression helpers; write/read paths; two ledger migrations; incremental-vacuum hooks after prune/clear |
| `src/Kaeo LLM Proxy.Tests/Schema/RequestBodyCompressionTests.cs` | New: round-trip, storage-type, legacy-read, migration-rewrite, and page-reclamation tests |

---

## 5. Tests

1. **Round-trip + storage type:** large body/headers inserted through `Insert` are stored as
   `typeof(...) = 'blob'` and `LoadFullLogEntry` returns the exact original text.
2. **Small values stay text:** a sub-threshold body stores as `'text'` and round-trips.
3. **Legacy plain rows read unchanged:** a long plain-text value written directly via SQL (after
   migrations have run) still loads verbatim — proves type-based detection, not ledger-based.
4. **Backfill rewrites existing plain bodies:** plain rows injected into a database whose ledger
   already marks the migration applied; drop the ledger row, reopen, await the exposed background
   task → values become BLOBs, `LoadFullLogEntry` still returns the originals, and the ledger ends
   up applied exactly once. Two more tests pin the background behavior: a fresh database's pass
   marks the ledger without rewriting anything, and no task starts when the ledger is already
   applied.
5. **Auto-vacuum reclaims pages:** after migrations `PRAGMA auto_vacuum` reads `2` (INCREMENTAL);
   inserting many large-body rows, deleting them via `DeleteOlderThan`, and letting the built-in
   incremental vacuum run shrinks `page_count`.

---

## 6. Risks / Mitigations

| Risk | Mitigation |
|---|---|
| `VACUUM` needs exclusive access; another instance may hold the file | Ledger marks applied only on success → automatic retry next start; all failures logged-and-continued |
| `VACUUM` temporarily needs ~file-size free space | Runs once at upgrade; incremental vacuum afterwards needs no extra space |
| CPU cost of gzip on the insert path (~10–20 ms/MB) | Persistence is already off the request hot path via the bounded channel in `StatisticsService` |
| Corrupt/truncated gzip value | `ReadBodyText` catches `InvalidDataException` and returns a short placeholder instead of crashing the detail view |
| Mixed-version concurrent inserts stay plain | Type-based read path handles both formats indefinitely; retention prunes them naturally |

---

## 7. Verification Results

All 5 new tests plus the full suite pass (1,424 passed, 0 failed, 1 opt-in skip).

The opt-in real-database check (`RealDatabaseVerificationTests`, `KAEO_VERIFY_DB`) was run against a
**copy of the actual 1.32 GB production database**. One open of the copy ran the schema reconcile,
the auto-vacuum migration, and the read path end-to-end, with the body backfill completing as a
throttled background task:

| Check | Result |
|---|---|
| File size | **1,417,756,672 → 160,284,672 bytes (1.32 GB → 152.9 MB, −89%)** |
| Constructor (reconcile + one-time VACUUM) | 10.3 s, one-time and before traffic; later starts are fast |
| Background backfill | 35.3 s throttled (10 rows / 250 ms pauses); startup not blocked |
| Storage types (`requests`) | `blob` for all five large columns on the largest row; `response_headers` stayed `text` (below the 256-byte threshold, as designed) |
| Rows compressed | 437 of 444 (the rest have null or sub-threshold bodies) |
| `PRAGMA auto_vacuum` | `2` (INCREMENTAL) |
| Migration ledger | both `request-body-compression-v1` and `database-auto-vacuum-v1` recorded once |
| Round-trip on real data | largest stored blob (274 KB) gunzipped back to its original 1.28 MB JSON chat payload |

The end state is identical whether the backfill runs synchronously or in the background; only the
startup profile differs.