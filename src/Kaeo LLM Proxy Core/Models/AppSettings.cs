using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kaeo.LlmProxy.Core.Security;
using Serilog;

namespace Kaeo.LlmProxy.Core.Models;

/// <summary>The upstream API compatibility this mapping targets.</summary>
internal enum UpstreamType
{
    /// <summary>Legacy persisted value. Treat as OpenAI-compatible.</summary>
    LlamaCpp = 0,

    /// <summary>OpenAI-compatible /v1 API, including llama.cpp server and hosted OpenAI-style services.</summary>
    OpenAI = 1,

    /// <summary>Ollama-native API (/api/chat, /api/generate). The proxy translates OpenAI and
    /// Anthropic client requests into Ollama's wire format and translates the replies back.</summary>
    Ollama = 2,

    /// <summary>Anthropic Messages API (/v1/messages). The proxy translates OpenAI client requests
    /// into Anthropic's wire format and translates the replies back.</summary>
    Anthropic = 3,
}

/// <summary>
/// Determines which configured value wins for a sampling parameter (temperature / repeat penalty)
/// in upstream requests for a model mapping.
/// </summary>
internal enum SamplingPriority
{
    /// <summary>The client app's value wins and is passed through; omitted when the client sent none.</summary>
    ClientApp = 0,

    /// <summary>The proxy's per-model configured value always wins, overriding any client-supplied value.</summary>
    Proxy = 1,

    /// <summary>The field is omitted entirely so the provider's platform-configured value applies.</summary>
    Provider = 2,
}

/// <summary>
/// Wire formats the proxy uses when it injects a reasoning effort value into an upstream
/// request under <see cref="SamplingPriority.Proxy"/> priority, selectable in any combination.
/// Providers disagree on the shape: older OpenAI models read a top-level
/// <c>reasoning_effort</c> string, newer OpenAI models read a nested <c>reasoning.effort</c>
/// object, Qwen Cloud expects an <c>extra_body</c> wrapper carrying <c>enable_thinking</c>
/// alongside <c>reasoning_effort</c>, and local inference servers (llama.cpp, vLLM) read
/// <c>chat_template_kwargs.reasoning_effort</c>.
/// </summary>
[Flags]
internal enum ReasoningEffortFormat
{
    /// <summary>Legacy top-level <c>"reasoning_effort": "value"</c> property (e.g. o3-mini).</summary>
    Legacy = 1,

    /// <summary>Modern nested <c>"reasoning": { "enable": true, "thinking_level": "value" }</c> object.</summary>
    Modern = 2,

    /// <summary>Qwen Cloud style: <c>"extra_body": { "enable_thinking": true, "reasoning_effort": "value" }</c>.</summary>
    QwenCloud = 4,

    /// <summary>Local inference servers (llama.cpp, vLLM): <c>"chat_template_kwargs": { "reasoning_effort": "value" }</c>.</summary>
    ChatTemplateKwargs = 8,
}

/// <summary>
/// Controls how upstream reasoning/"thinking" text is transformed before being returned to clients.
/// </summary>
internal enum ThinkingMode
{
    /// <summary>
    /// Leave thinking text exactly where the upstream placed it (default). Inline
    /// <c>&lt;think&gt;...&lt;/think&gt;</c> blocks stay in the visible answer, and a native
    /// <c>reasoning_content</c> field is mirrored into <c>content</c> when the latter is empty.
    /// </summary>
    LeaveInline = 0,

    /// <summary>Legacy alias for <see cref="LeaveInline"/>.</summary>
    Off = 0,

    /// <summary>
    /// Extract <c>&lt;think&gt;...&lt;/think&gt;</c> blocks from the <c>content</c> field and
    /// re-emit them as <c>reasoning_content</c>, removing them from the visible answer. Used for
    /// providers such as Qwen Cloud that return reasoning inline in the older response format.
    /// </summary>
    ExtractThinkTags = 1,

    /// <summary>Alias for <see cref="ExtractThinkTags"/>.</summary>
    MoveToReasoningContent = 1,

    /// <summary>
    /// Remove <c>&lt;think&gt;...&lt;/think&gt;</c> blocks from the client-facing answer entirely
    /// without re-emitting them as <c>reasoning_content</c>. The unmodified upstream body (including
    /// the thinking text) is still available in captured request logs when response detail
    /// collection is enabled.
    /// </summary>
    StripFromOutput = 2,

    /// <summary>
    /// Qwen thinking compatibility. The model emits a literal <c>[Thinking]</c> marker at the start
    /// of its answer, followed by the reasoning, then a <c>[Answer]</c> marker and the final
    /// answer. The text between <c>[Thinking]</c> and <c>[Answer]</c> is re-emitted as
    /// <c>reasoning_content</c>, the text after <c>[Answer]</c> becomes the visible answer, and
    /// both literal markers are stripped from the client-facing output.
    /// </summary>
    QwenThinkingCompatible = 3,
}

/// <summary>
/// Specifies which API paths participate in automatic context compaction.
/// When the proxy detects that context usage exceeds the configured threshold,
/// it summarizes the conversation with the mapping's compaction target before
/// forwarding to upstream.
/// </summary>
/// <remarks>
/// The values are mutually exclusive selections even though the underlying storage is a
/// bitmask: the settings dialog exposes them as a single-choice list and only one value is
/// ever persisted. Combining bits (for example <c>Ollama | ProxyOnly</c>) is not a supported
/// configuration. Use <see cref="ModelMapping.IsAutoCompactActiveFor"/> rather than testing
/// the bits directly so the <see cref="ProxyOnly"/> wildcard is handled consistently.
/// </remarks>
[Flags]
internal enum AutoCompactPaths
{
    /// <summary>No automatic compaction. Requests are passed to the model untouched.</summary>
    None = 0,

    /// <summary>Enable automatic compaction for Ollama /api/chat requests.</summary>
    Ollama = 1,

    /// <summary>Enable automatic compaction for OpenAI /v1/chat/completions requests.</summary>
    OpenAI = 2,

    /// <summary>Enable automatic compaction for both Ollama and OpenAI paths.</summary>
    Both = Ollama | OpenAI,

    /// <summary>
    /// Enable automatic compaction on every proxy-handled path regardless of wire format.
    /// The proxy performs the summarization itself using the mapping's compaction target.
    /// </summary>
    ProxyOnly = 4,
}

/// <summary>What a decision flow does when the Stage 4 verification gate returns FAIL.</summary>
internal enum DecisionVerificationAction
{
    /// <summary>Run a second pass on the flow's strong model with the draft and fix instructions.</summary>
    SilentRetry,

    /// <summary>Append a verification warning banner into the stream and keep the draft.</summary>
    WarnBanner,

    /// <summary>Leave the draft as the final answer; the FAIL is only recorded in the log.</summary>
    Off,
}

internal static class UpstreamTypeExtensions
{
    public static string ToDisplayName(this UpstreamType upstreamType) => upstreamType switch
    {
        UpstreamType.LlamaCpp or UpstreamType.OpenAI => "OpenAI Compatible",
        UpstreamType.Ollama => "Ollama",
        UpstreamType.Anthropic => "Anthropic",
        _ => upstreamType.ToString(),
    };

    public static UpstreamType FromDisplayName(string? displayName)
    {
        if (string.Equals(displayName, "OpenAI Compatible", StringComparison.OrdinalIgnoreCase)
            || string.Equals(displayName, "OpenAI", StringComparison.OrdinalIgnoreCase)
            || string.Equals(displayName, "LlamaCpp", StringComparison.OrdinalIgnoreCase))
        {
            return UpstreamType.OpenAI;
        }

        if (string.Equals(displayName, "Ollama", StringComparison.OrdinalIgnoreCase))
            return UpstreamType.Ollama;

        if (string.Equals(displayName, "Anthropic", StringComparison.OrdinalIgnoreCase))
            return UpstreamType.Anthropic;

        return Enum.TryParse(displayName, out UpstreamType parsed)
            ? parsed
            : UpstreamType.OpenAI;
    }
}

/// <summary>Display names for <see cref="AutoCompactPaths"/> selections.</summary>
internal static class AutoCompactPathsExtensions
{
    /// <summary>
    /// Human-readable name for an <see cref="AutoCompactPaths"/> selection, for status text and help
    /// labels. Lives beside the enum for the same reason <see cref="UpstreamTypeExtensions"/> does:
    /// one place describes the values, so a new flag cannot be added without the wording keeping up.
    /// </summary>
    public static string ToDisplayName(this AutoCompactPaths paths) => paths switch
    {
        AutoCompactPaths.Ollama => "Ollama /api/chat",
        AutoCompactPaths.OpenAI => "OpenAI /v1/chat/completions",
        AutoCompactPaths.Both => "both Ollama and OpenAI paths",
        AutoCompactPaths.ProxyOnly => "all proxy-handled paths",
        _ => "no paths",
    };
}

/// <summary>Named custom instruction set that can be injected into AI requests.</summary>
internal sealed class StoredPrompt
{
    /// <summary>Unique name for this instruction set.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The instruction text to inject into requests.</summary>
    public string Prompt { get; set; } = string.Empty;

    /// <summary>Optional description for this instruction set.</summary>
    public string? Description { get; set; }
}

/// <summary>
/// A named secret (e.g. an upstream API key) stored centrally so multiple model mappings can
/// reference it by name instead of each carrying its own copy. Secret material is kept in
/// plaintext in memory while the app runs but is encrypted at rest in the application database.
/// Besides a single <see cref="Secret"/> (API key / password), a credential may carry an
/// SSH-style <see cref="Username"/>, <see cref="PrivateKey"/>, and <see cref="Certificate"/>.
/// </summary>
internal sealed class StoredCredential
{
    /// <summary>Unique name for this credential, referenced by <see cref="ModelMapping.CredentialName"/>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The secret value (e.g. bearer API key or SSH password). Plaintext in memory, encrypted
    /// at rest. May be empty when the credential carries key/certificate material instead.
    /// </summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>Optional description of what this credential is used for.</summary>
    public string? Description { get; set; }

    /// <summary>Optional username (e.g. an SSH login user) stored alongside the secret material.</summary>
    public string? Username { get; set; }

    /// <summary>Optional SSH private key (PEM or OpenSSH format). Plaintext in memory, encrypted at rest.</summary>
    public string? PrivateKey { get; set; }

    /// <summary>Optional SSH certificate paired with <see cref="PrivateKey"/>. Plaintext in memory, encrypted at rest.</summary>
    public string? Certificate { get; set; }

    /// <summary>Whether any secret material (secret, private key, or certificate) is present.</summary>
    public bool HasSecretMaterial =>
        !string.IsNullOrWhiteSpace(Secret)
        || !string.IsNullOrWhiteSpace(PrivateKey)
        || !string.IsNullOrWhiteSpace(Certificate);
}

/// <summary>
/// A category of request the proxy answers without calling a model. Each is independently
/// toggleable so the frequent automated probes can be silenced without also hiding the errors
/// worth investigating (an unknown endpoint, an unsupported call, a malformed body).
/// </summary>
internal enum NonProxiedCategory
{
    /// <summary>Load-balancer / uptime probes: <c>GET /</c> and <c>HEAD /</c>.</summary>
    HealthProbes,

    /// <summary>Static endpoints: <c>/api/version</c>, <c>/scalar</c>, <c>/openapi/v1/openapi.json</c>.</summary>
    VersionAndExplorer,

    /// <summary>CORS preflight <c>OPTIONS</c> requests.</summary>
    CorsPreflight,

    /// <summary>Stubs answered from local configuration: <c>/api/ps</c>, <c>/api/show</c>, <c>/v1/models*</c>.</summary>
    LocalStubs,

    /// <summary>
    /// Requests rejected before or instead of a model call: unknown endpoint (404), unsupported
    /// model management (501), malformed body (400), oversize body (413), unhandled (500), and
    /// overload sheds (503). On by default — these are the ones worth surfacing.
    /// </summary>
    RejectedRequests,
}

/// <summary>
/// Serialises the enabled <see cref="NonProxiedCategory"/> set to and from a single comma-joined
/// string, mirroring how <c>model_mappings.capabilities</c> stores its multi-select set. Storing
/// one compact column instead of five boolean columns keeps the ordinal-based
/// <c>runtime_settings</c> reads from growing unmanageably.
/// </summary>
internal static class NonProxiedCategorySet
{
    private const char Separator = ',';

    /// <summary>Every category, in a stable order for display and storage.</summary>
    public static readonly NonProxiedCategory[] All =
    [
        NonProxiedCategory.HealthProbes,
        NonProxiedCategory.VersionAndExplorer,
        NonProxiedCategory.CorsPreflight,
        NonProxiedCategory.LocalStubs,
        NonProxiedCategory.RejectedRequests,
    ];

    /// <summary>
    /// What a database that has never been configured captures. The genuinely automated noise
    /// (health probes, version/explorer, preflight) is off so a 9-second poller cannot bury real
    /// traffic, while local stubs and rejected requests are on because they are real client API
    /// calls and the errors worth investigating. This keeps the promise that all API requests and
    /// every error are logged, and reproduces the previous behaviour where only probes were gated.
    /// </summary>
    public static readonly NonProxiedCategory[] Default =
        [NonProxiedCategory.LocalStubs, NonProxiedCategory.RejectedRequests];

    /// <summary>Parses a stored set. Null or blank yields <see cref="Default"/>.</summary>
    public static HashSet<NonProxiedCategory> Parse(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return [.. Default];

        HashSet<NonProxiedCategory> result = [];
        foreach (string part in stored.Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // Named values only: Enum.TryParse also accepts raw numbers and flag combinations.
            if (!part.Any(char.IsDigit)
                && Enum.TryParse(part, ignoreCase: true, out NonProxiedCategory category)
                && Enum.IsDefined(category))
            {
                result.Add(category);
            }
        }

        // A non-blank value that yielded nothing valid is corrupt, not "capture nothing".
        return result.Count > 0 ? result : [.. Default];
    }

    /// <summary>Formats a set for storage, in <see cref="All"/> order so the stored value is stable.</summary>
    public static string Format(IEnumerable<NonProxiedCategory> categories)
    {
        HashSet<NonProxiedCategory> set = [.. categories];
        return string.Join(Separator, All.Where(set.Contains).Select(c => c.ToString()));
    }
}

/// <summary>Mutable runtime settings stored in the application database.</summary>
internal sealed class RuntimeSettings
{
    public bool AutoStartProxy { get; set; } = true;

    public bool StartWithDashboardOpen { get; set; } = false;

    public bool AllowMultipleInstances { get; set; } = true;

    /// <summary>
    /// When true, the application re-launches itself elevated (UAC prompt) at startup so http.sys
    /// accepts non-localhost listener bindings without a manual "Run as administrator".
    /// Ignored in debug builds. Default: false.
    /// </summary>
    public bool RunAsAdministrator { get; set; } = false;

    public bool ShowCloseToTrayNotification { get; set; } = true;

    public bool CollectRequestDetails { get; set; } =
#if DEBUG
        true;
#else
        false;
#endif

    public bool CollectResponseDetails { get; set; } =
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>
    /// When true, each request log entry captures the proxy's before/after transformation:
    /// the raw upstream response body and a human-readable summary of every settings-driven
    /// override applied (temperature, repeat_penalty, instruction-set injection, reasoning
    /// effort, model rewrite). Independent of the Collect* detail flags. Default: false.
    /// </summary>
    public bool DebugMode { get; set; } = false;

        /// <summary>
        /// When true, the passthrough request pipeline and the OpenAI SSE rewriter are routed through the
        /// Phase-B IR translation path instead of the legacy string/JSON-surgery implementations.
        /// Default: false.
        /// </summary>
        /// <remarks>
        /// An opt-in validation switch, not a recommended setting. The IR path is pinned to the legacy
        /// path by byte-level and semantic parity tests, but it has not yet carried live traffic, so it
        /// stays off until a real session shows the two agree. Turn it on to exercise the IR coding
        /// against a real client and upstream; the request log records which coding handled each request,
        /// so a divergence is visible rather than silent.
        /// </remarks>
        public bool EnableIrTranslation { get; set; } = false;

