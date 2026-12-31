using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kaeo.LlmProxy.Core.Models;

/// <summary>The kind of work a single flow step performs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FlowStepKind
{
    /// <summary>Stage 1a: hybrid code search against the registered <c>ICodeContextProvider</c>.</summary>
    CodeSearch,

    /// <summary>Stage 1b: score retrieved chunks; drop those below the step threshold (Gate 1).</summary>
    Rerank,

    /// <summary>Binary verdict step (Gate 2 / Check A): ROUTE_FAST/ROUTE_STRONG or SUFFICIENT/EXPAND.</summary>
    Decide,

    /// <summary>Stream (or buffer) a generation from the flow's fast or strong model.</summary>
    Generate,

    /// <summary>Binary verdict on the produced draft (Gate 4 / Check B): PASS/FAIL.</summary>
    Verify,

    /// <summary>Multi-way branch: the decision value selects one of N choices, each with its own model.</summary>
    Switch,

    /// <summary>Nested flow run as a loop body: the parent evaluates the subflow's draft and re-enters on failure.</summary>
    Subflow,
}

/// <summary>What a step does when its gate fails or its upstream errors.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FlowStepFailAction
{
    /// <summary>Stop the flow and keep whatever has been produced so far.</summary>
    Stop,

    /// <summary>Re-run the step, up to the step's retry limit, then stop if it still fails.</summary>
    Retry,

    /// <summary>Continue with the strong model slot (escalation) instead of retrying.</summary>
    Escalate,
}

/// <summary>
/// One node of a decision flow. Steps run in list order; the visual flow editor in the web
/// dashboard creates, reorders, duplicates, and removes these, and the runner interprets them.
/// </summary>
public sealed class FlowStep
{
    /// <summary>Stable per-step identifier so the editor can address a step across reorders.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public FlowStepKind Kind { get; set; }

    /// <summary>Disabled steps are skipped by the runner but stay visible in the editor.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Operator label shown in the editor and the request log.</summary>
    public string Label { get; set; } = string.Empty;

    // ── CodeSearch ────────────────────────────────────────────────────────────
    /// <summary>Candidate chunks requested from the code provider (Stage 1 top-K).</summary>
    public int TopK { get; set; } = 30;

    // ── Rerank / Decide gates ─────────────────────────────────────────────────
    /// <summary>Rerank: minimum score to keep a chunk. Decide: unused.</summary>
    public double Threshold { get; set; } = 0.45;

    /// <summary>
    /// Decide/Verify preset prompt: "route" (ROUTE_FAST/ROUTE_STRONG), "sufficient"
    /// (SUFFICIENT/EXPAND), or "verify" (PASS/FAIL). A non-empty
    /// <see cref="SystemPrompt"/> overrides the preset.
    /// </summary>
    public string Preset { get; set; } = "route";

    /// <summary>Optional custom system prompt for the verdict call.</summary>
    public string? SystemPrompt { get; set; }

    // ── Generate ──────────────────────────────────────────────────────────────
    /// <summary>"fast" or "strong" — which model slot of the flow this step generates from.</summary>
    public string ModelSlot { get; set; } = "fast";

    // ── Retry loop ────────────────────────────────────────────────────────────
    /// <summary>How many extra attempts a failing step gets before <see cref="OnFail"/> applies. 0 = none.</summary>
    public int MaxRetries { get; set; }

    /// <summary>What happens once the retry budget is exhausted (or immediately when it is 0).</summary>
    public FlowStepFailAction OnFail { get; set; } = FlowStepFailAction.Stop;

    /// <summary>
    /// Named instruction sets, one per retry attempt: attempt 1 uses entry 0, attempt 2 entry 1, …
    /// A retry with no entry falls back to the runner's generic fix prompt, so the base instruction
    /// is never repeated on top of a variation. Names resolve against the stored instruction sets.
    /// </summary>
    public List<string> RetryStoredPrompts { get; set; } = [];

    /// <summary>
    /// Optional model slot ("fast"/"strong") per retry attempt, so a refinement loop can hop to a
    /// different model on a later try. Empty entries fall back to the step's own slot.
    /// </summary>
    public List<string> RetryModelSlots { get; set; } = [];

    /// <summary>
    /// Optional explicit successor id. When any step declares one, the runner follows the
    /// Next/ErrorTargetId graph instead of the flat list order, so the canvas edges are the
    /// execution order. Empty means "fall through to the next enabled step in the list".
    /// </summary>
    public string? Next { get; set; }

    /// <summary>
    /// Optional id of the step to jump to when this gate's verdict fails and the on-fail action
    /// would otherwise stop — the visual "error exit" drawn from Decide/Verify nodes.
    /// </summary>
    public string? ErrorTargetId { get; set; }

