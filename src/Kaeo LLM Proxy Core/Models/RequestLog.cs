using System.Text.Json.Serialization;

namespace Kaeo.LlmProxy.Core.Models;

internal enum RequestStatus
{
    Success,
    Error,
    Cancelled,
}

/// <summary>Identifies which service produced a request log entry.</summary>
internal enum LogSource
{
    /// <summary>Requests the proxy answered by calling an upstream model.</summary>
    Proxy,

    /// <summary>Requests handled by the MCP server.</summary>
    Mcp,

    /// <summary>
    /// Requests the proxy answered without calling a model: health probes, stubs, preflight, the
    /// API explorer, and the requests rejected before reaching a model (unknown endpoint,
    /// unsupported model-management calls, malformed bodies, oversized bodies, overload sheds).
    /// Kept in its own table and GUI tab so the frequent automated probes cannot bury real
    /// proxied traffic, while still being logged and attributable.
    /// </summary>
    NonProxied,

    /// <summary>
    /// Requests served by the web dashboard's own Kestrel listener: page loads, sign-ins, and
    /// control-plane API calls. Logged separately from proxy traffic because it is traffic to the
    /// dashboard, not through the proxy, so it answers "who is using the dashboard and what did
    /// they do". High-frequency read-only dashboard polling is not logged (failures always are) so
    /// a single open browser tab cannot bury real activity.
    /// </summary>
    Web,
}