        /// <summary>
        /// When true, the System Logs tab drops periodic heartbeat-failure entries from its listing.
        /// Default: false, so nothing is hidden until asked for.
        /// </summary>
        /// <remarks>
        /// A failed liveness ping repeats on a timer for every enabled model, so one unreachable
        /// upstream produces a line per interval indefinitely and can bury the entries worth reading.
        /// The ping's own failure count, last status and last error are already on the Heartbeats tab,
        /// so hiding these here loses nothing. Serialised as a plain boolean column.
        /// </remarks>
        public bool HideHeartbeatLogs { get; set; } = false;

        /// <summary>
        /// Which categories of non-model request are captured into the Non-proxied log. Each category is
        /// independently toggleable so the frequent automated probes (a health poller hitting
        /// <c>HEAD /</c> every few seconds) can be silenced without also hiding the errors worth
        /// investigating. Serialised as a comma-joined set.
        /// </summary>
        public HashSet<NonProxiedCategory> CollectNonProxiedCategories { get; set; } = [.. NonProxiedCategorySet.Default];

        /// <summary>
        /// When true, the upstream-bound request carries <c>stream_options.include_usage: true</c>.
        /// </summary>
        public bool EnableIncludeUsage { get; set; } = false;

            public bool EnableSseKeepAlive { get; set; } = true;

        public int SseKeepAliveIntervalSeconds { get; set; } = 60;

    public int HeartbeatIntervalSeconds { get; set; } = 300;

    /// <summary>
    /// Conservative context window cap (in tokens) used when sizing compaction chunks for a model
    /// whose ContextWindowTokens is not explicitly set. Default: 8192.
    /// </summary>
    public int CompactionFallbackContextTokens { get; set; } = 8192;

    /// <summary>
    /// How many compaction runs may be in flight at once. Default: 1, which suits a single-slot
    /// upstream where concurrent prompts force KV-cache eviction and a full reprocess.
    /// </summary>
    public int MaxConcurrentCompactions { get; set; } = 1;

    /// <summary>
    /// Seconds to wait for an upstream model discovery (<c>/v1/models</c>) call before giving up.
    /// Default: 10.
    /// </summary>
    public int ModelDiscoveryTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// When true, the model auto-discovery service switches off any auto-managed mapping whose model
    /// has gone away. Default: true; the per-mapping flag decides whether anything is actually scanned.
    /// </summary>
    public bool EnableModelAutoDiscovery { get; set; } = true;

    /// <summary>Seconds between model auto-discovery scans. Default: 60.</summary>
    public int ModelAutoDiscoveryIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Minutes an auto-managed model must be missing from its upstream list, or unreachable, before
    /// discovery disables it. Default: 10.
    /// </summary>
    public int ModelAutoDiscoveryOfflineMinutes { get; set; } = 10;

    /// <summary>
    /// Proxy name of the single global model every Copilot-detected context summarization is routed
    /// to, or null when none is selected. Stored in the application database beside the other
    /// runtime settings because it is a single installation-wide choice.
    /// </summary>
    /// <remarks>
    /// Copilot does not honor a per-model compaction choice: it dispatches a compaction turn against
    /// whichever of its enabled models it likes, so a per-mapping target only ever catches the model
    /// Copilot happens to pick. Acting globally is therefore the only reliable way to control which
    /// model performs Copilot's compaction, and it is why the target lives here rather than on
    /// <see cref="ModelMapping"/>. Read through <see cref="FindCopilotCompactionTarget"/>.
    /// </remarks>
    public string? CopilotCompactionModelName { get; set; }

    /// <summary>
    /// When true (default), a request detected as GitHub Copilot's own context summarization —
    /// recognized by the distinctive session-summary system prompt — is routed to the single global
    /// <see cref="CopilotCompactionModelName"/>.
    /// </summary>
    /// <remarks>
    /// This is an installation-wide switch rather than a per-mapping flag, because Copilot picks the
    /// model for its compaction turn itself and cannot be steered per model. Turning it off makes the
    /// proxy treat a detected Copilot summarization like any other client's request, which means
    /// falling through to the per-mapping <see cref="ModelMapping.RedirectManualCompaction"/> path.
    /// Has no effect when no global target is selected.
    /// </remarks>
    public bool EnableCopilotCompactionRouting { get; set; } = true;

        /// <summary>
        /// Name of the instruction set that drives every compaction summarization, or null to use the
        /// built-in summarizer prompt. One installation-wide choice, matching
        /// <see cref="CopilotCompactionModelName"/>: the compaction model is global, so its instructions
        /// are too. Resolved through <see cref="FindStoredPrompt"/>; read the text through
        /// <see cref="ResolveCompactionStoredPrompt"/> rather than dereferencing this name.
        /// </summary>
        /// <remarks>
        /// This replaces the summarizer prompt only. The reducer that merges chunk summaries keeps its
        /// own prompt, because merging and summarizing are different instructions — substituting one for
        /// the other would lose the tool-activity consolidation the reducer exists to perform.
        /// </remarks>
        public string? CompactionStoredPromptName { get; set; }

        /// <summary>
        /// Advisory ceiling, in tokens, for the summary the compaction model produces. 0 (default) means
        /// no ceiling.
        /// </summary>
        /// <remarks>
        /// Advisory rather than enforced: the figure is stated in the summarizer prompt and the model is
        /// trusted to respect it. Nothing re-summarizes a result that lands over the line, and the merge
        /// step is not size-bounded.
        /// <para>
        /// It does raise the generation cap. Summarization requests otherwise ask for a fixed small
        /// number of output tokens, so a ceiling above that would be unachievable and would truncate the
        /// summary mid-thought; the effective cap is therefore the larger of the two.
        /// </para>
        /// <para>
        /// Because the cap is reserved out of the prompt budget, a large ceiling leaves less room for the
        /// conversation and makes chunking more aggressive. That is intentional: room for a longer summary
        /// has to come from somewhere.
        /// </para>
        /// </remarks>
        public int CompactionTargetTokens { get; set; }

        public bool EnablePerformanceSampling { get; set; } = true;

        /// <summary>
        /// When true, the dashboard serves the registration API's OpenAPI document at
        /// /api/mappings/openapi.json. Default: true.
        /// </summary>
        public bool EnableRegistrationApiSpec { get; set; } = true;

        /// <summary>
        /// When true, the proxy serves a Scalar API explorer at /scalar and an OpenAPI
        /// specification at /openapi/v1/openapi.json. Default: false.
        /// </summary>
        public bool EnableApiExplorer { get; set; } = false;

        /// <summary>
        /// Folder the proxy scans on startup (and on demand) for modules to import: extracted
        /// module folders and <c>.kaeomod</c> packages alike. Null or empty disables the scan and
        /// leaves <c>KAEO_MODULE_SEED_DIRECTORY</c> as the only way to seed modules.
        /// </summary>
        public string? ModuleDirectory { get; set; }
    }

/// <summary>Maps an externally exposed proxy model name to a specific upstream server and model name.</summary>
internal sealed class ModelMapping
{
    /// <summary>
    /// Thread-safe counter for generating unique mapping IDs. Initialized from the maximum ID
    /// seen when loading from the database, so new mappings always get IDs higher than any existing one.
    /// </summary>
    private static int _nextId;

    /// <summary>
    /// Stable unique identifier for this mapping. Assigned automatically when the mapping is created
    /// or loaded from the database. Never changes for the lifetime of a mapping, so cross-mapping
    /// references (e.g. <see cref="ContextSummarizeModelId"/>) survive proxy name renames.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// Assigns the next available ID to this mapping if it doesn't already have one.
    /// Called by deserialization or database loading when Id is 0.
    /// </summary>
    internal void EnsureId()
    {
        if (Id == 0)
            Id = Interlocked.Increment(ref _nextId);
    }

    /// <summary>
    /// Updates the global ID counter to be at least as large as the given value.
    /// Called during database loading to ensure new mappings get IDs higher than any persisted one.
    /// </summary>
    internal static void TrackMaxId(int id)
    {
        int current;
        do
        {
            current = Volatile.Read(ref _nextId);
            if (id <= current)
                return;
        } while (Interlocked.CompareExchange(ref _nextId, id, current) != current);
    }

    /// <summary>When false, this mapping is hidden from discovery and ignored for request routing.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// When true, this mapping is omitted from the discovery list endpoints (<c>GET /v1/models</c>
    /// and <c>GET /api/tags</c>) so clients that auto-discover models (e.g. GitHub Copilot) do not
    /// pick it up, but the mapping remains fully usable for everything else: request routing still
    /// resolves it by name, heartbeats and SSE keep-alive still run, and it is still eligible to be
    /// selected as another mapping's compaction target. Default: false.
    /// </summary>
    /// <remarks>
    /// Discovery-only. Intentionally does not affect <see cref="AppSettings.FindModelMapping"/>,
    /// <see cref="AppSettings.ResolveModelName"/>, <c>/api/ps</c>, <c>/api/show</c>,
    /// <c>/v1/models/{id}</c>, or the manual-compaction target resolver. Use this to keep an
    /// embeddings-only model available for explicit use without it being advertised to tools that
    /// should not be picking it for chat.
    /// </remarks>
    public bool Hidden { get; set; }

        /// <summary>
        /// When true, model auto-discovery watches this mapping's upstream and switches the mapping off
        /// once its model has been unavailable for <see cref="AppSettings.ModelAutoDiscoveryOfflineMinutes"/>.
        /// Default: false, so nothing is toggled behind the operator's back until asked for.
        /// </summary>
        /// <remarks>
        /// The flag also marks this mapping as a discovery <em>source</em>: every auto-managed mapping
        /// contributes its own upstream URL, credential and upstream type to the set of endpoints the
        /// service polls.
        /// <para>
        /// Discovery only takes mappings out of service. It never creates one for a model the upstream
        /// happens to list — a model that starts on a new port would be registered under a name nobody
        /// chose — and it never switches one back on, because the address on file is the one the model
        /// left. The startup script that brings a model up owns both: it posts or patches the mapping
        /// through the registration API, which re-enables it and refreshes its heartbeat monitor.
        /// </para>
        /// <para>
        /// A mapping an operator switched off themselves is never touched in either direction.
        /// </para>
        /// </remarks>
        public bool AutoManaged { get; set; }

        /// <summary>
        /// UTC timestamp of the first discovery scan that found this auto-managed model unavailable (absent
        /// from the upstream list, or unreachable to the liveness probes), or null when it is present (or
        /// not auto-managed). Used to time the offline grace period so a single missed scan does not
        /// disable a model.
        /// </summary>
        public DateTime? AutoMissingSinceUtc { get; set; }

        /// <summary>
        /// UTC timestamp of the scan that disabled this auto-managed mapping, or null when discovery did
        /// not disable it. Distinguishes "disabled by discovery" (reported as available again when the
        /// model returns, but left off) from "disabled by an operator" (never mentioned).
        /// </summary>
        public DateTime? AutoDisabledUtc { get; set; }

        /// <summary>Human-readable reason recorded when discovery disabled this mapping.</summary>
        public string? AutoDisabledReason { get; set; }

        /// <summary>The model name as exposed by this proxy to clients (e.g. "llama3").</summary>
        [JsonPropertyName("OllamaName")]
        public string ProxyName { get; set; } = string.Empty;

    /// <summary>The actual model name to request from the upstream server (e.g. "llama-3-8b").</summary>
    [JsonPropertyName("LlamaCppName")]
    public string ModelName { get; set; } = string.Empty;

    /// <summary>
    /// When true, assistant turns that carry no content (Qwen's response-prefill shape) are dropped
    /// from the request body before it is forwarded. This is a request-side workaround only: it has
    /// no effect on how reasoning is returned, which <see cref="ThinkingMode"/> controls. Default: true.
    /// </summary>
    public bool EnableThinkingCompatibility { get; set; } = true;

    /// <summary>
    /// Capability tokens advertised for this model on the discovery endpoints (/api/tags and
    /// /v1/models), e.g. "text", "chat", "vision", "function_calling". Values are the canonical
    /// wire tokens from <see cref="ModelCapabilities"/> (see its <c>Normalize</c>); the list is
    /// emitted verbatim as the <c>capabilities</c> array. Explicit-only and default empty (opt-in) —
    /// there is no name-based inference, since upstream OpenAI-compatible /v1/models responses
    /// (e.g. Qwen Cloud) carry no metadata to infer capabilities from.
    /// </summary>
    public List<string> Capabilities { get; set; } = [];

    /// <summary>
    /// When true, this mapping participates in emitting SSE keep-alive frames to the client while
    /// waiting for upstream tokens. The global <see cref="AppSettings.EnableSseKeepAlive"/> must
    /// also be enabled. Default: true.
    /// </summary>
    /// <remarks>
    /// This is the client-facing keep-alive that prevents streaming clients from timing out during
    /// long prompt-processing or thinking phases. It is unrelated to
    /// <see cref="EnableThinkingCompatibility"/>, which only strips assistant response-prefill turns
    /// from the request body, and to the periodic liveness ping in <see cref="EnableHeartbeats"/>.
    /// </remarks>
    public bool EnableSseKeepAlive { get; set; } = true;

    /// <summary>
    /// When true, the proxy periodically pings this model's upstream to record whether it is up and
    /// reachable, at the global <see cref="AppSettings.HeartbeatIntervalSeconds"/> cadence.
    /// Default: true.
    /// </summary>
    /// <remarks>
    /// This is purely a health ping — it makes no chat request and emits nothing to any client. It is
    /// independent of <see cref="EnableSseKeepAlive"/>: turning keep-alive off must not stop the ping,
    /// and turning the ping off must not affect in-flight streaming sessions. There is deliberately no
    /// global enable switch; the ping is configured per model.
    /// </remarks>
    public bool EnableHeartbeats { get; set; } = true;

    /// <summary>Upstream API compatibility for this mapping. Defaults to OpenAI-compatible /v1.</summary>
    public UpstreamType UpstreamType { get; set; } = UpstreamType.OpenAI;

    /// <summary>
    /// When true (default), the proxy translates between the client's wire format and this
    /// mapping's <see cref="UpstreamType"/> when they differ: an OpenAI client request reaching an
    /// Ollama or Anthropic upstream is converted to that upstream's format and the reply converted
    /// back, and an Anthropic client request (/v1/messages) reaching an OpenAI upstream is likewise
    /// translated. When false, requests are forwarded to the upstream unchanged (raw passthrough),
    /// so the client must already speak the upstream's format. Turning this off never affects a
    /// mapping whose client and upstream formats already match.
    /// </summary>
    public bool EnableApiTranslation { get; set; } = true;

    /// <summary>
    /// Default <c>max_tokens</c> sent to an Anthropic upstream when the client request omits it.
    /// Anthropic requires <c>max_tokens</c> on every Messages request, so the proxy supplies this
    /// value when none is present. Only consulted for <see cref="UpstreamType.Anthropic"/> mappings.
    /// </summary>
    public int AnthropicMaxTokens { get; set; } = 4096;

    /// <summary>
    /// The <c>anthropic-version</c> header value sent to an Anthropic upstream. Defaults to the
    /// stable Messages API version. Only consulted for <see cref="UpstreamType.Anthropic"/> mappings.
    /// </summary>
    public string AnthropicApiVersion { get; set; } = "2023-06-01";

    /// <summary>
    /// Controls how upstream "thinking"/reasoning text is surfaced to clients. Some providers
    /// (e.g. Qwen Cloud's older response format) embed reasoning inside the normal <c>content</c>
    /// field wrapped in <c>&lt;think&gt;...&lt;/think&gt;</c> tags, which modern clients such as
    /// Visual Studio cannot roll into a dedicated thinking box. When set to
    /// <see cref="ThinkingMode.MoveToReasoningContent"/>, the proxy strips those tags out of
    /// <c>content</c> and re-emits the enclosed text as <c>reasoning_content</c> (for both
    /// streaming and non-streaming responses) so clients can render a collapsible thinking panel.
    /// <see cref="ThinkingMode.StripFromOutput"/> drops the thinking text from the client-facing
    /// answer entirely (it remains in captured logs). Defaults to
    /// <see cref="ThinkingMode.LeaveInline"/> (pass responses through unchanged).
    /// </summary>
    public ThinkingMode ThinkingMode { get; set; } = ThinkingMode.LeaveInline;

