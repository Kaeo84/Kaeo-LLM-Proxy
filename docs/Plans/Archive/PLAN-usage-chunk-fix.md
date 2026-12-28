# Plan: Fix the Dropped Synthesized Usage Chunk

**Repository:** `Kaeo84/Kaeo-LLM-Proxy` (C# / .NET 10)
**Date:** 2026-12-10
**Status:** Implemented (commit 191b34b)

---

## 1. Problem Statement

The proxy is supposed to synthesize an OpenAI-compatible `usage` chunk when a client requests
`stream_options.include_usage` and the upstream never reports usage. The bug: the synthesized
chunk is silently dropped on every normal stream.

### Root cause (verified)

`OpenAiStreamTerminator.BuildTerminalFrames` (`OpenAiStreamTerminator.cs:186-202`) only emits the
usage chunk inside `if (!DoneSeen)`. llama.cpp sends `data: [DONE]` itself, so `DoneSeen` is true on
every normal stream. The method therefore returns empty and the promised usage chunk is never
written — even though the comment at lines 190-192 acknowledges that appending after `[DONE]` is
protocol-invalid.

### Impact

Clients (e.g. Visual Studio Copilot via Microsoft.Extensions.AI) that ask for
`stream_options.include_usage` never receive the terminal usage chunk. The event log shows
timings forwarded but zero usage events.

---

## 2. Scope

Two copy paths use the terminator:

| Path | Method | Line | Notes |
|------|--------|------|-------|
| Line-based | `CopyOpenAiChatCompletionSseStreamAsync` | 1580 | Rewrites thinking/tool-calls; blank-line branch at :1659 |
| Byte-oriented | `CopyStreamWithSseKeepAliveAsync` | 1453 | Verbatim forwarding; feeds `terminator?.Feed(chunkText)` per chunk |

Both paths call `EmitTerminalFramesAsync` (Passthrough.cs:1779) at EOF, which invokes
`terminator.BuildTerminalFrames(promptTokens, completionTokens)`.

---

## 3. Proposed Fix

### Step 1 — `OpenAiStreamTerminator.cs`

1. Add a `_usageEmitted` bool field (alongside `_identityCaptured`, ~line 55).
2. Add `internal static bool IsDoneLine(string? line)` that reuses the trim/prefix/compare logic
   from `ObserveLine` (lines 94-106): trim start, require `data:` prefix, strip prefix, trim,
   compare to `DonePayload`.
3. Add `public string? BuildPendingUsageFrame(int promptTokens, int completionTokens)`:
   - Returns `null` if `!_includeUsage || UsageSeen || _usageEmitted`.
   - Otherwise sets `_usageEmitted = true` and returns
	 `$"data: {BuildUsageChunk(promptTokens, completionTokens)}\n\n"`.
4. Change `BuildTerminalFrames` (line 195) from `if (_includeUsage && !UsageSeen)` to
   `if (_includeUsage && !UsageSeen && !_usageEmitted)` — one-word change, makes it idempotent
   against the injected frame.

### Step 2 — Line-based path (`CopyOpenAiChatCompletionSseStreamAsync`, blank-line branch ~:1659)

Inject the frame just before the `[DONE]` event is forwarded, inside the `if (line.Length == 0)`
branch, before `EmitSseEventAsync`:

```csharp
if (line.Length == 0)
{
	if (eventLines.Count == 1
		&& OpenAiStreamTerminator.IsDoneLine(eventLines[0])
		&& terminator is not null)
	{
		(int promptTokens, int completionTokens) = tokenCounts?.Invoke() ?? (0, 0);
		string? usageFrame = terminator.BuildPendingUsageFrame(promptTokens, completionTokens);
		if (usageFrame is not null)
		{
			await destination.WriteAsync(Encoding.UTF8.GetBytes(usageFrame), ct);
			await destination.FlushAsync(ct);
			session?.OnForwarded(usageFrame);
		}
	}

	await EmitSseEventAsync(eventLines, rewriter, destination, session, ct);
	eventLines.Clear();
	continue;
}
```

Notes:
- The sniffer is fed per-line via `FeedLine` (drains complete lines immediately), so the timings
  line is processed before the `[DONE]` blank line — the timings-derived totals are current at
  this point.
- The rewriter passes `[DONE]` through verbatim (`if (data.Length == 0 || data == "[DONE]") yield
  return rawLine;`), so injecting before `EmitSseEventAsync` is safe.
- `session?.OnForwarded(usageFrame)` keeps the dashboard's forwarded tail consistent with the
  other forwarded frames.
- `tokenCounts` is read at injection time (not at EOF), so the chunk carries the timings-derived
  totals.

### Step 3 — Byte-oriented path (`CopyStreamWithSseKeepAliveAsync`, ~:1453)

The bug persists here. The byte-oriented path is used when `shouldMirrorReasoningContent` is false
(no rewriting). It also passes `streamTerminator` and `tokenCounts`.

**Recommendation:** Detect the `[DONE]` frame as it is forwarded and inject the usage frame before
it. This requires a small helper to scan the chunk for the `[DONE]` line. After
`terminator?.Feed(chunkText)` and before `destination.WriteAsync(buffer...)`, check whether the
chunk contains a `data: [DONE]` line; if so, call `BuildPendingUsageFrame` and write the frame
before the raw bytes.

### Step 4 — Tests

Add to `OpenAiStreamTerminatorTests.cs`:
- `WhenDoneArrivedButUsageNeverReportedThenBuildPendingUsageFrameSynthesizesChunk` — observe
  `data: [DONE]`, call `BuildPendingUsageFrame`, assert the frame is a valid usage chunk and
  `_usageEmitted` is set (second call returns null).
- `WhenDoneArrivedAndUsageNeverReportedThenBuildTerminalFramesDoesNotDuplicateChunk` — observe
  `data: [DONE]`, call `BuildPendingUsageFrame`, then `BuildTerminalFrames`, assert it returns
  empty (no duplicate chunk, no `[DONE]`).
- `WhenUsageWasAlreadyReportedThenBuildPendingUsageFrameReturnsNull` — observe an upstream usage
  frame, call `BuildPendingUsageFrame`, assert null.
- `IsDoneLine` unit tests — `data: [DONE]`, `data:[DONE]`, `data: [DONE] ` (trailing space),
  `data: [DONE]\n`, non-`data:` lines, `data: [DONE]` with leading whitespace.

Add a copy-loop regression test (if feasible) for the line-based path: feed a stream with
`data: [DONE]` and no usage, assert the output contains a usage chunk before `[DONE]`.

### Step 5 — Validation

- Build the solution (`run_build`).
- Run `OpenAiStreamTerminatorTests` and `UpstreamTokenCaptureTests` (and any sniffer tests).
- Verify no regressions in the existing 10 terminator tests (the
  `WhenUpstreamSentDoneThenTerminatorAddsNothing` test pins the current behavior — it should still
  pass because `BuildTerminalFrames` returns empty when `DoneSeen` is true and `_usageEmitted` is
  false; the new `BuildPendingUsageFrame` is a separate method).

---

## 4. What This Plan Does NOT Do

- No changes to `FillTokenStats`, `SseUsageSniffer`, `StreamOptionsInfo`, or the rewriter.
- No changes to the `temp/kaeo-proxy` clone (it does not exist).
- No commit (the user asked for a plan, not implementation).

---

## 5. Open Question

The byte-oriented path (Step 3) is the one genuinely uncertain piece. Before implementation,
confirm:

1. Is the byte-oriented path actually used for the Copilot-compatibility scenario (i.e., does it
   carry `terminator`)? If not, scope the fix to the line-based path and document the byte-oriented
   gap.
2. Should the byte-oriented injection be implemented now, or deferred?