/// <summary>A single logged proxy request with timing and token stats.</summary>
internal sealed class RequestLog
{
    /// <summary>
    /// Unique correlation ID assigned when the request is received. Surfaced in server logs
    /// (via Serilog LogContext) and in error responses so a client-reported failure can be
    /// correlated with the exact server-side request.
    /// </summary>
    public string RequestId { get; set; } = string.Empty;

    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Insertion position in the in-memory log queue, assigned when the entry is added (that is,
    /// when the request finished) rather than when it started. The dashboard's incremental poll
    /// pages by this value: <see cref="Timestamp"/> is stamped at request start, so a long-running
    /// request completes after rows that are already newer than it, and a timestamp cursor would
    /// silently skip it. Not persisted and not part of the API payload.
    /// </summary>
    [JsonIgnore]
    public long LogSequence { get; set; }

    /// <summary>
    /// Opaque keyset cursor for the dashboard's paged log query, set on entries returned by
    /// <c>AppDatabase.QueryPage</c> so the web client can continue scrolling into history from any
    /// row. The format is an implementation detail of the database layer. Not persisted; null on
    /// entries that came from the in-memory queue.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PageCursor { get; set; }

    public string Method { get; set; } = string.Empty;
    public string OllamaPath { get; set; } = string.Empty;
    public string UpstreamPath { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;

    /// <summary>
    /// The model name as sent by the client before any proxy-side redirect (e.g. compact-model
    /// substitution). When non-empty and different from <see cref="Model"/>, indicates the proxy
    /// rewrote the model. Empty when no redirect occurred.
    /// </summary>
    public string OriginalModel { get; set; } = string.Empty;
    public bool Streaming { get; set; }
    public RequestStatus Status { get; set; } = RequestStatus.Success;
    public string? ErrorMessage { get; set; }
    public int StatusCode { get; set; }
    public double DurationMs { get; set; }
    public int PromptTokens { get; set; }
    public int CompletionTokens { get; set; }
    public double TokensPerSecond { get; set; }

    /// <summary>
    /// Prompt-processing speed in tokens/second. Exact when the upstream reported llama.cpp
    /// timings (<c>prompt_n / prompt_ms</c>); for streaming responses without a prompt rate it is
    /// estimated from the measured prefill window (upstream dispatch to first streamed token) over
    /// the prompt tokens processed in this request. Zero when unknown (no prompt tokens, a fully
    /// cached prompt, or a non-streaming upstream that reports no timings).
    /// </summary>
    public double PromptTokensPerSecond { get; set; }

    /// <summary>
    /// Completion-generation speed in tokens/second. Exact when the upstream reported llama.cpp
    /// timings (<c>predicted_per_second</c> or <c>predicted_n / predicted_ms</c>); otherwise
    /// estimated from the total request duration. Zero when no completion tokens are known.
    /// </summary>
    public double CompletionTokensPerSecond { get; set; }

    /// <summary>
    /// Total tokens reported by the upstream <c>usage</c> block (prompt + completion).
    /// Zero when the upstream did not report usage.
    /// </summary>
    public int TotalTokens { get; set; }

    /// <summary>
    /// Prompt tokens served from cache (<c>usage.prompt_tokens_details.cached_tokens</c>).
    /// Zero when the upstream did not report the detail block.
    /// </summary>
    public int CachedPromptTokens { get; set; }

    /// <summary>
    /// Completion tokens spent on reasoning (<c>usage.completion_tokens_details.reasoning_tokens</c>).
    /// Zero when the upstream did not report the detail block.
    /// </summary>
    public int ReasoningTokens { get; set; }

    /// <summary>
    /// Number of draft tokens proposed (<c>timings.draft_n</c>). Zero when no draft was used.
    /// </summary>
    public int DraftN { get; set; }

    /// <summary>
    /// Number of draft tokens accepted by the target model (<c>timings.draft_n_accepted</c>).
    /// Zero when no draft was used.
    /// </summary>
    public int DraftNAccepted { get; set; }

    /// <summary>
    /// When set, references the <see cref="ExceptionDetail.Id"/> stored in the exceptions
    /// collection for the full stack trace and inner exception chain.
    /// </summary>
    public int? ExceptionId { get; set; }

    /// <summary>
    /// Exception to persist alongside this entry, or null when the request succeeded or the failure
    /// is already understood.
    /// </summary>
    /// <remarks>
    /// Transient: carried on the entry so a failure detected deep inside a handler reaches the single
    /// persistence point, which stores the detail and links <see cref="ExceptionId"/>. Not persisted
    /// as a column and excluded from any serialization, since the detail itself lives in the
    /// exceptions table.
    /// <para>
    /// Only for failures that would otherwise be undiagnosable. A failure the log already explains —
    /// an upstream status and body recorded in <see cref="ErrorMessage"/> — does not need a stack
    /// trace, and attaching one would bury the actionable part.
    /// </para>
    /// </remarks>
    [JsonIgnore]
    public Exception? Exception { get; set; }

    /// <summary>
    /// The request body received from the client, exactly as it was sent on the wire — no
    /// proxy transformations are applied before this capture (the proxy makes no changes at
    /// all until the upstream request body). Captured when <c>CollectRequestDetails</c> is
    /// enabled in settings; the only alteration is redaction of sensitive fields (or a whole-body
    /// marker) when those options are enabled. Null when capture is disabled.
    /// </summary>
    public string? RequestBody { get; set; }

    /// <summary>
    /// The request body actually sent to the upstream after proxy translation/rewriting,
    /// captured when <c>CollectRequestDetails</c> is enabled. For translated Ollama requests
    /// this is the OpenAI-compatible body built by the proxy; for OpenAI passthrough it is the
    /// rewritten client body. Values the proxy injects per-model (e.g. <c>reasoning_effort</c>)
    /// are visible here, allowing before/after comparison against <see cref="RequestBody"/>.
    /// Null when capture is disabled or no upstream call was made.
    /// </summary>
    public string? UpstreamRequestBody { get; set; }

    /// <summary>
    /// The Ollama-formatted response body actually sent back to the client, captured when
    /// <c>CollectResponseDetails</c> is enabled in settings. This is the "after" side of the
    /// OpenAI→Ollama response translation: for non-streaming responses it is the serialized
    /// <c>OllamaChatResponse</c>/<c>OllamaGenerateResponse</c> JSON; for streaming responses it is
    /// the NDJSON stream of Ollama chunks. Null when capture is disabled.
    /// </summary>
    public string? ResponseBody { get; set; }

    /// <summary>
    /// The raw upstream (OpenAI-compatible) response body, captured when <c>DebugMode</c> is
    /// enabled. This is the "before" side of the response translation: what the upstream
    /// actually returned, before the proxy converted it into the Ollama format stored in
    /// <see cref="ResponseBody"/> (the "after"). For streaming responses this accumulates the
    /// raw upstream SSE <c>data:</c> lines. Null when <c>DebugMode</c> is disabled.
    /// </summary>
    public string? UpstreamResponseBody { get; set; }

    /// <summary>
    /// The finish/stop reason reported by the upstream for this response (e.g. "stop",
    /// "length", "tool_calls", "content_filter"). Helps diagnose why the model stopped
    /// mid-task. Null when the upstream did not report a finish reason.
    /// </summary>
    public string? StopReason { get; set; }

    /// <summary>
    /// Plain multi-line text listing every settings-driven override/transformation the proxy
    /// applied for this request (temperature, repeat_penalty, instruction-set injection,
    /// reasoning effort, model rewrite), each marked as injected / replaced / passed through /
    /// omitted. Captured when <c>DebugMode</c> is enabled and rendered at the top of the log
    /// details dialog. Null when <c>DebugMode</c> is disabled.
    /// </summary>
    public string? DebugSummary { get; set; }

    /// <summary>Size of the inbound request body in bytes. Zero when there is no body.</summary>
    public long RequestBytes { get; set; }

    /// <summary>Size of the outbound response body in bytes. -1 when unknown.</summary>
    public long ResponseBytes { get; set; } = -1;

    /// <summary>
    /// The caller's IP address as seen by the listener, used to attribute a request to its source
    /// when the request itself carries no model or path that identifies it (a health probe, an
    /// unknown endpoint, a malformed call). Null when the transport did not supply an endpoint.
    /// IPv4-mapped IPv6 addresses are normalised to plain IPv4.
    /// </summary>
    public string? ClientAddress { get; set; }

    /// <summary>
    /// The caller's User-Agent header, the most human-readable attribution signal: it names the tool
    /// that made the request (a Visual Studio probe, a browser, a script) rather than just its socket.
    /// Null when the client sent no User-Agent.
    /// </summary>
    public string? UserAgent { get; set; }

    /// <summary>
    /// The user who owns the API key that authenticated this request, for per-user token usage
    /// reporting. Null when the request carried no known key (open proxy, rejected before the
    /// access gate) or predates usage attribution.
    /// </summary>
    public int? UserId { get; set; }

        /// <summary>
        /// Display name for the request's owner in dashboard columns: the local part of the owner's
        /// email address (the text before '<c>@</c>'), or null when the request is unattributed or the
        /// owner has no email. Not persisted — resolved from <see cref="UserId"/> when entries are
        /// serialized for the dashboard, so rename/email changes reflect immediately without a
        /// backfill rewrite.
        /// </summary>
        public string? Requestor { get; set; }

    /// <summary>
    /// Short label naming the client that made the request — <c>VS extension</c>, <c>Copilot</c>,
    /// <c>Ollama</c>, <c>Browser</c> — classified from <see cref="UserAgent"/>. Null when the request
    /// carried no User-Agent or named a client this build does not recognise.
    /// </summary>
    /// <remarks>
    /// Not persisted, for the same reason as <see cref="Requestor"/>: the label is a pure function of
    /// the stored User-Agent, so classification rules improve every historical row at once. Callers
    /// that serialize entries for a UI must populate it (see
    /// <c>DashboardEndpoints.AttachDerivedFields</c>).
    /// </remarks>
    public string? ClientTag { get; set; }

        /// <summary>
        /// The request's headers as a pre-formatted <c>Name: value</c> block, one per line, captured for
    /// every log source. This is what makes an otherwise opaque request — an unknown app hitting the
    /// proxy, a probe with no body — diagnosable, since it names the client library, content type,
    /// and any tracing/correlation headers.
    /// </summary>
    /// <remarks>
    /// Captured whenever request details are collected (<c>CollectRequestDetails</c> or
    /// <c>DebugMode</c>). Values of credential-bearing headers (Authorization, cookies, api-key,
    /// and any <c>*-token</c>/<c>*-secret</c> name) are ALWAYS replaced with a redaction marker
    /// regardless of the redaction settings — a log that stores bearer tokens is a credential leak.
    /// The block is truncated at <c>MaxHeaderBlockChars</c> so an oversized set cannot bloat the
    /// database. Null when capture is disabled or the request had no headers.
    /// </remarks>
    public string? RequestHeaders { get; set; }

    /// <summary>
    /// The response's headers as a pre-formatted <c>Name: value</c> block, one per line. Useful for
    /// confirming what the proxy actually asserted to the client (content type, cache, and the
    /// compaction signal headers). Credential-bearing header names are always redacted, as with
    /// <see cref="RequestHeaders"/>. Null when response capture is disabled, the response never
    /// started, or its headers became unreadable after the response was committed.
    /// </summary>
    public string? ResponseHeaders { get; set; }

    /// <summary>
    /// Upper bound on the length of <see cref="RequestHeaders"/> and <see cref="ResponseHeaders"/>
    /// after formatting. Keeps a pathological header set (a proxy chain appending hundreds of
    /// forwarding entries) from writing an unbounded blob into every log row.
    /// </summary>
    public const int MaxHeaderBlockChars = 32 * 1024;

    /// <summary>
    /// Derives the <see cref="RequestStatus"/> that corresponds to an HTTP status code, so every
    /// logging path shares one rule instead of each branch remembering to set
    /// <see cref="RequestLog.Status"/> alongside <see cref="RequestLog.StatusCode"/>.
    /// </summary>
    /// <remarks>
    /// 499 is the nginx convention for a client that closed the connection before the response
    /// completed, which the proxy reports for a cancelled request. It maps to
    /// <see cref="RequestStatus.Cancelled"/> rather than <see cref="RequestStatus.Error"/> so a
    /// user abandoning a request is not counted against the upstream's reliability.
    /// <para>
    /// A code of zero means no response was recorded at all — the request never reached a handler
    /// that could answer it. That is treated as an error rather than a success, because
    /// <see cref="RequestStatus"/> defaults to <see cref="RequestStatus.Success"/> and an
    /// unanswered request silently appearing successful is what made undeliverable errors
    /// invisible in the log.
    /// </para>
    /// </remarks>
    internal static RequestStatus DeriveStatus(int statusCode) => statusCode switch
    {
        499 => RequestStatus.Cancelled,
        >= 400 => RequestStatus.Error,
        0 => RequestStatus.Error,
        _ => RequestStatus.Success,
    };
}