    /// <summary>
    /// Optional name of a centrally stored <see cref="StoredCredential"/> whose secret is used as
    /// the bearer API key for this mapping. Leave null for local upstreams that do not require
    /// authentication.
    /// </summary>
    public string? CredentialName { get; set; }

    /// <summary>
    /// Upstream base URL for this mapping (e.g. "http://192.168.1.10:8080"). Required.
    /// Each mapping must specify its own upstream server.
    /// </summary>
    public string UpstreamUrl { get; set; } = string.Empty;

    /// <summary>
    /// Request timeout in seconds for this mapping. Default: 300 seconds if not specified or zero.
    /// </summary>
    public int UpstreamTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Extra attempts when the upstream refuses the connection outright (connection refused, host
    /// unreachable). These failures happen before the request reaches the upstream, so retrying is
    /// safe even for non-idempotent chat posts and rides out a brief upstream restart. 0 disables.
    /// Default: 2.
    /// </summary>
    public int UpstreamConnectRetries { get; set; } = 2;

    /// <summary>
    /// Base delay in milliseconds between connect-retry attempts; it doubles with each attempt
    /// (1s, 2s, 4s...). Default: 1000.
    /// </summary>
    public int UpstreamConnectRetryBackoffMs { get; set; } = 1000;

    /// <summary>
    /// Repeat penalty for compatible upstreams. 1.0 is neutral/no penalty. Used when
    /// <see cref="RepeatPenaltyPriority"/> is <see cref="SamplingPriority.Proxy"/> and as the
    /// Test Console default.
    /// </summary>
    public double RepeatPenalty { get; set; } = 1.0;

    /// <summary>
    /// Controls which temperature wins in upstream requests for this model.
    /// <see cref="SamplingPriority.ClientApp"/> passes the client's value through (omitted when
    /// the client sent none); <see cref="SamplingPriority.Proxy"/> always sends
    /// <see cref="Temperature"/>, overriding the client; <see cref="SamplingPriority.Provider"/>
    /// omits the field entirely so hosted providers keep their platform-configured value.
    /// Defaults to <see cref="SamplingPriority.ClientApp"/>.
    /// </summary>
    public SamplingPriority TemperaturePriority { get; set; } = SamplingPriority.ClientApp;

    /// <summary>
    /// Controls which repeat penalty wins in upstream requests for this model.
    /// <see cref="SamplingPriority.ClientApp"/> passes the client's value through (omitted when
    /// the client sent none); <see cref="SamplingPriority.Proxy"/> always sends
    /// <see cref="RepeatPenalty"/>, overriding the client; <see cref="SamplingPriority.Provider"/>
    /// omits the field entirely so hosted providers keep their platform default.
    /// Defaults to <see cref="SamplingPriority.ClientApp"/>.
    /// </summary>
    public SamplingPriority RepeatPenaltyPriority { get; set; } = SamplingPriority.ClientApp;

    /// <summary>
    /// Default temperature to use for this model in the Test Console. Upstream proxy requests keep their client-supplied value.
    /// </summary>
    public double Temperature { get; set; } = 0.7;

    /// <summary>
    /// Controls which reasoning_effort wins in upstream requests for this model.
    /// <see cref="SamplingPriority.ClientApp"/> passes the client's value through unchanged;
    /// <see cref="SamplingPriority.Proxy"/> always sends <see cref="ReasoningEffort"/>,
    /// overriding (or injecting for) the client; <see cref="SamplingPriority.Provider"/>
    /// omits the field entirely so hosted providers keep their platform default.
    /// Defaults to <see cref="SamplingPriority.ClientApp"/>.
    /// </summary>
    public SamplingPriority ReasoningEffortPriority { get; set; } = SamplingPriority.ClientApp;

    /// <summary>
    /// The reasoning_effort value sent to the upstream when <see cref="ReasoningEffortPriority"/>
    /// is <see cref="SamplingPriority.Proxy"/>. Null/empty sends nothing (falls back to pass-through).
    /// Should be one of <see cref="ReasoningEffortValues"/>.
    /// </summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>
    /// Reasoning effort values this model supports, in priority order (highest priority first).
    /// Informational for upstreams that accept a list of available reasoning efforts; the value
    /// actually sent is controlled by <see cref="ReasoningEffortPriority"/> and
    /// <see cref="ReasoningEffort"/>. Empty disables reasoning effort handling.
    /// </summary>
    public List<string> ReasoningEffortValues { get; set; } = [];

    /// <summary>
    /// Wire formats emitted when the proxy injects <see cref="ReasoningEffort"/> under
    /// <see cref="SamplingPriority.Proxy"/> priority; any combination of flags may be selected
    /// and each selected format is written into the upstream request. Ignored for the other
    /// priorities: Client App passes the client's fields through unchanged and Provider omits
    /// them. Defaults to <see cref="ReasoningEffortFormat.Legacy"/>. Injected values are always
    /// lowercased because OpenAI-style providers expect lowercase effort levels.
    /// </summary>
    public ReasoningEffortFormat ReasoningEffortFormat { get; set; } = ReasoningEffortFormat.Legacy;

    /// <summary>
    /// Optional name of the instruction set to inject into requests for this model.
    /// When specified, the instructions will be prepended to the conversation.
    /// </summary>
    public string? StoredPromptName { get; set; }

    /// <summary>
    /// Optional ID of another proxy model to route context-summarize /compact requests to.
    /// When a request is detected as a Copilot /compact summary request (identified by its
    /// distinctive session-summary system prompt) and this mapping has a smaller/faster compact
    /// model configured, the request is transparently redirected to that model — its upstream,
    /// sampling, and instruction-set settings all apply. Leave null to handle compact requests
    /// with this model itself. References by ID survive proxy name renames.
    /// </summary>
    /// <remarks>
    /// Do not read this directly to route a request. The ID is a surrogate key that can end up
    /// belonging to a different mapping, after which it still resolves — just to the wrong model.
    /// Always go through <see cref="AppSettings.FindContextSummarizeTarget"/>, which resolves the
    /// stored proxy name first and falls back to this ID.
    /// </remarks>
    public int? ContextSummarizeModelId { get; set; }

    /// <summary>
    /// Proxy name of the compaction target, stored alongside <see cref="ContextSummarizeModelId"/>
    /// and resolved ahead of it by <see cref="AppSettings.FindContextSummarizeTarget"/>. This is the
    /// name the user picked in the dialog, so it says which model compaction goes to even when the
    /// ID has been reassigned. Null when no target is configured.
    /// </summary>
    public string? ContextSummarizeModelName { get; set; }

    /// <summary>
    /// When true, captured request bodies for this model are replaced with a redaction marker.
    /// Global CollectRequestDetails must also be enabled for any request body to be stored.
    /// </summary>
    /// <remarks>
    /// Off by default. Enabling request and response capture is the user's decision that bodies
    /// should exist; silently replacing them with a marker made capture look broken. Sensitive
    /// fields are still masked by <see cref="RedactSensitiveJsonFields"/>, which stays on.
    /// </remarks>
    public bool RedactRequestBodies { get; set; }

    /// <summary>
    /// When true, captured response bodies for this model are replaced with a redaction marker.
    /// Global CollectResponseDetails must also be enabled for any response body to be stored.
    /// </summary>
    /// <remarks>
    /// Off by default, for the same reason as <see cref="RedactRequestBodies"/>.
    /// </remarks>
    public bool RedactResponseBodies { get; set; }

    /// <summary>
    /// When true, known sensitive JSON fields such as authorization, API keys, tokens, secrets, and
    /// passwords are redacted. Prompt/message content is left intact so captured bodies remain useful
    /// for diagnostics. Applies when body-level redaction is disabled but detail capture is enabled.
    /// </summary>
    public bool RedactSensitiveJsonFields { get; set; } = true;

    /// <summary>
    /// Model context window size in tokens. When 0 (default), uses <see cref="DefaultContextWindowTokens"/>.
    /// Override per-model if the auto-default is incorrect (e.g., qwen-max is 32K, qwen-long is 10M).
    /// This value is advertised to clients via /api/show model_info and used by clients like GitHub Copilot
    /// to determine context compaction thresholds.
    /// </summary>
    public int ContextWindowTokens { get; set; }

    /// <summary>
    /// Default context window when <see cref="ContextWindowTokens"/> is not explicitly set (0).
    /// Conservative fallback that works for most models; override per-model if needed.
    /// </summary>
    public const int DefaultContextWindowTokens = 131072;

    /// <summary>
    /// Returns the effective context window for this mapping: the explicit value if set, otherwise the default.
    /// </summary>
    public int GetEffectiveContextWindow() => ContextWindowTokens > 0 ? ContextWindowTokens : DefaultContextWindowTokens;

    /// <summary>
    /// Returns the context window to use when sizing compaction chunks: the explicit value if set,
    /// otherwise the caller-provided fallback. Used by the compaction service to avoid overestimating
    /// the compact model's capacity when its window is not explicitly configured.
    /// </summary>
    /// <param name="fallbackTokens">
    /// Conservative cap to use when <see cref="ContextWindowTokens"/> is 0. Typically the global
    /// <see cref="AppSettings.CompactionFallbackContextTokens"/> setting.
    /// </param>
    public int GetCompactionContextWindow(int fallbackTokens) =>
        ContextWindowTokens > 0 ? ContextWindowTokens : fallbackTokens;

    /// <summary>
    /// Proactive context-overflow threshold as a percentage of the effective context window (1–100).
    /// When the proxy estimates the incoming request exceeds this percentage of the context window,
    /// it returns 413 immediately without calling upstream. 0 disables (default).
    /// </summary>
    public int ProactiveOverflowPercent { get; set; }

    /// <summary>
    /// Proactive context-overflow threshold as an absolute token count.
    /// When set (> 0), takes precedence over <see cref="ProactiveOverflowPercent"/>.
    /// 0 disables (default).
    /// </summary>
    public int ProactiveOverflowTokens { get; set; }

    /// <summary>
    /// Which API paths participate in automatic context compaction. When the proxy estimates
    /// that the incoming request exceeds the proactive overflow threshold it summarizes the
    /// conversation with the compaction target before forwarding. <see cref="AutoCompactPaths.None"/>
    /// (default) disables automatic compaction entirely, and no threshold or compaction target
    /// also disables it, so the default behavior is to let the model handle context itself.
    /// </summary>
    public AutoCompactPaths AutoCompactPaths { get; set; } = AutoCompactPaths.None;

    /// <summary>
    /// When true, manual compaction requests (POST /v1/chat/completions/compact and
    /// POST /v1/responses/compact) for this model are routed to the configured compaction
    /// target (<see cref="ContextSummarizeModelId"/>). When false (default), the request is
    /// forwarded to this model's own upstream instead and the model produces the summary.
    /// Redirection only applies when this is true AND a valid compaction target is selected;
    /// with the target set to (None) the request always goes to the original model.
    /// </summary>
    public bool RedirectManualCompaction { get; set; }

    /// <summary>
    /// When true, the proxy makes OpenAI-compatible streaming responses strictly well-formed for
    /// clients built on Microsoft.Extensions.AI (e.g. Visual Studio Copilot): it strips the
    /// <c>stream_options</c> block from the upstream-bound request, guarantees the stream ends with
    /// a <c>data: [DONE]</c> terminator, synthesizes the terminal <c>usage</c> chunk when the client
    /// asked for one, and reports post-header failures as an SSE error frame instead of a silent
    /// close. Default: true.
    /// </summary>
    /// <remarks>
    /// These clients await a terminal stream event and hang indefinitely when one never arrives.
    /// The upstream <c>/v1</c> surface does not always emit <c>[DONE]</c>, and many local servers
    /// reject or ignore <c>stream_options</c>, so the proxy takes responsibility for both ends of the
    /// contract. Unrelated to <see cref="EnableSseKeepAlive"/>, which only holds the connection open.
    /// </remarks>
    public bool EnableCopilotCompatibility { get; set; } = true;

    /// <summary>
    /// When true, a client's own <c>Authorization</c> header is relayed to this mapping's upstream when
    /// the mapping has no credential of its own. Default: false.
    /// </summary>
    /// <remarks>
    /// The passthrough path copies every inbound header except the hop-by-hop and spoofing-prone ones,
    /// so without this flag a client's bearer token would be handed to whatever base URL the mapping
    /// points at — an exfiltration primitive once the listener is bound to anything wider than
    /// <c>localhost</c>. The request log already redacts <c>Authorization</c>, so the audit trail treats
    /// it as sensitive; forwarding it opt-in keeps the outbound copy under the same discipline.
    /// <para>
    /// Only ever consulted when the mapping has no configured credential: a mapping-level key always
    /// wins, so a correctly configured upstream is never shadowed by a client token regardless of this
    /// flag. Enable it for a mapping whose upstream expects the caller's own key (e.g. a client-supplied
    /// subscription credential) and leave it off for third-party base URLs.
    /// </para>
    /// </remarks>
    public bool ForwardClientAuthorization { get; set; }

    /// <summary>
    /// When true, the proxy injects <c>stream_options: {"include_usage": true}</c> into the
    /// upstream-bound request for this mapping so the upstream reports real token counts (e.g. LM
    /// Studio, which only emits usage when asked). Default: false.
    /// </summary>
    /// <remarks>
    /// Per-model opt-in companion to the global <see cref="RuntimeSettings.EnableIncludeUsage"/>:
    /// injection is effective when either the global setting or this flag is on, so the global
    /// setting stays the master switch and this flag turns it on for a single model. When injected,
    /// any <c>stream_options</c> block the client sent is replaced, so a client cannot defeat the
    /// setting with <c>include_usage: false</c>.
    /// </remarks>
    public bool EnableIncludeUsage { get; set; }

    // ── Decision flow ─────────────────────────────────────────────────────────
    // A flow mapping is a composite model: requests to it run through the named flow's step graph
    // in Services/DecisionFlowRunner instead of straight to one upstream. Flows are named, reusable
    // records in their own table; FlowId points at one, so several mappings can share a graph.
    // Null means the mapping is a plain model.

    /// <summary>What kind of upstream model this mapping points at. Defaults to plain LLM.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<ModelType>))]
    public ModelType ModelType { get; set; } = ModelType.Llm;

    /// <summary>The named flow this mapping runs when it is a decision mapping, else null.</summary>
    public int? FlowId { get; set; }

    /// <summary>
    /// Resolves the effective proactive overflow threshold in tokens, or 0 if the feature is disabled.
    /// Absolute token count takes precedence over percentage.
    /// </summary>
    public int GetProactiveOverflowThreshold() => ResolveProactiveOverflowThreshold(
        ProactiveOverflowTokens, ProactiveOverflowPercent, GetEffectiveContextWindow());

    /// <summary>
    /// The single authority for the proactive overflow threshold rule: an explicit absolute token
    /// count wins, otherwise the percentage is applied to the supplied context window, otherwise
    /// there is no threshold. Returns 0 when neither input is set.
    /// </summary>
    /// <remarks>
    /// Takes the three inputs as raw values rather than reading them off an instance so a caller
    /// holding uncommitted values — the settings dialog previewing what the current control state
    /// would do — computes the threshold through the same rule the proxy enforces. Without this the
    /// dialog carried its own copy of the "absolute beats percentage" logic, which is precisely how
    /// a help label ends up disagreeing with the gate it claims to describe.
    /// </remarks>
    /// <param name="absoluteTokens">Explicit token threshold; takes precedence when positive.</param>
    /// <param name="percent">Percentage of <paramref name="contextWindow"/>; ignored when 0 or less.</param>
    /// <param name="contextWindow">Effective context window in tokens to apply the percentage to.</param>
    public static int ResolveProactiveOverflowThreshold(int absoluteTokens, int percent, int contextWindow)
    {
        if (absoluteTokens > 0)
            return absoluteTokens;
        if (percent > 0)
            return (int)((long)contextWindow * percent / 100);
        return 0;
    }

    /// <summary>
    /// Returns whether automatic compaction is configured for <paramref name="requestPath"/>.
    /// This is the single authority every compaction call site must consult so the path gates
    /// cannot drift apart. <see cref="AutoCompactPaths.None"/> disables compaction; the
    /// <see cref="AutoCompactPaths.ProxyOnly"/> wildcard matches every path; the named paths
    /// match only themselves.
    /// </summary>
    /// <param name="requestPath">
    /// The path the current request arrived on. Callers pass a single named flag
    /// (<see cref="AutoCompactPaths.Ollama"/> or <see cref="AutoCompactPaths.OpenAI"/>), never a
    /// combination.
    /// </param>
    public bool IsAutoCompactActiveFor(AutoCompactPaths requestPath)
    {
        if (AutoCompactPaths == AutoCompactPaths.None)
            return false;

        // ProxyOnly is a wildcard: the proxy summarizes on any path it handles.
        if (AutoCompactPaths == AutoCompactPaths.ProxyOnly)
            return true;

        return (AutoCompactPaths & requestPath) != 0;
    }

    /// <summary>
    /// Creates a deep copy of this ModelMapping instance with all properties cloned,
    /// preserving the stable <see cref="Id"/> so cross-mapping references (e.g.
    /// <see cref="ContextSummarizeModelId"/>) remain valid across clones. When the source has not
    /// been assigned an <see cref="Id"/> yet (<c>0</c>), the clone receives a fresh one so every
    /// mapping published through <see cref="AppSettings.Clone"/> is referenceable by cross-mapping
    /// links. Call <see cref="AssignNewId"/> on the result when a truly independent mapping is
    /// needed (e.g. duplicating a row).
    /// </summary>
    public ModelMapping Clone()
    {
        ModelMapping clone = new()
        {
            Id = Id,
            IsEnabled = IsEnabled,
            Hidden = Hidden,
            AutoManaged = AutoManaged,
            AutoMissingSinceUtc = AutoMissingSinceUtc,
            AutoDisabledUtc = AutoDisabledUtc,
            AutoDisabledReason = AutoDisabledReason,
            ProxyName = ProxyName,
            ModelName = ModelName,
            EnableThinkingCompatibility = EnableThinkingCompatibility,
            Capabilities = [.. Capabilities],
            EnableSseKeepAlive = EnableSseKeepAlive,
            EnableHeartbeats = EnableHeartbeats,
            CredentialName = CredentialName,
            UpstreamType = UpstreamType,
            EnableApiTranslation = EnableApiTranslation,
            AnthropicMaxTokens = AnthropicMaxTokens,
            AnthropicApiVersion = AnthropicApiVersion,
            ThinkingMode = ThinkingMode,
            UpstreamUrl = UpstreamUrl,
            UpstreamTimeoutSeconds = UpstreamTimeoutSeconds,
            UpstreamConnectRetries = UpstreamConnectRetries,
            UpstreamConnectRetryBackoffMs = UpstreamConnectRetryBackoffMs,
            RepeatPenalty = RepeatPenalty,
            TemperaturePriority = TemperaturePriority,
            RepeatPenaltyPriority = RepeatPenaltyPriority,
            Temperature = Temperature,
            ReasoningEffortPriority = ReasoningEffortPriority,
            ReasoningEffort = ReasoningEffort,
            ReasoningEffortValues = [.. ReasoningEffortValues],
            ReasoningEffortFormat = ReasoningEffortFormat,
            StoredPromptName = StoredPromptName,
            ContextSummarizeModelId = ContextSummarizeModelId,
            ContextSummarizeModelName = ContextSummarizeModelName,
            RedactRequestBodies = RedactRequestBodies,
            RedactResponseBodies = RedactResponseBodies,
            RedactSensitiveJsonFields = RedactSensitiveJsonFields,
            ContextWindowTokens = ContextWindowTokens,
            ProactiveOverflowPercent = ProactiveOverflowPercent,
            ProactiveOverflowTokens = ProactiveOverflowTokens,
            AutoCompactPaths = AutoCompactPaths,
            RedirectManualCompaction = RedirectManualCompaction,
            EnableCopilotCompatibility = EnableCopilotCompatibility,
            ForwardClientAuthorization = ForwardClientAuthorization,
            EnableIncludeUsage = EnableIncludeUsage,
            ModelType = ModelType,
            FlowId = FlowId,
        };

        clone.EnsureId();
        return clone;
    }

    /// <summary>
    /// Replaces this mapping's stable <see cref="Id"/> with a freshly generated unique one.
    /// Used when duplicating a mapping so the copy becomes an independent mapping.
    /// </summary>
    internal void AssignNewId()
    {
        Id = Interlocked.Increment(ref _nextId);
    }
}

/// <summary>Logging configuration persisted inside settings.jsonc.</summary>
internal sealed class LoggingSettings
{
    /// <summary>
    /// The level names a minimum-level setting accepts, ascending. AppLogger parses these, and the
    /// desktop's two dropdowns and the dashboard's two pickers all offer exactly this list, so it
    /// lives here rather than being repeated in each UI.
    /// </summary>
    public static IReadOnlyList<string> LevelNames { get; } =
        ["Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];

    /// <summary>True when the value is one of <see cref="LevelNames"/> (any casing).</summary>
    public static bool IsKnownLevel(string? level)
        => level is not null && LevelNames.Any(n => n.Equals(level, StringComparison.OrdinalIgnoreCase));

    /// <summary>Minimum Serilog level: Verbose, Debug, Information, Warning, Error, Fatal. Min: Verbose, Max: Fatal.</summary>
    public string MinimumLevel { get; set; } = "Information";

    /// <summary>
    /// Minimum Serilog level for periodic upstream heartbeat (liveness ping) failures:
    /// Verbose, Debug, Information, Warning, Error, Fatal. Default: Debug.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="MinimumLevel"/> because these failures are qualitatively different
    /// from the rest of the log. A heartbeat fires on a timer for every enabled model, so an upstream
    /// that is simply down — or a model that is intentionally not running — produces a failure and a
    /// full stack trace every interval, indefinitely. At the default Information level that is the
    /// overwhelming majority of the log, which buries the entries that actually need attention and can
    /// roll a crash report out of existence before anyone reads it.
    /// <para>
    /// Nothing is lost by raising this threshold: each model's last status, failure count, last probe
    /// time, and last error are already recorded per model and shown on the Heartbeats tab, so the
    /// information remains available without being logged repeatedly.
    /// </para>
    /// <para>
    /// Default Debug keeps a failed probe available while debugging without cluttering normal
    /// operation, where it stays at Information.
    /// </para>
    /// </remarks>
    public string HeartbeatMinimumLevel { get; set; } = "Debug";

    /// <summary>
    /// Maximum size of a single app-log file before rolling. Despite the <c>Mb</c> suffix the
    /// value is interpreted as mebibytes (multiplied by 1024×1024); the suffix is kept so
    /// existing settings files continue to deserialize. Min: 1, Max: 1000.
    /// </summary>
    public int AppLogFileSizeLimitMb { get; set; } = 10;

    /// <summary>Number of rolled app-log files to retain (oldest deleted first). Min: 1, Max: 999.</summary>
    public int AppLogRetainedFileCount { get; set; } = 7;

    /// <summary>
    /// Request-log growth is controlled by retention cleanup instead of database-file archiving.
    /// This setting is no longer used by the SQLite-backed database.
    /// </summary>
    public int RequestLogFileSizeLimitMb { get; set; } = 50;

    /// <summary>
    /// Full path of the active SQLite application database file. Empty uses the default path under the application Data directory.
    /// </summary>
    public string ApplicationDatabasePath { get; set; } = string.Empty;

    /// <summary>
    /// How long to retain request log entries before they are automatically deleted.
    /// Set to 0 to keep entries forever. Default: 72 hours (3 days).
    /// </summary>
    public int LogRetentionHours { get; set; } = 72;

    /// <summary>
    /// How many of the newest in-memory request log entries retain their request/response body
    /// strings. Older entries keep their metadata but their bodies are dropped to bound memory.
    /// 0 keeps no bodies at all. Min: 0, Max: <see cref="AppSettings.MaxLogEntries"/> (clamped in
    /// Normalize). Default: 100. Consumed by the in-memory request log store.
    /// </summary>
    public int MaxLogEntriesWithBodies { get; set; } = 100;

    /// <summary>
    /// Root directory for all log output. Under the data root, which is the executable's own
    /// <c>Data</c> folder for portable deployment unless <c>KAEO_DATA_DIRECTORY</c> relocates it.
    /// </summary>
    public string LogDirectory { get; set; } = DataLayout.LogDirectory;

    public string GetApplicationDatabasePath()
    {
        if (!string.IsNullOrWhiteSpace(ApplicationDatabasePath))
            return ApplicationDatabasePath;

        return DataLayout.DatabasePath;
    }
}

/// <summary>
/// Configuration for the cross-platform web dashboard (ASP.NET Core / Kestrel host serving the
/// jQuery/AJAX UI). Every value here is config-driven so the dashboard can be retargeted without a
/// rebuild. HTTP is the default so HTTPS can be terminated at a load balancer; set <see cref="Scheme"/>
/// to "Https" and supply a certificate to terminate TLS in-process instead.
/// </summary>
internal sealed class WebDashboardSettings
{
    /// <summary>Whether the web dashboard host starts with the engine. Default: true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Port the dashboard listens on. 0 (the default) means "the proxy <c>ListenPort</c> + 1" so the
    /// dashboard tracks the proxy port automatically; set an explicit port to pin it.
    /// </summary>
    public int Port { get; set; } = 0;