    /// <summary>
    /// Explicit model mapping for a Generate step (or the model a switch choice points at).
    /// Null falls back to the fast/strong slot resolution, so flows with two models keep working.
    /// </summary>
    public int? ModelId { get; set; }

    /// <summary>Switch branches: the decision value picks one; each carries its own model target.</summary>
    public List<FlowSwitchChoice> Choices { get; set; } = [];

    /// <summary>
    /// Score floor for score-presets: a numeric verdict below this counts as a failed audit and
    /// drives the refine/escalate loop. Null disables the numeric comparison.
    /// </summary>
    public double? ScoreThreshold { get; set; }

    /// <summary>Subflow node: id of the flow record to run as a nested graph; the parent evaluates its draft.</summary>
    public int? SubflowId { get; set; }
}

/// <summary>One branch of a <see cref="FlowStepKind.Switch"/> step: a label matched against the
/// decision value plus the model target that branch sends the request to.</summary>
public sealed class FlowSwitchChoice
{
    public string Label { get; set; } = string.Empty;
    public int? ModelId { get; set; }
    public string? Slot { get; set; }
}

/// <summary>
/// The full definition of a flow mapping: the two model slots plus the ordered step graph.
/// Serialized as one JSON blob in <c>flows.definition_json</c>; named and reusable, so several
/// mappings (or nothing at all) can point at the same graph via <c>model_mappings.flow_id</c>.
/// </summary>
public sealed class FlowDefinition
{
    /// <summary>Stable ID of the fast primary model (default Stage 3 generation).</summary>
    public int? FastModelId { get; set; }

    /// <summary>Stable ID of the strong model used by escalation and verification retries.</summary>
    public int? StrongModelId { get; set; }

    /// <summary>Ordered step graph. Empty means the mapping is not a flow.</summary>
    public List<FlowStep> Steps { get; set; } = [];

    /// <summary>The canonical four-stage flow (search, rerank, pre-flight, generate, verify).</summary>
    public static FlowDefinition Canonical(int? fastModelId, int? strongModelId) => new()
    {
        FastModelId = fastModelId,
        StrongModelId = strongModelId,
        Steps =
        [
            new() { Kind = FlowStepKind.CodeSearch, Label = "Code search", TopK = 30, Enabled = false },
            new() { Kind = FlowStepKind.Rerank, Label = "Rerank + gate", Threshold = 0.45 },
            new() { Kind = FlowStepKind.Decide, Label = "Pre-flight route", Preset = "route" },
            new() { Kind = FlowStepKind.Generate, Label = "Fast generation", ModelSlot = "fast" },
            new() { Kind = FlowStepKind.Verify, Label = "Quality audit", Preset = "verify", MaxRetries = 1, OnFail = FlowStepFailAction.Retry },
        ],
    };

    /// <summary>Deep-copies this definition with a fresh step graph (editor "duplicate flow").</summary>
    public FlowDefinition Duplicate()
    {
        FlowDefinition copy = new()
        {
            FastModelId = FastModelId,
            StrongModelId = StrongModelId,
            Steps = [.. Steps.Select(s => new FlowStep
            {
                Id = Guid.NewGuid().ToString("N"),
                Kind = s.Kind,
                Enabled = s.Enabled,
                Label = s.Label,
                TopK = s.TopK,
                Threshold = s.Threshold,
                Preset = s.Preset,
                SystemPrompt = s.SystemPrompt,
                ModelSlot = s.ModelSlot,
                MaxRetries = s.MaxRetries,
                OnFail = s.OnFail,
                RetryStoredPrompts = [.. s.RetryStoredPrompts],
                RetryModelSlots = [.. s.RetryModelSlots],
                Next = s.Next,
                ErrorTargetId = s.ErrorTargetId,
            })],
        };
        return copy;
    }
}

/// <summary>
/// A named, reusable flow graph. Flows live in their own <c>flows</c> table so any number of model
/// mappings can reference the same graph by <c>flow_id</c>, and the editor can duplicate a tuned
/// graph into a new name in one click.
/// </summary>
internal sealed class FlowRecord
{
    /// <summary>Stable unique identifier; assigned by the store when created.</summary>
    public int Id { get; set; }

    /// <summary>Operator-facing name; unique across flows.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The step graph this flow runs.</summary>
    public FlowDefinition Definition { get; set; } = new();

    /// <summary>Deep copy under a "… copy" name, so a tuned graph is one click from a variant.</summary>
    public FlowRecord Duplicate() => new()
    {
        Name = Name + " copy",
        Definition = Definition.Duplicate(),
    };

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}