    /// <summary>
    /// Address the dashboard binds to. Default "localhost" keeps it local-only; use "0.0.0.0" to
    /// expose it on the network (pair with HTTPS when you do). The dashboard requires a
    /// username/password sign-in unless <see cref="RequireLogin"/> is turned off; proxy API keys
    /// never grant dashboard access.
    /// </summary>
    public string ListenAddress { get; set; } = "localhost";

    /// <summary>
    /// When true (the default), every dashboard page and API call requires a dashboard
    /// username/password session. Turn off to make the login screen optional: the dashboard then
    /// serves everyone who can reach it with full admin access — only do that on a trusted,
    /// loopback-only or otherwise protected network. Applies immediately, no restart needed.
    /// </summary>
    public bool RequireLogin { get; set; } = true;

    /// <summary>
    /// URL scheme: "Http" (default) or "Https". HTTP is the default so TLS can be terminated at a
    /// load balancer; choose "Https" to terminate TLS in Kestrel using the certificate below.
    /// </summary>
    public string Scheme { get; set; } = "Http";

    /// <summary>
    /// Name of a stored credential (<see cref="AppSettings.Credentials"/>) that supplies the HTTPS
    /// certificate when <see cref="Scheme"/> is "Https". The credential's <c>Certificate</c> field
    /// holds either a PFX/PKCS#12 file encoded as base64 or a PEM certificate (paired with the
    /// credential's <c>PrivateKey</c>); the credential's <c>Secret</c> is the PFX password, if any.
    /// Preferred over <see cref="CertificatePath"/> because the material is encrypted at rest and
    /// managed alongside every other credential.
    /// </summary>
    public string? CertificateCredentialName { get; set; }

    /// <summary>
    /// Path to a PFX/PKCS#12 certificate used when <see cref="Scheme"/> is "Https" and
    /// <see cref="CertificateCredentialName"/> is not set. Null/empty uses the ASP.NET Core
    /// development certificate (development only).
    /// </summary>
    public string? CertificatePath { get; set; }

    /// <summary>
    /// Password for <see cref="CertificatePath"/>. Prefer referencing a stored credential rather than
    /// writing a plaintext password here; null means an unprotected certificate.
    /// </summary>
    public string? CertificatePassword { get; set; }

    /// <summary>Resolves the effective listen port, falling back to the proxy port + 1 when unset.</summary>
    public int GetEffectivePort(int proxyListenPort) => Port > 0 ? Port : proxyListenPort + 1;
}

/// <summary>
/// Proxy access security. Users and their API keys live in the application database (dashboard
/// Users tab); this section only controls enforcement. With <see cref="RequireApiKey"/> off the
/// proxy stays open, but a request that presents a known key still gets that key's per-model
/// restrictions applied.
/// </summary>
internal sealed class ProxySecuritySettings
{
    /// <summary>
    /// When true, every proxy request (except the "/" health probe, /api/version, and CORS
    /// preflight) must present a valid, enabled user's API key via <c>Authorization: Bearer</c>
    /// or <c>x-api-key</c>. Default: true — the proxy is locked until an operator deliberately
    /// turns the requirement off (both GUIs require an explicit acknowledgement to do so).
    /// </summary>
    public bool RequireApiKey { get; set; } = true;

    /// <summary>
    /// Longest lifetime, in days, that a user holding the Self-Service Tokens role may ask for when
    /// minting or renewing a key from their own Profile dialog. A request for more is clamped to this
    /// value rather than rejected, so the GUI never has to guess the ceiling. Administrators are
    /// not bound by it. Default: 120 days.
    /// </summary>
    public int MaxSelfIssuedKeyDays { get; set; } = 120;

    /// <summary>
    /// API keys that have not authenticated a request for this many days are deleted automatically,
    /// with the removal recorded in the system log so a vanished key can be explained. Keys that
    /// have never been used are measured from creation. Set to 0 to keep keys forever. Default: 30.
    /// </summary>
    public int UnusedKeyRetentionDays { get; set; } = 30;
}

/// <summary>Persisted application settings.</summary>
internal sealed class AppSettings
{
    // Resolved from the environment-aware data root so KAEO_DATA_DIRECTORY relocates the whole
    // persisted tree, this file included. See DataLayout.
    private static readonly string _settingsPath = DataLayout.SettingsPath;

    // Read: allow // and /* */ comments so the annotated template remains valid.
    private static readonly JsonSerializerOptions _readOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
    };

    // Write: indented JSON used when serialising back (comments stripped, that is fine).
    private static readonly JsonSerializerOptions _writeOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Port this proxy listens on (Ollama default: 11434). Min: 1, Max: 65535.</summary>
    public int ListenPort { get; set; } = 11434;

    /// <summary>
    /// IP address to bind the listener to. Use "localhost" (127.0.0.1), "0.0.0.0" (all interfaces), 
    /// or a specific IP address. Note: Binding to "0.0.0.0" or specific IPs may require admin rights 
    /// or netsh urlacl reservation. Default: "localhost".
    /// </summary>
    public string ListenAddress { get; set; } = "localhost";

    /// <summary>
    /// Maximum allowed request body size in bytes. Requests with a body larger than this are
    /// rejected with 413 Payload Too Large before being buffered, protecting the proxy from
    /// memory-exhaustion attacks. Default: 10 MB.
    /// </summary>
    public long MaxRequestBodyBytes { get; set; } = 10L * 1024 * 1024;

    /// <summary>
    /// Maximum number of concurrent in-flight proxy requests. When this many requests are being
    /// processed, additional incoming requests are rejected with 503 Service Unavailable instead of
    /// queueing without bound. Default: 64.
    /// </summary>
    public int MaxConcurrentRequests { get; set; } = 64;

    /// <summary>
    /// When true, the proxy emits permissive CORS headers (Access-Control-Allow-Origin: *) and
    /// answers OPTIONS preflight requests, allowing browser-based clients to call it directly.
    /// Default: false. Keep false when the proxy is only reached backend-to-backend (e.g. behind a
    /// load balancer/WAF), since a wildcard CORS policy lets any webpage drive the proxy from a browser.
    /// </summary>
    public bool EnableCors { get; set; } = false;

    /// <summary>
    /// Free-form label identifying the TeamCity build this deployment came from, shown on the
    /// dashboard's Build card next to the assembly version. Purely informational: nothing reads it,
    /// nothing validates it, and any value — including null or an absent property — is accepted.
    /// </summary>
    /// <remarks>
    /// Persisted in settings.jsonc (not the runtime-settings row) so a release pipeline can stamp it
    /// at deploy time, and so it survives a database reset. Builds moving to TeamCity still get an
    /// auto-incremented assembly version from MSBuild; this is the human-facing counterpart that
    /// names the CI build that produced the binaries.
    /// </remarks>
    public string? TeamCityVersion { get; set; }

    /// <summary>
    /// Free-form label identifying the Octopus release/deployment that installed this build, shown on
    /// the dashboard's Build card. Informational only: any value, including null or an absent
    /// property, is accepted.
    /// </summary>
    /// <remarks>
    /// Kept separate from <see cref="TeamCityVersion"/> because the two answer different questions —
    /// "which build is this binary" versus "which release deployed it" — and a single build is
    /// normally promoted through several releases.
    /// </remarks>
    public string? OctopusVersion { get; set; }

    /// <summary>Model name mappings loaded from the application database at startup.</summary>
    [JsonIgnore]
    public List<ModelMapping> ModelMappings { get; set; } = [];

    /// <summary>Named, reusable decision flows loaded from the application database at startup.</summary>
    [JsonIgnore]
    public List<FlowRecord> Flows { get; set; } = [];

    /// <summary>Named instruction sets loaded from the application database at startup.</summary>
    [JsonIgnore]
    public List<StoredPrompt> StoredPrompts { get; set; } = [];

    /// <summary>Named credentials (secrets) loaded from the application database at startup.</summary>
    [JsonIgnore]
    public List<StoredCredential> Credentials { get; set; } = [];

    /// <summary>
    /// Stable sync root for <see cref="Credentials"/>. The UI thread mutates the list (add/remove)
    /// while module secret providers snapshot it on MCP worker threads; both sides lock this object
    /// so a snapshot never observes a torn list. The root is independent of the list instance so it
    /// remains valid even when the whole list is replaced at startup.
    /// </summary>
    [JsonIgnore]
    public object CredentialsSyncRoot { get; } = new();

    /// <summary>
    /// Process-wide sync root for <see cref="ModelMappings"/>. The web dashboard, the model
    /// auto-discovery service, and the Windows grid all rewrite the same list from different
    /// threads, and the whole list is replaced on commit rather than mutated in place, so the lock
    /// object cannot live on the instance — a replacement list would carry a different one. Static
    /// for the same reason <see cref="CredentialsSyncRoot"/> exists: the mapping list is a
    /// process-wide singleton even though it is reachable from several <see cref="AppSettings"/>
    /// clones.
    /// </summary>
    internal static readonly object ModelMappingsSyncRoot = new();

    /// <summary>Maximum number of log entries to keep in memory. Min: 10, Max: 100000.</summary>
    public int MaxLogEntries { get; set; } = 500;

    /// <summary>Automatically start the proxy when the application launches. Default: true.</summary>
    [JsonIgnore]
    public bool AutoStartProxy { get; set; } = true;

    /// <summary>Open the dashboard window on startup instead of starting minimised to tray. Default: false.</summary>
    [JsonIgnore]
    public bool StartWithDashboardOpen { get; set; } = false;

    /// <summary>
    /// When true (the default), more than one instance of the application may run simultaneously
    /// (e.g. several proxy configurations side-by-side, each with its own ports and web dashboard).
    /// Set to false to restore the single-instance lock: a second launch displays a message and
    /// exits. Managed in the Settings tab of either GUI; takes effect on the next launch.
    /// </summary>
    [JsonIgnore]
    public bool AllowMultipleInstances { get; set; } = true;

    /// <summary>
    /// When true, the application re-launches itself elevated (UAC prompt) at startup so http.sys
    /// accepts non-localhost listener bindings (e.g. 0.0.0.0) without a manual "Run as
    /// administrator". Ignored in debug builds. Takes effect on the next launch. Default: false.
    /// </summary>
    [JsonIgnore]
    public bool RunAsAdministrator { get; set; } = false;

    /// <summary>
    /// When true, show a notification dialog the first time the main window is closed to the tray.
    /// Users can disable it from that dialog. Default: true.
    /// </summary>
    [JsonIgnore]
    public bool ShowCloseToTrayNotification { get; set; } = true;

    /// <summary>
    /// When true, the raw request body is captured into each <see cref="RequestLog"/> entry.
    /// Useful for debugging but increases memory and storage usage. Default: false.
    /// </summary>
    [JsonIgnore]
    public bool CollectRequestDetails { get; set; } =
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>
    /// When true, the assembled LLM response text is captured into each <see cref="RequestLog"/> entry.
    /// For streaming responses this accumulates all chunks into a single string.
    /// Useful for debugging but increases memory and storage usage. Default: false.
    /// </summary>
    [JsonIgnore]
    public bool CollectResponseDetails { get; set; } =
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>
    /// When true, each request log entry captures the proxy's before/after transformation:
    /// the raw upstream response body and a human-readable summary of every settings-driven
    /// override applied for the model (temperature, repeat_penalty, instruction-set
    /// injection, reasoning effort, model rewrite). Purely additive: it does not alter
    /// <see cref="CollectRequestDetails"/> / <see cref="CollectResponseDetails"/> behavior.
    /// Default: false.
    /// </summary>
    [JsonIgnore]
    public bool DebugMode { get; set; } = false;

    /// <summary>
    /// Which categories of non-model request are captured into the Non-proxied log. Independently
    /// toggleable per category so routine noise (a health poller hitting <c>HEAD /</c> every few
    /// seconds) can be silenced without hiding the errors worth investigating. Persisted as a
    /// comma-joined set; not read from the settings file.
    /// </summary>
    [JsonIgnore]
    public HashSet<NonProxiedCategory> CollectNonProxiedCategories { get; set; } = [.. NonProxiedCategorySet.Default];

    /// <summary>
    /// When true, streaming responses emit harmless SSE comment frames to the client while waiting
    /// for long-thinking models, keeping the connection open when no model tokens are available yet.
    /// Default: true.
    /// </summary>
    /// <remarks>
    /// These are the client-facing SSE keep-alive frames (the wire marker is
    /// <c>: kaeo-keep-alive</c>). Do not confuse them with the periodic upstream liveness probe,
    /// which is a separate concern reported on its own counters.
    /// </remarks>
    [JsonIgnore]
    public bool EnableSseKeepAlive { get; set; } = true;

    /// <summary>
    /// When true, translation is routed through the Microsoft.Extensions.AI IR pipeline instead of
    /// the legacy implementations: the <c>/api/chat</c> request mapper
    /// (<c>Translation/OllamaRequestTranslation</c>), the passthrough request pipeline
    /// (<c>Translation/RequestPayloadPipeline</c>), and the OpenAI SSE frame translator
    /// (<c>Translation/OpenAiSseFrameTranslation</c>). Default: false.
    /// </summary>
    /// <remarks>
    /// An opt-in validation switch, not a recommended setting. Each IR route is pinned to its legacy
    /// counterpart by parity tests (byte-level for the frame translator, semantic for the payload
    /// pipeline and the request mapper, which are also the only ones the pre-existing note here
    /// covered), but they have not yet carried live traffic. Persisted through
    /// <see cref="RuntimeSettings.EnableIrTranslation"/>.
    /// </remarks>
    [JsonIgnore]
    public bool UseIrTranslation { get; set; } = false;

    /// <summary>
    /// When true, the System Logs tab hides periodic heartbeat-failure entries. Default: false.
    /// </summary>
    /// <remarks>
    /// Persisted through <see cref="RuntimeSettings.HideHeartbeatLogs"/>. The split is by the
    /// heartbeat marker the logger stamps into the message, so it is independent of
    /// <see cref="LoggingSettings.HeartbeatMinimumLevel"/>, which decides whether a heartbeat line is
    /// recorded at all.
    /// </remarks>
    [JsonIgnore]
    public bool HideHeartbeatLogs { get; set; } = false;

    /// <summary>
    /// When true, the upstream-bound request carries <c>stream_options.include_usage: true</c> so the
    /// upstream reports real token counts (e.g. LM Studio). Default: false. Persisted through
    /// <see cref="RuntimeSettings.EnableIncludeUsage"/>.
    /// </summary>
    [JsonIgnore]
    public bool EnableIncludeUsage { get; set; } = false;

    // ── Decision flows (global) ───────────────────────────────────────────────

    /// <summary>
    /// Master switch for decision flows. When false (default), flow mappings still resolve and
    /// route, but every request streams straight from the flow's fast model with no gates — the
    /// host behaves exactly as it did before flows existed.
    /// </summary>
    public bool EnableDecisionFlows { get; set; }

    /// <summary>
    /// Stable ID of the mapping used for all decision-model verdict calls (Gate 2 pre-flight and
    /// Gate 4 verification). Same surrogate-key pattern as <see cref="ContextSummarizeModelId"/>;
    /// resolved through <see cref="FindModelMappingById"/>. Null or unusable degrades every gate
    /// to its safe default (fail open).
    /// </summary>
    public int? DecisionModelId { get; set; }

    /// <summary>
    /// Proxy name of the decision model, stored alongside <see cref="DecisionModelId"/> for the
    /// UI and for name-first resolution. Informational only.
    /// </summary>
    public string? DecisionModelName { get; set; }

    /// <summary>
    /// Gate 1 confidence threshold: reranked chunks scoring below this are dropped, and when no
    /// chunk survives the RAG context is not injected at all. Default 0.45.
    /// </summary>
    public double DecisionRerankThreshold { get; set; } = 0.45;

    /// <summary>
    /// Hard cap on refinement retries across the whole flow run. Per-step MaxRetries bounds each
    /// loop; this cap bounds the graph so a chain of failing gates can never refine forever —
    /// once spent, later steps run their on-fail action without extra attempts. Default 3.
    /// </summary>
    public int DecisionFlowMaxTotalRetries { get; set; } = 3;

    /// <summary>
    /// What happens when Gate 4 returns FAIL. SilentRetry runs a second pass on the flow's strong
    /// model; WarnBanner appends a verification warning into the stream; Off leaves the draft as
    /// the final answer. Default SilentRetry.
    /// </summary>
    public DecisionVerificationAction DecisionVerificationAction { get; set; } = DecisionVerificationAction.SilentRetry;

    /// <summary>
    /// Seconds between SSE keep-alive frames sent to the client while waiting for upstream tokens.
    /// Min: 5, Max: 300. Default: 60.
    /// </summary>
    /// <remarks>
    /// Deliberately generous: these frames exist to stop slow or long-thinking models from timing out
    /// the chat session, so a short interval buys nothing and only adds wire noise.
    /// </remarks>
    [JsonIgnore]
    public int SseKeepAliveIntervalSeconds { get; set; } = DefaultSseKeepAliveIntervalSeconds;

    /// <summary>
    /// Seconds between upstream liveness pings for models with
    /// <see cref="ModelMapping.EnableHeartbeats"/> set. Min: 5, Max: 3600. Default: 300.
    /// </summary>
    /// <remarks>
    /// Governs only the health ping, never the streaming keep-alive cadence. A ping costs one cheap
    /// <c>/v1/models</c> call per model, so a long interval is the sensible default.
    /// </remarks>
    [JsonIgnore]
    public int HeartbeatIntervalSeconds { get; set; } = DefaultHeartbeatIntervalSeconds;

    /// <summary>
    /// Conservative context window cap (in tokens) used when sizing compaction chunks for a model
    /// whose <see cref="ModelMapping.ContextWindowTokens"/> is not explicitly set. Min: 1024, Max: 1048576.
    /// Default: 8192.
    /// </summary>
    /// <remarks>
    /// This is a fallback constant, not a compaction toggle. Compaction is still configured per
    /// model mapping via <see cref="ModelMapping.AutoCompactPaths"/>, the proactive overflow thresholds,
    /// the compaction target, and <see cref="ModelMapping.RedirectManualCompaction"/>. This setting
    /// only affects how large a chunk the compaction service assumes a compact model can handle when
    /// the model's own window is unknown.
    /// </remarks>
    [JsonIgnore]
    public int CompactionFallbackContextTokens { get; set; } = DefaultCompactionFallbackContextTokens;

    /// <summary>
    /// How many compaction runs may be in flight at once. Min: 1, Max: 16. Default: 1.
    /// </summary>
    /// <remarks>
    /// A compaction run already sends its chunks one at a time, but nothing stopped two runs — or a
    /// manual compaction arriving while an automatic one is summarizing — from interleaving their
    /// requests to the same upstream. On a single-slot local server that is directly harmful: each
    /// request has to evict the previous one's KV cache, so llama.cpp reports
    /// <c>failed to find N available cells in kv cache</c> and
    /// <c>failed to restore state</c>, then reprocesses the prompt from scratch. Every chunk then pays
    /// a doomed state restore before doing its real work.
    /// <para>
    /// Default 1 suits a single-slot server, which is the common local setup. Raise it only when the
    /// upstream can genuinely serve several prompts at once; a hosted endpoint with real parallelism
    /// is the case where more than one helps.
    /// </para>
    /// <para>
    /// This does not reserve the upstream slot for compaction. Ordinary chat traffic can still take it
    /// mid-run, which needs slot pinning on the server rather than anything the proxy can set.
    /// </para>
    /// </remarks>
    [JsonIgnore]
    public int MaxConcurrentCompactions { get; set; } = DefaultMaxConcurrentCompactions;

    /// <summary>Lower bound accepted for <see cref="MaxConcurrentCompactions"/>.</summary>
    public const int MinMaxConcurrentCompactions = 1;

    /// <summary>Upper bound accepted for <see cref="MaxConcurrentCompactions"/>.</summary>
    public const int MaxMaxConcurrentCompactions = 16;

    /// <summary>
    /// Default concurrency for compaction runs: one at a time, which suits a single-slot upstream.
    /// </summary>
    public const int DefaultMaxConcurrentCompactions = 1;

    /// <summary>
    /// Seconds to wait for an upstream model discovery (<c>/v1/models</c>) call before giving up.
    /// Discovery is interactive (Fetch Models in the mapping dialog, capability detection), so the
    /// default is deliberately short; raise it for slow hosted providers. Persisted with the other
    /// runtime settings in the application database rather than settings.jsonc.
    /// </summary>
    [JsonIgnore]
    public int ModelDiscoveryTimeoutSeconds { get; set; } = DefaultModelDiscoveryTimeoutSeconds;

    /// <summary>Lower bound accepted for <see cref="ModelDiscoveryTimeoutSeconds"/>.</summary>
    public const int MinModelDiscoveryTimeoutSeconds = 5;

    /// <summary>Upper bound accepted for <see cref="ModelDiscoveryTimeoutSeconds"/>.</summary>
    public const int MaxModelDiscoveryTimeoutSeconds = 120;

    /// <summary>Default model discovery timeout in seconds.</summary>
    public const int DefaultModelDiscoveryTimeoutSeconds = 10;

    /// <summary>
    /// When true (default), the model auto-discovery service polls the upstream of every
    /// <see cref="ModelMapping.AutoManaged"/> mapping and disables mappings whose model has gone away.
    /// </summary>
    /// <remarks>
    /// Master switch for the feature as a whole; each mapping still opts in through
    /// <see cref="ModelMapping.AutoManaged"/>, so turning this off leaves every auto-managed mapping
    /// exactly as it currently stands rather than reverting anything.
    /// </remarks>
    [JsonIgnore]
    public bool EnableModelAutoDiscovery { get; set; } = true;

    /// <summary>
    /// Seconds between model auto-discovery scans. Min: 15, Max: 3600. Default: 60.
    /// </summary>
    /// <remarks>
    /// Each scan costs one <c>/v1/models</c> call per distinct upstream, not per model, so a short
    /// interval is cheap. It is still deliberately not seconds-fast: a model server takes far longer
    /// than a minute to load a model, and reacting instantly buys nothing.
    /// </remarks>
    [JsonIgnore]
    public int ModelAutoDiscoveryIntervalSeconds { get; set; } = DefaultModelAutoDiscoveryIntervalSeconds;

    /// <summary>
    /// How long an auto-managed model must be unavailable — absent from its upstream's model list, or
    /// unreachable to the liveness probes — before discovery disables it. Min: 1, Max: 1440 minutes.
    /// Default: 10.
    /// </summary>
    /// <remarks>
    /// The grace period exists because a single scan can miss a model for reasons that are not
    /// "the model is gone" — an upstream restarting, a partially written list, a timeout on the
    /// poll. Ten minutes of consecutive absences is a real outage rather than a blip. It is also the
    /// window the liveness probes have to fail before discovery treats the upstream as dead, so it
    /// should stay comfortably longer than <see cref="HeartbeatIntervalSeconds"/>.
    /// </remarks>
    [JsonIgnore]
    public int ModelAutoDiscoveryOfflineMinutes { get; set; } = DefaultModelAutoDiscoveryOfflineMinutes;

    /// <summary>Lower bound accepted for <see cref="ModelAutoDiscoveryIntervalSeconds"/>.</summary>
    public const int MinModelAutoDiscoveryIntervalSeconds = 15;

    /// <summary>Upper bound accepted for <see cref="ModelAutoDiscoveryIntervalSeconds"/>.</summary>
    public const int MaxModelAutoDiscoveryIntervalSeconds = 3600;

    /// <summary>Default auto-discovery scan interval in seconds.</summary>
    public const int DefaultModelAutoDiscoveryIntervalSeconds = 60;

    /// <summary>Lower bound accepted for <see cref="ModelAutoDiscoveryOfflineMinutes"/>.</summary>
    public const int MinModelAutoDiscoveryOfflineMinutes = 1;

    /// <summary>Upper bound accepted for <see cref="ModelAutoDiscoveryOfflineMinutes"/>.</summary>
    public const int MaxModelAutoDiscoveryOfflineMinutes = 1440;

    /// <summary>Default offline grace period, in minutes, before discovery disables a model.</summary>
    public const int DefaultModelAutoDiscoveryOfflineMinutes = 10;

    /// <summary>
    /// Name of the instruction set that drives every compaction summarization, or null to use the
    /// built-in summarizer prompt. Installation-wide, like the compaction model it accompanies.
    /// </summary>
    [JsonIgnore]
    public string? CompactionStoredPromptName { get; set; }

    /// <summary>
    /// Advisory ceiling, in tokens, for the summary the compaction model produces. Min: 0,
    /// Max: 1048576. Default: 0 (no ceiling).
    /// </summary>
    /// <remarks>
    /// Advisory: stated in the summarizer prompt and trusted, not enforced by re-summarizing or by
    /// counting the result. It does raise the generation cap so the ceiling is achievable, and that
    /// cap is reserved out of the prompt budget, so a large ceiling leaves less room for the
    /// conversation.
    /// </remarks>
    [JsonIgnore]
    public int CompactionTargetTokens { get; set; }

    /// <summary>Lower bound accepted for <see cref="CompactionTargetTokens"/> (0 = no ceiling).</summary>
    public const int MinCompactionTargetTokens = 0;

    /// <summary>Upper bound accepted for <see cref="CompactionTargetTokens"/>.</summary>
    public const int MaxCompactionTargetTokens = 1048576;

    /// <summary>
    /// Proxy name of the single global model every Copilot-detected context summarization is routed
    /// to, or null when none is selected. Chosen once on the Settings tab rather than per mapping,
    /// because Copilot does not honor a per-model compaction choice: it dispatches a compaction turn
    /// against whichever of its enabled models it happens to use, so a per-mapping target only catches
    /// some of them. Resolve through <see cref="FindCopilotCompactionTarget"/>; a name that no longer
    /// matches an enabled mapping with an upstream is treated as no target.
    /// </summary>
    [JsonIgnore]
    public string? CopilotCompactionModelName { get; set; }

    /// <summary>
    /// When true (default), a detected Copilot context summarization is routed to this single global
    /// target rather than to any mapping's per-model compaction target. Installation-wide for the
    /// same reason the target is: Copilot chooses the model itself, so the only meaningful control is
    /// global.
    /// </summary>
    [JsonIgnore]
    public bool EnableCopilotCompactionRouting { get; set; } = true;

    /// <summary>Lower bound accepted for <see cref="SseKeepAliveIntervalSeconds"/>.</summary>
    public const int MinSseKeepAliveIntervalSeconds = 5;

    /// <summary>Upper bound accepted for <see cref="SseKeepAliveIntervalSeconds"/>.</summary>
    public const int MaxSseKeepAliveIntervalSeconds = 300;

    /// <summary>Lower bound accepted for <see cref="HeartbeatIntervalSeconds"/>.</summary>
    public const int MinHeartbeatIntervalSeconds = 5;

    /// <summary>
    /// Upper bound accepted for <see cref="HeartbeatIntervalSeconds"/>. Much wider than the
    /// keep-alive bound because a liveness ping is cheap and rarely needs to fire more than every
    /// few minutes.
    /// </summary>
    public const int MaxHeartbeatIntervalSeconds = 3600;

    /// <summary>Lower bound accepted for <see cref="CompactionFallbackContextTokens"/>.</summary>
    public const int MinCompactionFallbackContextTokens = 1024;

    /// <summary>Upper bound accepted for <see cref="CompactionFallbackContextTokens"/>.</summary>
    public const int MaxCompactionFallbackContextTokens = 1048576;

    /// <summary>Default SSE keep-alive cadence in seconds.</summary>
    public const int DefaultSseKeepAliveIntervalSeconds = 60;

    /// <summary>Default upstream liveness ping cadence in seconds.</summary>
    public const int DefaultHeartbeatIntervalSeconds = 300;

    /// <summary>Default conservative cap for compaction chunk sizing when a model's window is unknown.</summary>
    public const int DefaultCompactionFallbackContextTokens = 8192;

    /// <summary>
    /// Converts a keep-alive interval in seconds to a <see cref="TimeSpan"/>, clamped to the
    /// supported range. Shared by every emitter so no call site can fall outside the bounds
    /// <see cref="Normalize"/> enforces.
    /// </summary>
    public static TimeSpan SseKeepAliveInterval(int seconds) => TimeSpan.FromSeconds(
        Math.Clamp(seconds, MinSseKeepAliveIntervalSeconds, MaxSseKeepAliveIntervalSeconds));

    /// <summary>
    /// Converts a liveness ping interval in seconds to a <see cref="TimeSpan"/>, clamped to the
    /// supported range. Separate from <see cref="SseKeepAliveInterval(int)"/> because a ping may
    /// legitimately run far less often than a streaming keep-alive.
    /// </summary>
    public static TimeSpan HeartbeatInterval(int seconds) => TimeSpan.FromSeconds(
        Math.Clamp(seconds, MinHeartbeatIntervalSeconds, MaxHeartbeatIntervalSeconds));

    /// <summary>
    /// When true, the dashboard periodically samples CPU and memory usage for display.
    /// Disable to reduce background overhead. Default: true.
    /// </summary>
    [JsonIgnore]
    public bool EnablePerformanceSampling { get; set; } = true;

    /// <summary>
    /// When true, the proxy serves a Scalar API explorer at /scalar and an OpenAPI
    /// specification at /openapi/v1/openapi.json, allowing browser-based exploration of all
    /// proxy endpoints. Documents reported by loaded modules appear in the same explorer
    /// dropdown. Default: false.
    /// </summary>
    [JsonIgnore]
    public bool EnableApiExplorer { get; set; } = false;

    /// <summary>
    /// When true, the dashboard serves the registration API's OpenAPI document at
    /// /api/mappings/openapi.json and the dashboard and Help tabs link to it. Off answers 404 on
    /// that path and hides every link, which is the way to keep the registration contract out of
    /// reach on a locked-down deployment. Default: true.
    /// </summary>
    [JsonIgnore]
    public bool EnableRegistrationApiSpec { get; set; } = true;

    /// <summary>
    /// Folder scanned for modules on startup and by the "Scan now" actions in both GUIs. Each
    /// entry is imported through the same pipeline as an uploaded package, so signature policy and
    /// the duplicate-module guard apply exactly as they do over the web API. Blank means no scan.
    /// Set from the Modules tab of either GUI; persisted in the application database.
    /// </summary>
    [JsonIgnore]
    public string? ModuleDirectory { get; set; }

    // NOTE: There is deliberately no global compaction toggle. Compaction is configured
    // per model mapping only, via ModelMapping.AutoCompactPaths, the proactive overflow
    // thresholds, the compaction target (ModelMapping.ContextSummarizeModelId) and
    // ModelMapping.RedirectManualCompaction. The default for a mapping is therefore
    // "do nothing": requests are handed to the model untouched and the model handles its
    // own context. A global default here would silently override that per-model intent.
    //
    // CompactionFallbackContextTokens below is not a toggle — it is a fallback constant
    // used only when sizing compaction chunks for a model whose ContextWindowTokens is
    // not explicitly set. It does not enable or disable compaction.

    /// <summary>Logging configuration.</summary>
    public LoggingSettings Logging { get; set; } = new();

    /// <summary>Cross-platform web dashboard configuration.</summary>
    public WebDashboardSettings WebDashboard { get; set; } = new();

    /// <summary>Proxy access security (per-user API keys; enforcement toggle).</summary>
    public ProxySecuritySettings ProxySecurity { get; set; } = new();

    /// <summary>
    /// Module signature enforcement: AllowUnsigned (default), Warn, or RequireSigned. Every
    /// module load routes through one verification seam, so changing this is config-only.
    /// Serialized as a string so settings.jsonc stays readable.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<ModuleLoadPolicy>))]
    public ModuleLoadPolicy ModuleLoadPolicy { get; set; } = ModuleLoadPolicy.AllowUnsigned;

    /// <summary>
    /// Public keys trusted to sign module packages (ECDSA P-256). Populate from the
    /// <c>.pub</c> files produced by <c>--module-keygen</c>. Empty means no signer is trusted;
    /// signed packages are then refused under RequireSigned.
    /// </summary>
    public List<TrustedModuleKey> TrustedModuleKeys { get; set; } = [];

    /// <summary>
    /// SHA-256 hash of the user's passphrase, prefixed with <c>!pwh!</c>.
    /// The hash itself — not the raw passphrase — is used as PBKDF2 input for
    /// encrypting API keys. This avoids storing the raw passphrase on disk while
    /// still allowing automatic decryption at startup without prompting.
    /// When set, encrypted API keys are decrypted automatically at startup
    /// without user interaction. Leave null to require the user to enter the
    /// passphrase each launch.
    /// </summary>
    /// <remarks>
    /// <para><b>Security note:</b> The in-memory value is a one-way SHA-256 hash, not the
    /// raw passphrase. On disk it is additionally wrapped with DPAPI (CurrentUser scope,
    /// <c>dpapi:</c> prefix) so a copied settings file alone cannot decrypt API keys on
    /// another machine or under another Windows user. Legacy <c>!pwh!</c> and raw values
    /// are still read and are upgraded to DPAPI on the next save. For strongest protection,
    /// leave this null and enter the passphrase each launch.</para>
    /// </remarks>
    [JsonConverter(typeof(SecurityPassphraseConverter))]
    public string? SecurityPassphrase { get; set; }

    /// <summary>
    /// Session-only passphrase used to encrypt/decrypt API keys. Populated at startup from
    /// <see cref="SecurityPassphrase"/> or from the launch-time prompt. Never persisted to disk.
    /// </summary>
    [JsonIgnore]
    public string? RuntimePassphrase { get; set; }

    /// <summary>
    /// Reads <c>settings.jsonc</c> — writing the annotated default template when it is absent — and
    /// then layers the <c>KAEO_*</c> environment overrides on top. Overrides touch the in-memory
    /// result only and are never written back, so the file stays an honest record of what the
    /// operator chose while the environment still wins on every start.
    /// </summary>
    public static AppSettings Load()
    {
        AppSettings settings = LoadFromDisk();
        EnvironmentSettings.Apply(settings);
        return settings;
    }

    private static AppSettings LoadFromDisk()
    {
        if (!File.Exists(_settingsPath))
        {
            AppSettings defaults = new();
            defaults.CreateDefaultFile();
            return defaults;
        }

        try
        {
            string json = File.ReadAllText(_settingsPath);
            return JsonSerializer.Deserialize<AppSettings>(json, _readOptions) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The on-disk file exists but is unreadable (corrupt JSON, encoding issue, etc.).
            // Before silently falling back to defaults, back up the original file so the
            // user's settings are recoverable rather than permanently lost without notice.
            string backupPath = _settingsPath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            bool backupSaved = false;
            try { File.Copy(_settingsPath, backupPath, overwrite: false); backupSaved = true; }
            catch { /* Best-effort backup; don't block the fallback. */ }

            if (backupSaved)
            {
                Log.Error(ex,
                    "Failed to load settings from {Path} — configuration is corrupt or unreadable. " +
                    "A backup was saved to {BackupPath}. Falling back to defaults. " +
                    "Your previous settings have NOT been applied. Restart the application after " +
                    "restoring the backup to recover your configuration.",
                    _settingsPath, backupPath);
            }
            else
            {
                Log.Error(ex,
                    "Failed to load settings from {Path} — configuration is corrupt or unreadable. " +
                    "The backup copy to {BackupPath} also FAILED; the original file is left in place. " +
                    "Falling back to defaults. Your previous settings have NOT been applied.",
                    _settingsPath, backupPath);
            }
            return new AppSettings();
        }
    }

    public void Save()
    {
        // Clamp/validate before persisting so the on-disk configuration is always sane.
        Normalize();

        string json = JsonSerializer.Serialize(this, _writeOptions);

        // Cross-process save lock for AllowMultipleInstances. Semantics are last-writer-wins:
        // the mutex prevents interleaved/corrupt writes, it does not merge concurrent edits
        // made in two instances (full merge semantics are out of scope).
        string mutexName = "KaeoLlmProxy_Settings_" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(_settingsPath.ToLowerInvariant())))[..16];
        Mutex? mutex = null;
        bool ownsMutex = false;
        try
        {
            try
            {
                mutex = new Mutex(initiallyOwned: false, @"Global\" + mutexName);
            }
            catch (UnauthorizedAccessException)
            {
                // Global namespace may be denied for non-elevated sessions; per-session is enough
                // for the common case of two instances of the same user.
                mutex = new Mutex(initiallyOwned: false, @"Local\" + mutexName);
            }

            try { ownsMutex = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { ownsMutex = true; }

            if (!ownsMutex)
                Log.Warning("Timed out waiting for the settings save lock; saving without cross-process serialization.");

            WriteSettingsFile(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not acquire the settings save lock; saving without cross-process serialization.");
            WriteSettingsFile(json);
        }
        finally
        {
            if (ownsMutex)
                mutex!.ReleaseMutex();
            mutex?.Dispose();
        }
    }

    /// <summary>
    /// Writes the settings atomically: temp file in the same directory, then replace with a
    /// one-generation backup. Transient sharing violations (another instance reading the file)
    /// are retried briefly; a persistent failure is logged as a warning and the app keeps running
    /// on its in-memory settings rather than crashing (AllowMultipleInstances must tolerate this).
    /// </summary>
    private static void WriteSettingsFile(string json)
    {
        string dir = Path.GetDirectoryName(_settingsPath)
            ?? throw new InvalidOperationException($"Settings path '{_settingsPath}' has no directory component.");
        Directory.CreateDirectory(dir);

        string tempPath = _settingsPath + ".tmp-" + Guid.NewGuid().ToString("N");
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                File.WriteAllText(tempPath, json);
                if (File.Exists(_settingsPath))
                    File.Replace(tempPath, _settingsPath, _settingsPath + ".bak", ignoreMetadataErrors: true);
                else
                    File.Move(tempPath, _settingsPath);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try { File.Delete(tempPath); }
                catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException) { }

                if (attempt == 3 || ex is UnauthorizedAccessException)
                {
                    Log.Warning(ex,
                        "Failed to save settings to {Path}; continuing with in-memory settings. " +
                        "Another instance may be holding the file, or access is denied.",
                        _settingsPath);
                    return;
                }

                Thread.Sleep(100 * attempt);
            }
        }
    }

    /// <summary>
    /// Clamps mutable settings to their valid ranges and validates model-mapping URLs. Called at the
    /// start of <see cref="Save"/> so persisted configuration is always sane — protecting the proxy
    /// from invalid values (for example, a non-positive upstream timeout would create an
    /// already-cancelled <see cref="System.Threading.CancellationTokenSource"/>, and an out-of-range
    /// port would fail to bind). Numeric values are clamped silently; an unsupported upstream URL
    /// scheme is logged as a warning (the mapping will simply fail to connect at request time). This
    /// method never throws, so it is safe to invoke from every <c>Save()</c> call site.
    /// </summary>
    public void Normalize()
    {
        ListenPort = Math.Clamp(ListenPort, 1, 65535);
        MaxConcurrentRequests = Math.Clamp(MaxConcurrentRequests, 1, 10000);
        MaxRequestBodyBytes = Math.Max(MaxRequestBodyBytes, 1024);
        MaxLogEntries = Math.Clamp(MaxLogEntries, 10, 100000);
        Logging.MaxLogEntriesWithBodies = Math.Clamp(Logging.MaxLogEntriesWithBodies, 0, MaxLogEntries);
        Logging.AppLogFileSizeLimitMb = Math.Clamp(Logging.AppLogFileSizeLimitMb, 1, 1000);
        Logging.AppLogRetainedFileCount = Math.Clamp(Logging.AppLogRetainedFileCount, 1, 999);
        Logging.LogRetentionHours = Math.Max(Logging.LogRetentionHours, 0);
        // A zero-day ceiling would make self-service minting impossible, so it floors at one day.
        ProxySecurity.MaxSelfIssuedKeyDays = Math.Max(ProxySecurity.MaxSelfIssuedKeyDays, 1);
        ProxySecurity.UnusedKeyRetentionDays = Math.Max(ProxySecurity.UnusedKeyRetentionDays, 0);
        SseKeepAliveIntervalSeconds = Math.Clamp(
            SseKeepAliveIntervalSeconds, MinSseKeepAliveIntervalSeconds, MaxSseKeepAliveIntervalSeconds);
        HeartbeatIntervalSeconds = Math.Clamp(
            HeartbeatIntervalSeconds, MinHeartbeatIntervalSeconds, MaxHeartbeatIntervalSeconds);
        CompactionFallbackContextTokens = Math.Clamp(
            CompactionFallbackContextTokens, MinCompactionFallbackContextTokens, MaxCompactionFallbackContextTokens);
        MaxConcurrentCompactions = Math.Clamp(
            MaxConcurrentCompactions, MinMaxConcurrentCompactions, MaxMaxConcurrentCompactions);
        ModelDiscoveryTimeoutSeconds = Math.Clamp(
            ModelDiscoveryTimeoutSeconds, MinModelDiscoveryTimeoutSeconds, MaxModelDiscoveryTimeoutSeconds);
        ModelAutoDiscoveryIntervalSeconds = Math.Clamp(
            ModelAutoDiscoveryIntervalSeconds, MinModelAutoDiscoveryIntervalSeconds, MaxModelAutoDiscoveryIntervalSeconds);
        ModelAutoDiscoveryOfflineMinutes = Math.Clamp(
            ModelAutoDiscoveryOfflineMinutes, MinModelAutoDiscoveryOfflineMinutes, MaxModelAutoDiscoveryOfflineMinutes);
        CompactionTargetTokens = Math.Clamp(
            CompactionTargetTokens, MinCompactionTargetTokens, MaxCompactionTargetTokens);

        // An all-whitespace selection means "no target", so store null rather than a blank name that
        // FindCopilotCompactionTarget would have to special-case at request time.
        if (string.IsNullOrWhiteSpace(CopilotCompactionModelName))
            CopilotCompactionModelName = null;
        else
            CopilotCompactionModelName = CopilotCompactionModelName.Trim();

        // Same treatment for the instructions: a blank name means "use the built-in summarizer
        // prompt", not an instruction set named " ".
        if (string.IsNullOrWhiteSpace(CompactionStoredPromptName))
            CompactionStoredPromptName = null;
        else
            CompactionStoredPromptName = CompactionStoredPromptName.Trim();

        // Deployment labels are free text with no validation, but a blank entry means "not set" so
        // the dashboard can distinguish an unset label from one the pipeline actually supplied.
        TeamCityVersion = string.IsNullOrWhiteSpace(TeamCityVersion) ? null : TeamCityVersion.Trim();
        OctopusVersion = string.IsNullOrWhiteSpace(OctopusVersion) ? null : OctopusVersion.Trim();

        foreach (ModelMapping mapping in ModelMappings)
        {
            if (mapping.UpstreamTimeoutSeconds <= 0)
                mapping.UpstreamTimeoutSeconds = 300;

            mapping.UpstreamConnectRetries = Math.Clamp(mapping.UpstreamConnectRetries, 0, 5);
            if (mapping.UpstreamConnectRetryBackoffMs <= 0)
                mapping.UpstreamConnectRetryBackoffMs = 1000;

            mapping.Temperature = Math.Clamp(mapping.Temperature, 0.0, 2.0);
            mapping.RepeatPenalty = Math.Clamp(mapping.RepeatPenalty, 0.0, 2.0);
            mapping.ProactiveOverflowPercent = Math.Clamp(mapping.ProactiveOverflowPercent, 0, 100);

            // Discovery bookkeeping only means something while the mapping is auto-managed; clear it
            // when the flag is off so a later re-enable starts from a clean slate instead of instantly
            // re-disabling the model on stale evidence.
            if (!mapping.AutoManaged)
            {
                mapping.AutoMissingSinceUtc = null;
                mapping.AutoDisabledUtc = null;
                mapping.AutoDisabledReason = null;
            }

            if (!string.IsNullOrWhiteSpace(mapping.UpstreamUrl)
                && Uri.TryCreate(mapping.UpstreamUrl, UriKind.Absolute, out Uri? uri)
                && !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
                && !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                Log.Warning(
                    "Model mapping '{ProxyName}' has unsupported upstream URL scheme '{Scheme}' ({Url}); only http and https are supported",
                    mapping.ProxyName, uri.Scheme, mapping.UpstreamUrl);
            }
        }
    }

    /// <summary>
    /// Creates an independent copy of these settings with every mutable collection copied.
    /// </summary>
    /// <remarks>
    /// The proxy publishes one of these as its runtime view on each settings save so request threads
    /// never enumerate the lists the Settings tab is editing. Without the copy, a save that adds or
    /// removes a mapping, credential or instruction set mutates the very objects the request paths are
    /// walking, which is the classic <c>InvalidOperationException</c> on a concurrently mutated list —
    /// and once requests have started, a half-applied mapping surfaces as an upstream authentication
    /// failure rather than as a settings edit.
    /// <para>
    /// Written as an explicit field list rather than a JSON round-trip because the collections that
    /// matter here are the ones marked <c>JsonIgnore</c>: they are loaded from the application
    /// database, not from settings.jsonc, so a serialise/deserialise would drop exactly what it needs
    /// to keep. Mirrors <see cref="ModelMapping.Clone"/> in shape and reason.
    /// </para>
    /// </remarks>
    public AppSettings Clone()
    {
        // L24: snapshot credentials under the shared sync root so a concurrent UI add/remove cannot
        // tear the copy.
        StoredCredential[] credentialSnapshot;
        lock (CredentialsSyncRoot)
        {
            credentialSnapshot = [.. Credentials];
        }

        AppSettings clone = new()
        {
            ListenPort = ListenPort,
            ListenAddress = ListenAddress,
            MaxRequestBodyBytes = MaxRequestBodyBytes,
            MaxConcurrentRequests = MaxConcurrentRequests,
            EnableCors = EnableCors,
            TeamCityVersion = TeamCityVersion,
            OctopusVersion = OctopusVersion,
            MaxLogEntries = MaxLogEntries,
            AutoStartProxy = AutoStartProxy,
            StartWithDashboardOpen = StartWithDashboardOpen,
            AllowMultipleInstances = AllowMultipleInstances,
            RunAsAdministrator = RunAsAdministrator,
            ShowCloseToTrayNotification = ShowCloseToTrayNotification,
            CollectRequestDetails = CollectRequestDetails,
            CollectResponseDetails = CollectResponseDetails,
            DebugMode = DebugMode,
            CollectNonProxiedCategories = [.. CollectNonProxiedCategories],
            EnableSseKeepAlive = EnableSseKeepAlive,
            UseIrTranslation = UseIrTranslation,
            HideHeartbeatLogs = HideHeartbeatLogs,
            SseKeepAliveIntervalSeconds = SseKeepAliveIntervalSeconds,
            HeartbeatIntervalSeconds = HeartbeatIntervalSeconds,
            CompactionFallbackContextTokens = CompactionFallbackContextTokens,
            MaxConcurrentCompactions = MaxConcurrentCompactions,
            ModelDiscoveryTimeoutSeconds = ModelDiscoveryTimeoutSeconds,
            EnableModelAutoDiscovery = EnableModelAutoDiscovery,
            ModelAutoDiscoveryIntervalSeconds = ModelAutoDiscoveryIntervalSeconds,
            ModelAutoDiscoveryOfflineMinutes = ModelAutoDiscoveryOfflineMinutes,
            CompactionStoredPromptName = CompactionStoredPromptName,
            CompactionTargetTokens = CompactionTargetTokens,
            CopilotCompactionModelName = CopilotCompactionModelName,
            EnableCopilotCompactionRouting = EnableCopilotCompactionRouting,
            EnablePerformanceSampling = EnablePerformanceSampling,
            EnableApiExplorer = EnableApiExplorer,
            EnableRegistrationApiSpec = EnableRegistrationApiSpec,
            EnableIncludeUsage = EnableIncludeUsage,
            Logging = new LoggingSettings
            {
                MinimumLevel = Logging.MinimumLevel,
                HeartbeatMinimumLevel = Logging.HeartbeatMinimumLevel,
                AppLogFileSizeLimitMb = Logging.AppLogFileSizeLimitMb,
                AppLogRetainedFileCount = Logging.AppLogRetainedFileCount,
                RequestLogFileSizeLimitMb = Logging.RequestLogFileSizeLimitMb,
                ApplicationDatabasePath = Logging.ApplicationDatabasePath,
                LogRetentionHours = Logging.LogRetentionHours,
                MaxLogEntriesWithBodies = Logging.MaxLogEntriesWithBodies,
                LogDirectory = Logging.LogDirectory,
            },
            WebDashboard = new WebDashboardSettings
            {
                Enabled = WebDashboard.Enabled,
                Port = WebDashboard.Port,
                ListenAddress = WebDashboard.ListenAddress,
                RequireLogin = WebDashboard.RequireLogin,
                Scheme = WebDashboard.Scheme,
                CertificateCredentialName = WebDashboard.CertificateCredentialName,
                CertificatePath = WebDashboard.CertificatePath,
                CertificatePassword = WebDashboard.CertificatePassword,
            },
            ProxySecurity = new ProxySecuritySettings
            {
                RequireApiKey = ProxySecurity.RequireApiKey,
            },
            SecurityPassphrase = SecurityPassphrase,
            RuntimePassphrase = RuntimePassphrase,
            ModelMappings = [.. ModelMappings.Select(m => m.Clone())],
            Flows = [.. Flows.Select(f => new FlowRecord { Id = f.Id, Name = f.Name, Definition = f.Definition.Duplicate() })],
            StoredPrompts = [.. StoredPrompts.Select(i => new StoredPrompt
            {
                Name = i.Name,
                Prompt = i.Prompt,
                Description = i.Description,
            })],
            Credentials = [.. credentialSnapshot.Select(c => new StoredCredential
            {
                Name = c.Name,
                Secret = c.Secret,
                Description = c.Description,
                Username = c.Username,
                PrivateKey = c.PrivateKey,
                Certificate = c.Certificate,
            })],
        };
        return clone;
    }

    public RuntimeSettings CreateRuntimeSettings() => new()
    {
        AutoStartProxy = AutoStartProxy,
        StartWithDashboardOpen = StartWithDashboardOpen,
        AllowMultipleInstances = AllowMultipleInstances,
        RunAsAdministrator = RunAsAdministrator,
        ShowCloseToTrayNotification = ShowCloseToTrayNotification,
        CollectRequestDetails = CollectRequestDetails,
        CollectResponseDetails = CollectResponseDetails,
        DebugMode = DebugMode,
        EnableIrTranslation = UseIrTranslation,
        HideHeartbeatLogs = HideHeartbeatLogs,
        CollectNonProxiedCategories = [.. CollectNonProxiedCategories],
        EnableSseKeepAlive = EnableSseKeepAlive,
        SseKeepAliveIntervalSeconds = SseKeepAliveIntervalSeconds,
        HeartbeatIntervalSeconds = HeartbeatIntervalSeconds,
        CompactionFallbackContextTokens = CompactionFallbackContextTokens,
        MaxConcurrentCompactions = MaxConcurrentCompactions,
        ModelDiscoveryTimeoutSeconds = ModelDiscoveryTimeoutSeconds,
        EnableModelAutoDiscovery = EnableModelAutoDiscovery,
        ModelAutoDiscoveryIntervalSeconds = ModelAutoDiscoveryIntervalSeconds,
        ModelAutoDiscoveryOfflineMinutes = ModelAutoDiscoveryOfflineMinutes,
        CopilotCompactionModelName = CopilotCompactionModelName,
        EnableCopilotCompactionRouting = EnableCopilotCompactionRouting,
        CompactionStoredPromptName = CompactionStoredPromptName,
        CompactionTargetTokens = CompactionTargetTokens,
        EnablePerformanceSampling = EnablePerformanceSampling,
        EnableApiExplorer = EnableApiExplorer,
        EnableRegistrationApiSpec = EnableRegistrationApiSpec,
        EnableIncludeUsage = EnableIncludeUsage,
        ModuleDirectory = ModuleDirectory,
    };

    public void ApplyRuntimeSettings(RuntimeSettings runtimeSettings)
    {
        ArgumentNullException.ThrowIfNull(runtimeSettings);

        AutoStartProxy = runtimeSettings.AutoStartProxy;
        StartWithDashboardOpen = runtimeSettings.StartWithDashboardOpen;
        AllowMultipleInstances = runtimeSettings.AllowMultipleInstances;
        RunAsAdministrator = runtimeSettings.RunAsAdministrator;
        ShowCloseToTrayNotification = runtimeSettings.ShowCloseToTrayNotification;
        CollectRequestDetails = runtimeSettings.CollectRequestDetails;
        CollectResponseDetails = runtimeSettings.CollectResponseDetails;
        DebugMode = runtimeSettings.DebugMode;
        UseIrTranslation = runtimeSettings.EnableIrTranslation;
        HideHeartbeatLogs = runtimeSettings.HideHeartbeatLogs;
        CollectNonProxiedCategories = [.. runtimeSettings.CollectNonProxiedCategories];
        EnableSseKeepAlive = runtimeSettings.EnableSseKeepAlive;
        SseKeepAliveIntervalSeconds = runtimeSettings.SseKeepAliveIntervalSeconds;
        HeartbeatIntervalSeconds = runtimeSettings.HeartbeatIntervalSeconds;
        CompactionFallbackContextTokens = runtimeSettings.CompactionFallbackContextTokens;
        MaxConcurrentCompactions = runtimeSettings.MaxConcurrentCompactions;
        ModelDiscoveryTimeoutSeconds = runtimeSettings.ModelDiscoveryTimeoutSeconds;
        EnableModelAutoDiscovery = runtimeSettings.EnableModelAutoDiscovery;
        ModelAutoDiscoveryIntervalSeconds = runtimeSettings.ModelAutoDiscoveryIntervalSeconds;
        ModelAutoDiscoveryOfflineMinutes = runtimeSettings.ModelAutoDiscoveryOfflineMinutes;
        CopilotCompactionModelName = runtimeSettings.CopilotCompactionModelName;
        EnableCopilotCompactionRouting = runtimeSettings.EnableCopilotCompactionRouting;
        CompactionStoredPromptName = runtimeSettings.CompactionStoredPromptName;
        CompactionTargetTokens = runtimeSettings.CompactionTargetTokens;
        EnablePerformanceSampling = runtimeSettings.EnablePerformanceSampling;
        EnableApiExplorer = runtimeSettings.EnableApiExplorer;
        EnableRegistrationApiSpec = runtimeSettings.EnableRegistrationApiSpec;
        EnableIncludeUsage = runtimeSettings.EnableIncludeUsage;
        ModuleDirectory = runtimeSettings.ModuleDirectory;
    }

    /// <summary>
    /// Resolves a requested model name to the upstream model name.
    /// Returns the mapped upstream name if an enabled mapping is found, otherwise returns the original name unchanged.
    /// </summary>
    public string ResolveModelName(string requestedModel)
    {
        // Exact full-name matches win so a mapping deliberately named with a tag is never
        // shadowed by another mapping whose name only matches after normalization.
        foreach (ModelMapping mapping in ModelMappings)
        {
            if (mapping.IsEnabled && string.Equals(mapping.ProxyName, requestedModel, StringComparison.OrdinalIgnoreCase))
                return mapping.ModelName;
        }

        string normalizedRequested = NormalizeModelTag(requestedModel);
        foreach (ModelMapping mapping in ModelMappings)
        {
            if (mapping.IsEnabled && string.Equals(NormalizeModelTag(mapping.ProxyName), normalizedRequested, StringComparison.OrdinalIgnoreCase))
                return mapping.ModelName;
        }

        return requestedModel;
    }

    /// <summary>
    /// Finds an enabled model mapping by either the exposed proxy name or the upstream model name.
    /// Returns null when no enabled configured mapping matches. Exact case-insensitive full-name
    /// matches are tried first (proxy name, then upstream name); only when none exists does a
    /// fallback pass ignore a trailing Ollama-style ":latest" suffix (e.g. "myqwen:latest" matches
    /// a mapping configured as "myqwen"), since Ollama clients commonly append ":latest" even when
    /// the proxy name has no tag. Other tags are significant and never stripped.
    /// </summary>
    public ModelMapping? FindModelMapping(string requestedModel)
    {
        foreach (ModelMapping mapping in ModelMappings)
        {
            if (mapping.IsEnabled && string.Equals(mapping.ProxyName, requestedModel, StringComparison.OrdinalIgnoreCase))
                return mapping;
        }

        foreach (ModelMapping mapping in ModelMappings)
        {
            if (mapping.IsEnabled && string.Equals(mapping.ModelName, requestedModel, StringComparison.OrdinalIgnoreCase))
                return mapping;
        }

        string normalizedRequested = NormalizeModelTag(requestedModel);
        foreach (ModelMapping mapping in ModelMappings)
        {
            if (!mapping.IsEnabled)
                continue;

            if (string.Equals(NormalizeModelTag(mapping.ProxyName), normalizedRequested, StringComparison.OrdinalIgnoreCase)
                || string.Equals(NormalizeModelTag(mapping.ModelName), normalizedRequested, StringComparison.OrdinalIgnoreCase))
            {
                return mapping;
            }
        }

        return null;
    }

    /// <summary>
    /// Finds a model mapping by its stable <see cref="ModelMapping.Id"/>, regardless of whether
    /// it is enabled. Returns null when no mapping with the given ID exists. Used by cross-mapping
    /// references (e.g. <see cref="ModelMapping.ContextSummarizeModelId"/>) so that renames of the
    /// target mapping's <see cref="ModelMapping.ProxyName"/> do not break the reference.
    /// </summary>
    public ModelMapping? FindModelMappingById(int id)
    {
        if (id == 0)
            return null;

        foreach (ModelMapping mapping in ModelMappings)
        {
            if (mapping.Id == id)
                return mapping;
        }

        return null;
    }

    /// <summary>
    /// Returns the compaction target configured on <paramref name="source"/>, or null when it has
    /// none. This is the only supported way to read the target: the stored
    /// <see cref="ModelMapping.ContextSummarizeModelName"/> is resolved first, and the ID is the
    /// fallback when that name no longer matches anything.
    /// </summary>
    /// <remarks>
    /// The name rules because it is what the user picked in the dialog, whereas the ID is a
    /// surrogate that can end up belonging to a different mapping after a duplicate or a rebuilt
    /// database — at which point the number still resolves, just to the wrong model.
    /// <para>
    /// The fallback matters: renaming the target model leaves the stored name pointing at a name
    /// that no longer exists, and the ID — which is stable across a rename — is then the only key
    /// that still identifies the model the user chose. Dropping the redirect there would turn a
    /// harmless rename into silently disabled compaction.
    /// </para>
    /// </remarks>
    public ModelMapping? FindContextSummarizeTarget(ModelMapping source)
    {
        ArgumentNullException.ThrowIfNull(source);

        if (!string.IsNullOrWhiteSpace(source.ContextSummarizeModelName)
            && FindModelMapping(source.ContextSummarizeModelName) is { } byName
            && byName.Id != source.Id)
        {
            return byName;
        }

        // The ID fallback must clear the same usability bar as the name path: an enabled,
        // routable mapping that is not the source itself (self-compaction is never valid).
        if (source.ContextSummarizeModelId is > 0 and int id
            && FindModelMappingById(id) is { } byId
            && byId.Id != source.Id
            && byId.IsEnabled
            && !string.IsNullOrWhiteSpace(byId.UpstreamUrl))
        {
            return byId;
        }

        return null;
    }

    /// <summary>
    /// Returns the mapping selected as the global Copilot compaction target, or null when none is
    /// selected or the selection is not usable. Usable means the name resolves to an enabled mapping
    /// that has an upstream URL — the same bar <see cref="FindContextSummarizeTarget"/> targets must
    /// clear — so the redirect gate cannot send a Copilot compaction to a disabled or unroutable model.
    /// </summary>
    /// <remarks>
    /// Resolution is by proxy name only: the global target is picked in one place and there is no
    /// surrogate-ID indirection that could drift to a different model, so a name that no longer
    /// matches anything simply means "no target" and the caller falls back to normal handling.
    /// <para>
    /// Returns null when <see cref="EnableCopilotCompactionRouting"/> is off. Honoring the switch here
    /// rather than at each call site means the redirect, the diagnostic reason, and the manual
    /// compaction resolver cannot disagree about whether a global target applies.
    /// </para>
    /// </remarks>
    public ModelMapping? FindCopilotCompactionTarget()
    {
        if (!EnableCopilotCompactionRouting)
            return null;

        if (string.IsNullOrWhiteSpace(CopilotCompactionModelName)
            || FindModelMapping(CopilotCompactionModelName) is not { } target)
        {
            return null;
        }

        return target.IsEnabled && !string.IsNullOrWhiteSpace(target.UpstreamUrl)
            ? target
            : null;
    }

    /// <summary>
    /// Re-points every stored <see cref="ModelMapping.ContextSummarizeModelName"/> at the current
    /// proxy name of the mapping it resolves to. Called after the mappings grid is committed, so a
    /// rename of a compaction target does not leave the references pointing at the old name.
    /// </summary>
    /// <remarks>
    /// Both keys are re-pinned to the resolved target: the stored name is refreshed and the ID is
    /// updated to match, so the two references agree after a commit. The ID still serves as the
    /// stable fallback that identifies the target when the stored name has gone stale.
    /// </remarks>
    public void RefreshCompactionTargetNames()
    {
        foreach (ModelMapping mapping in ModelMappings)
        {
            if (FindContextSummarizeTarget(mapping) is { } target
                && !string.Equals(mapping.ContextSummarizeModelName, target.ProxyName, StringComparison.Ordinal))
            {
                mapping.ContextSummarizeModelName = target.ProxyName;
                mapping.ContextSummarizeModelId = target.Id;
            }
        }
    }

    /// <summary>
    /// Strips a trailing Ollama-style ":latest" suffix from a model name for comparison purposes.
    /// Other tags (e.g. ":q4_k_m") distinguish different models and are kept. Returns the original
    /// string unchanged when no ":latest" suffix is present.
    /// </summary>
    public static string NormalizeModelTag(string? modelName)
    {
        if (string.IsNullOrWhiteSpace(modelName))
            return string.Empty;

        const string latestTag = ":latest";
        return modelName.EndsWith(latestTag, StringComparison.OrdinalIgnoreCase)
            ? modelName[..^latestTag.Length]
            : modelName;
    }

    /// <summary>
    /// Finds an instruction set by name (case-insensitive).
    /// Returns null when no instruction set with the given name exists.
    /// </summary>
    public StoredPrompt? FindStoredPrompt(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        foreach (StoredPrompt instructionSet in StoredPrompts)
        {
            if (string.Equals(instructionSet.Name, name, StringComparison.OrdinalIgnoreCase))
                return instructionSet;
        }

        return null;
    }

    /// <summary>
    /// Returns the instruction text that should drive compaction summarization, or null to use the
    /// built-in summarizer prompt.
    /// </summary>
    /// <remarks>
    /// The single resolution point for <see cref="CompactionStoredPromptName"/>, so the text handed
    /// to the compaction service and the text the Settings tab reports cannot disagree. A name that
    /// no longer matches an instruction set — or one whose body is blank — resolves to null rather
    /// than throwing, which leaves the built-in prompt in place so compaction keeps working after the
    /// set is deleted.
    /// </remarks>
    public string? ResolveCompactionStoredPrompt()
    {
        StoredPrompt? instructionSet = FindStoredPrompt(CompactionStoredPromptName);
        return string.IsNullOrWhiteSpace(instructionSet?.Prompt) ? null : instructionSet!.Prompt;
    }

    /// <summary>
    /// Finds a stored credential by name (case-insensitive).
    /// Returns null when no credential with the given name exists.
    /// </summary>
    public StoredCredential? FindCredential(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        foreach (StoredCredential credential in Credentials)
        {
            if (string.Equals(credential.Name, name, StringComparison.OrdinalIgnoreCase))
                return credential;
        }

        return null;
    }

    /// <summary>
    /// Resolves the effective bearer API key for a model mapping by looking up the referenced
    /// stored credential (<see cref="ModelMapping.CredentialName"/>). Returns null when no
    /// credential is referenced or the credential does not exist.
    /// </summary>
    public string? ResolveApiKey(ModelMapping mapping)
    {
        ArgumentNullException.ThrowIfNull(mapping);

        StoredCredential? credential = FindCredential(mapping.CredentialName);
        return credential is not null && !string.IsNullOrWhiteSpace(credential.Secret)
            ? credential.Secret
            : null;
    }

    /// <summary>
    /// Writes the annotated default config template to disk on first run. A failure to create the
    /// directory or write the file (locked-down profile, read-only install) is logged and swallowed:
    /// first launch must not crash, the app simply runs on the in-memory defaults and tries again
    /// next launch.
    /// </summary>
    private void CreateDefaultFile()
    {
        string dir;
        try
        {
            dir = Path.GetDirectoryName(_settingsPath)
                ?? throw new InvalidOperationException($"Settings path '{_settingsPath}' has no directory component.");
            Directory.CreateDirectory(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not create the settings directory for {Path}; running on in-memory defaults.", _settingsPath);
            return;
        }

        // JsonSerializer.Serialize emits a fully escaped JSON string literal (quotes included),
        // so paths with backslashes, quotes or control characters stay valid JSON.
        string escapedDatabasePath = JsonSerializer.Serialize(Logging.ApplicationDatabasePath);
        string escapedLogDir = JsonSerializer.Serialize(Logging.LogDirectory);

        string content = $$"""
            {
              // - Proxy ---------------------------------------------------------------
              // Port the proxy listens on (Ollama clients connect here).
              // Min: 1  Max: 65535  Default: 11434
              "ListenPort": {{ListenPort}},

              // IP address to bind the listener to.
              // Values: "localhost" (127.0.0.1 only), "0.0.0.0" (all interfaces), or a specific IP.
              // Note: Binding to "0.0.0.0" or specific IPs may require admin rights or netsh urlacl.
              // Default: "localhost"
              "ListenAddress": "{{ListenAddress}}",

              // Max recent request log entries kept in memory for the GUI.
              // Min: 10  Max: 100000  Default: 500
              "MaxLogEntries": {{MaxLogEntries}},

              // - Deployment identity ---------------------------------------------------
              // Free-form labels shown on the dashboard's Build card. Nothing reads them and
              // any value is accepted, so a release pipeline can stamp them at deploy time.
              // Omit or set to null to leave unset. The assembly version increments by itself
              // (see src\Version.props) and does not depend on these.
              "TeamCityVersion": {{(TeamCityVersion is null ? "null" : JsonSerializer.Serialize(TeamCityVersion))}},
              "OctopusVersion": {{(OctopusVersion is null ? "null" : JsonSerializer.Serialize(OctopusVersion))}},

              // - Logging ---------------------------------------------------------------
              "Logging": {

                // Minimum Serilog severity level written to the app log.
                // Values: Verbose | Debug | Information | Warning | Error | Fatal
                "MinimumLevel": "{{Logging.MinimumLevel}}",
                "HeartbeatMinimumLevel": "{{Logging.HeartbeatMinimumLevel}}",

                // Roll the app log file when it reaches this size (MiB - multiplied by 1024*1024).
                // Min: 1  Max: 1000  Default: 10
                "AppLogFileSizeLimitMb": {{Logging.AppLogFileSizeLimitMb}},

                // How many rolled app log files to keep before deleting the oldest.
                // Min: 1  Max: 999  Default: 7
                "AppLogRetainedFileCount": {{Logging.AppLogRetainedFileCount}},

                // How many of the newest in-memory request log entries keep their request/response
                // body strings; older entries keep metadata only. 0 keeps no bodies.
                // Min: 0  Max: MaxLogEntries  Default: 100
                "MaxLogEntriesWithBodies": {{Logging.MaxLogEntriesWithBodies}},

                // Legacy setting kept for settings-file compatibility; unused by the SQLite store
                // (request-log growth is controlled by retention cleanup instead).
                "RequestLogFileSizeLimitMb": {{Logging.RequestLogFileSizeLimitMb}},

                // Full path to the central SQLite application database file.
                // Empty uses Data/Database/kaeo_llm_proxy.db under the application directory.
                "ApplicationDatabasePath": {{escapedDatabasePath}},

                // Root directory for text log files.
                "LogDirectory": {{escapedLogDir}}
              },

              // - Web dashboard ---------------------------------------------------------
              // The cross-platform dashboard (proxy port + 1 by default). Everything the Windows
              // tray app can do is also available here, so a headless install is fully manageable.
              "WebDashboard": {

                // Start the dashboard host with the engine.  Default: true
                "Enabled": {{(WebDashboard.Enabled ? "true" : "false")}},

                // Dashboard port. 0 means "proxy ListenPort + 1".  Min: 0  Max: 65535  Default: 0
                "Port": {{WebDashboard.Port}},

                // Address the dashboard binds to. Keep "localhost" for local-only access; use
                // "0.0.0.0" to expose it on the network, and pair that with HTTPS.
                // Default: "localhost"
                "ListenAddress": "{{WebDashboard.ListenAddress}}",

                // Require a dashboard username/password sign-in. Turning this off gives everyone
                // who can reach the dashboard full Admin access — loopback/trusted networks only.
                // Applies immediately, no restart.  Default: true
                "RequireLogin": {{(WebDashboard.RequireLogin ? "true" : "false")}},

                // "Http" (default) or "Https". Prefer Http plus a TLS-terminating reverse proxy,
                // or Https with the certificate credential below.
                "Scheme": "{{WebDashboard.Scheme}}",

                // Name of an entry in "Credentials" holding the HTTPS certificate: its Certificate
                // field is a PFX (base64) or a PEM cert, its PrivateKey the PEM key, and its Secret
                // the PFX password. Preferred over CertificatePath because it is encrypted at rest.
                "CertificateCredentialName": {{JsonSerializer.Serialize(WebDashboard.CertificateCredentialName)}}
              },

              // - Proxy access security -------------------------------------------------
              "ProxySecurity": {

                // Require a valid user API key on every proxy request (health probe, /api/version
                // and CORS preflight stay public). Manage users and keys in the Users tab. Turning
                // this off opens every model to any client that can reach the listen address.
                // Default: true
                "RequireApiKey": {{(ProxySecurity.RequireApiKey ? "true" : "false")}}
              },

              // - Modules ---------------------------------------------------------------
              // Signature enforcement for .kaeomod packages.
              // Values: "AllowUnsigned" (default) | "Warn" | "RequireSigned"
              "ModuleLoadPolicy": "{{ModuleLoadPolicy}}",

              // Public keys trusted to sign module packages (ECDSA P-256). Each entry needs the
              // base64 DER SubjectPublicKeyInfo from the .pub file written by --module-keygen.
              // Example: [{ "Name": "build-2026", "PublicKey": "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE..." }]
              "TrustedModuleKeys": []
            }
            """;

        try
        {
            File.WriteAllText(_settingsPath, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Could not write the default settings template to {Path}; running on in-memory defaults.", _settingsPath);
        }
    }
}
