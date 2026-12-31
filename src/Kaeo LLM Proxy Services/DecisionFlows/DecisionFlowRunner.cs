using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Models;
using Serilog;

namespace Kaeo.LlmProxy.Services.DecisionFlows;

/// <summary>
/// Executes a flow mapping's step graph (see <see cref="FlowDefinition"/>). The runner is
/// transport-agnostic: generation goes through the injected HttpClient against the chosen
/// mapping's upstream, Stage 1 code search goes through the injected MCP tool caller (the
/// Code Vector Store's <c>code_search</c>), and verdicts are single-token calls to the global
/// decision model. Every gate fails open — a missing decision model, a dead MCP server, or an
/// unparseable verdict downgrades to the safe default and is recorded in the trace.
/// </summary>
internal sealed class DecisionFlowRunner
{
    private readonly AppSettings _settings;
    private readonly HttpClient _http;
    private readonly Func<string, int, CancellationToken, Task<List<Chunk>>> _search;

    public DecisionFlowRunner(AppSettings settings, HttpClient http, Func<string, int, CancellationToken, Task<List<Chunk>>> search)
    {
        _settings = settings;
        _http = http;
        _search = search;
    }

    /// <summary>One client request being run through a flow.</summary>
    internal sealed class FlowRequest
    {
        public required FlowDefinition Flow { get; init; }
        public required JsonArray Messages { get; init; }
        public bool Stream { get; init; }
        public JsonObject? ExtraBody { get; init; }
        /// <summary>Client SSE stream; frames are written here when <see cref="Stream"/> is true.</summary>
        public Stream? ClientStream { get; init; }
    }

    /// <summary>What the runner produced: a full OpenAI chat-completion body, or the fact that it streamed.</summary>
    internal sealed class FlowResult
    {
        public string? Body { get; set; }
        public bool Streamed { get; set; }
        public string Trace { get; set; } = string.Empty;
    }

    internal sealed record Chunk(string Title, string Content, double Score);

    // Guards ClientStream: the keep-alive ticker and the frame writer both write, and Stream is
    // not thread-safe, so every write goes through this lock.
    private readonly object _writeLock = new();

    internal async Task<FlowResult> RunAsync(FlowRequest req, CancellationToken ct)
    {
        FlowDefinition flow = req.Flow;
        StringBuilder trace = new();
        List<Chunk> chunks = [];
        string? draft = null;
        string slot = "fast";
        ModelMapping? switchTarget = null;

        ModelMapping? Resolve(int? id, string fallbackSlot) =>
            id is > 0 and int targetId ? _settings.FindModelMappingById(targetId) : null;

        ModelMapping? fast = Resolve(flow.FastModelId, "fast");
        ModelMapping? strong = flow.StrongModelId is > 0 ? Resolve(flow.StrongModelId, "strong") : fast;
        ModelMapping? decision = _settings.DecisionModelId is > 0 ? _settings.FindModelMappingById(_settings.DecisionModelId.Value) : null;

        // Global refinement budget: per-step MaxRetries bounds each loop, this bounds the whole
        // graph so a chain of failing gates can never refine forever.
        int totalRetries = 0;

        // SSE keep-alive: verdict calls and retries can run for seconds with no client bytes, so a
        // comment frame ticks out at the configured interval for as long as the flow runs.
        CancellationTokenSource? keepAliveCts = null;
        Task? keepAlive = null;
        if (req.Stream && req.ClientStream is not null)
        {
            keepAliveCts = new CancellationTokenSource();
            int interval = _settings.SseKeepAliveIntervalSeconds > 0 ? _settings.SseKeepAliveIntervalSeconds : 15;
            keepAlive = KeepAliveAsync(req.ClientStream, interval, keepAliveCts.Token);
        }

        try
        {
        List<FlowStep> order = ResolveOrder(flow.Steps);
        for (int si = 0; si < order.Count; si++)
        {
            FlowStep step = order[si];
            switch (step.Kind)
            {
                case FlowStepKind.CodeSearch:
                {
                    string query = LastUserText(req.Messages);
                    if (query.Length > 0)
                    {
                        chunks = await SearchCodeAsync(query, step.TopK, ct);
                        trace.Append($"search={chunks.Count}; ");
                    }
                    break;
                }
                case FlowStepKind.Rerank:
                {
                    int before = chunks.Count;
                    chunks = [.. chunks.Where(c => c.Score >= step.Threshold)];
                    trace.Append($"gate1={chunks.Count}/{before}; ");
                    break;
                }
                case FlowStepKind.Decide:
                {
                    // Routing is fail-closed: a Decide step exists precisely to choose a model, so a
                    // missing decision model, a dead verdict call, or an unrecognized token all error
                    // the request instead of silently guessing a slot.
                    if (decision is null || string.IsNullOrWhiteSpace(decision.UpstreamUrl))
                        throw new InvalidOperationException(
                            "The flow has a Decide step but no decision model is configured (Settings → Decision flows → Decision model).");
                    string? verdict = await VerdictAsync(decision, step, BuildDecideUser(req.Messages, chunks), ct);
                    if (verdict is null)
                        throw new InvalidOperationException(
                            "The flow's Decide step: the decision model verdict call failed; routing is fail-closed, so the request errors instead of guessing a model.");
                    bool strongRoute = verdict.Contains("STRONG", StringComparison.Ordinal)
                        || verdict.Contains("EXPAND", StringComparison.Ordinal);
                    if (!strongRoute && !verdict.Contains("FAST", StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            $"The flow's Decide step: the decision model returned an unrecognized verdict '{verdict}'; expected ROUTE_FAST or ROUTE_STRONG.");
                    slot = strongRoute ? "strong" : "fast";
                    trace.Append($"gate2={verdict}; ");
                    break;
                }
                case FlowStepKind.Switch:
                {
                    // Multi-way branch: the decision value selects one of N choices; the chosen
                    // choice's model overrides the slot for the next Generate.
                    if (decision is null || string.IsNullOrWhiteSpace(decision.UpstreamUrl))
                        throw new InvalidOperationException(
                            "The flow has a Switch step but no decision model is configured (Settings → Decision flows → Decision model).");
                    string? value = await VerdictAsync(decision, step, BuildDecideUser(req.Messages, chunks), ct);
                    if (value is null)
                        throw new InvalidOperationException(
                            "The flow's Switch step: the decision model verdict call failed; switching is fail-closed.");
                    FlowSwitchChoice? choice = step.Choices
                        .FirstOrDefault(c => string.Equals(c.Label, value, StringComparison.OrdinalIgnoreCase))
                        ?? (step.Choices.Count > 0 ? step.Choices[0] : null);
                    if (choice is null)
                    {
                        trace.Append($"switch={value}(no-choice); ");
                        break;
                    }
                    switchTarget = choice.ModelId is > 0 ? Resolve(choice.ModelId.Value, "fast")
                        : string.Equals(choice.Slot, "strong", StringComparison.OrdinalIgnoreCase) ? strong : fast;
                    if (string.Equals(choice.Slot, "strong", StringComparison.OrdinalIgnoreCase)) slot = "strong";
                    trace.Append($"switch={choice.Label}; ");
                    break;
                }
                case FlowStepKind.Subflow:
                {
                    // Loop body: run the nested flow, hand its draft back to the parent gate, and
                    // re-enter on failure up to the step's retry budget and the global cap.
                    FlowRecord? sub = _settings.Flows.FirstOrDefault(f => f.Id == step.SubflowId);
                    if (sub is null)
                    {
                        trace.Append("subflow=missing; ");
                        break;
                    }
                    int subAttempts = 0;
                    while (true)
                    {
                        DecisionFlowRunner inner = new(_settings, _http, _search);
                        FlowResult subResult = await inner.RunAsync(new FlowRequest
                        {
                            Flow = sub.Definition,
                            Messages = req.Messages,
                            Stream = false,
                            ExtraBody = req.ExtraBody,
                        }, ct);
                        draft = ExtractDraft(subResult.Body);
                        string? verdict = await VerdictAsync(decision, step, BuildVerifyUser(req.Messages, chunks, draft), ct);
                        bool bad = VerdictFailed(step, verdict);
                        trace.Append($"subflow{subAttempts}={verdict ?? "unknown"}; ");
                        if (!bad || subAttempts >= step.MaxRetries || totalRetries >= _settings.DecisionFlowMaxTotalRetries)
                            break;
                        subAttempts++;
                        totalRetries++;
                    }
                    break;
                }
                case FlowStepKind.Generate:
                {
                    ModelMapping? target = step.ModelId is > 0 ? Resolve(step.ModelId.Value, slot)
                        : switchTarget ?? (slot == "strong" ? strong : fast) ?? fast;
                    switchTarget = null;
                    if (slot == "strong" && strong is null && step.ModelId is null)
                        throw new InvalidOperationException(
                            "The flow routed to the strong slot but the flow has no strong model configured.");
                    if (target is null)
                    {
                        trace.Append("generate=skipped(no-model); ");
                        break;
                    }
                    draft = await GenerateAsync(target, req, chunks, fixInstructions: null, ct);
                    trace.Append($"gen={slot}; ");
                    break;
                }
                case FlowStepKind.Verify:
                {
                    if (draft is null)
                        break;
                    string? verdict = await VerdictAsync(decision, step, BuildVerifyUser(req.Messages, chunks, draft), ct);
                    trace.Append($"gate3={verdict ?? "unknown"}; ");
                    // A bad decision here is handled conservatively: anything that is not an explicit
                    // PASS counts as FAIL and triggers the retry path, so an ambiguous audit token can
                    // never wave a draft through.
                    bool failed = VerdictFailed(step, verdict);
                    if (failed)
                    {
                        int attempts = 0;
                        while (attempts < step.MaxRetries && totalRetries < _settings.DecisionFlowMaxTotalRetries)
                        {
                            attempts++;
                            totalRetries++;
                            string retrySlot = attempts - 1 < step.RetryModelSlots.Count
                                && !string.IsNullOrWhiteSpace(step.RetryModelSlots[attempts - 1])
                                    ? step.RetryModelSlots[attempts - 1]
                                    : slot;
                            ModelMapping? target = (step.OnFail == FlowStepFailAction.Escalate || retrySlot == "strong"
                                ? strong
                                : fast) ?? strong ?? fast;
                            if (target is null)
                                break;
                            draft = await GenerateAsync(target, req, chunks, RetryFixInstructions(step, attempts, draft), ct);
                            trace.Append($"retry{attempts}={retrySlot}; ");
                        }
                        if (attempts == 0 && step.ErrorTargetId is string errorTarget)
                        {
                            // Visual error exit: jump straight to the linked step instead of stopping.
                            int targetIdx = order.FindIndex(s => s.Id == errorTarget);
                            if (targetIdx > si)
                            {
                                si = targetIdx - 1;
                                trace.Append($"error-jump→{errorTarget}; ");
                            }
                        }
                        if (attempts == 0 && step.OnFail == FlowStepFailAction.Stop
                            && _settings.DecisionVerificationAction == DecisionVerificationAction.WarnBanner && req.Stream)
                        {
                            WriteFrame(req, "assistant", "[Verification Warning: Possible incomplete code.]");
                        }
                    }
                    break;
                }
            }
        }

        }
        finally
        {
            keepAliveCts?.Cancel();
            if (keepAlive is not null)
            {
                try { await keepAlive; } catch (Exception) { /* the stream may already be closed */ }
            }
            keepAliveCts?.Dispose();
        }

        FlowResult result = new() { Trace = trace.ToString() };
        if (req.Stream)
        {
            result.Streamed = true;
            WriteFrame(req, "done", null);
        }
        else
        {
            result.Body = draft is null
                ? """{"choices":[{"message":{"content":""}}]}"""
                : JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { role = "assistant", content = draft } } },
                });
        }
        return result;
    }

    // ── Stage 1: code search through the Code Vector Store MCP tool ──────────

    private Task<List<Chunk>> SearchCodeAsync(string query, int topK, CancellationToken ct) => _search(query, topK, ct);

    /// <summary>
    /// Parses the human-formatted code_search reply ("📄 path (lines a-b)" / "Similarity: x%" /
    /// indented text) into chunks. Falls back to an empty list on anything unexpected.
    /// </summary>
    internal static List<Chunk> ParseCodeSearch(string text)
    {
        List<Chunk> chunks = [];
        string? title = null;
        double score = 0;
        StringBuilder body = new();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("📄", StringComparison.Ordinal))
            {
                if (title is not null && body.Length > 0)
                    chunks.Add(new Chunk(title, body.ToString().Trim(), score));
                // The marker is a surrogate pair, so split on it rather than slicing one char.
                title = line.Split("📄")[^1].Trim();
                body.Clear();
                score = 0;
            }
            else if (line.TrimStart().StartsWith("Similarity:", StringComparison.Ordinal))
            {
                string pct = line.TrimStart()["Similarity:".Length..].Trim().TrimEnd('%');
                double.TryParse(pct, System.Globalization.CultureInfo.InvariantCulture, out score);
                score /= 100.0;
            }
            else if (title is not null)
            {
                body.AppendLine(line.StartsWith("   ", StringComparison.Ordinal) ? line[3..] : line.TrimStart());
            }
        }
        if (title is not null && body.Length > 0)
            chunks.Add(new Chunk(title, body.ToString().Trim(), score));
        return chunks;
    }

    /// <summary>
    /// A gate verdict counts as failed when it is not an explicit PASS, or — for score presets —
    /// when the numeric score is below the step's threshold. Null verdicts are never "failed" here;
    /// callers decide whether a missing verdict is fatal.
    /// </summary>
    internal static bool VerdictFailed(FlowStep step, string? verdict)
    {
        if (verdict is null) return false;
        if (step.ScoreThreshold is double floor
            && double.TryParse(verdict, System.Globalization.CultureInfo.InvariantCulture, out double score))
            return score < floor;
        return !verdict.Contains("PASS", StringComparison.Ordinal);
    }

    /// <summary>Pulls the assistant text out of a non-streamed completion body; null when absent.</summary>
    internal static string? ExtractDraft(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("choices", out JsonElement choices)
                && choices.GetArrayLength() > 0
                && choices[0].TryGetProperty("message", out JsonElement message)
                && message.TryGetProperty("content", out JsonElement content)
                    ? content.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Execution order: when any enabled step declares an explicit <see cref="FlowStep.Next"/>
    /// successor, follow the graph from the step nothing points at; otherwise (the common case)
    /// the flat enabled-list order. Steps the chain never reaches still run, appended in list
    /// order, so a half-wired graph degrades instead of dropping work.
    /// </summary>
    internal static List<FlowStep> ResolveOrder(List<FlowStep> steps)
    {
        List<FlowStep> enabled = [.. steps.Where(s => s.Enabled)];
        if (enabled.Count == 0 || enabled.All(s => string.IsNullOrWhiteSpace(s.Next)))
            return enabled;

        Dictionary<string, FlowStep> byId = enabled
            .Where(s => !string.IsNullOrEmpty(s.Id))
            .GroupBy(s => s.Id!)
            .ToDictionary(g => g.Key, g => g.First());
        HashSet<string> pointed = [.. enabled
            .Where(s => !string.IsNullOrWhiteSpace(s.Next))
            .Select(s => s.Next!)];
        FlowStep head = enabled.FirstOrDefault(s => string.IsNullOrEmpty(s.Id) || !pointed.Contains(s.Id)) ?? enabled[0];

        List<FlowStep> order = [];
        HashSet<FlowStep> seen = [];
        for (FlowStep? cur = head; cur is not null && seen.Add(cur);)
        {
            order.Add(cur);
            cur = !string.IsNullOrWhiteSpace(cur.Next) && byId.TryGetValue(cur.Next, out FlowStep? next) ? next : null;
        }
        foreach (FlowStep orphan in enabled)
            if (!seen.Contains(orphan))
                order.Add(orphan);
        return order;
    }

    // ── Verdict calls (Gate 2 / Check A / Gate 4 / Check B) ──────────────────

    private async Task<string?> VerdictAsync(ModelMapping? decision, FlowStep step, string user, CancellationToken ct)
    {
        if (decision is null || string.IsNullOrWhiteSpace(decision.UpstreamUrl))
            return null;

        string system = !string.IsNullOrWhiteSpace(step.SystemPrompt)
            ? step.SystemPrompt
            : PresetPrompt(step.Preset);
        if (system.Length == 0)
            return null;

        JsonObject body = new()
        {
            ["model"] = decision.ModelName,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user }),
            ["max_tokens"] = 1,
            ["temperature"] = 0,
        };

        try
        {
            using HttpRequestMessage request = new(HttpMethod.Post, $"{decision.UpstreamUrl.TrimEnd('/')}/v1/chat/completions")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            ApplyApiKey(request, decision);
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, decision.UpstreamTimeoutSeconds)));
            using HttpResponseMessage response = await _http.SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            string text = await response.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = JsonDocument.Parse(text);
            string? content = doc.RootElement.TryGetProperty("choices", out JsonElement choices)
                && choices.GetArrayLength() > 0
                && choices[0].TryGetProperty("message", out JsonElement message)
                && message.TryGetProperty("content", out JsonElement c)
                    ? c.GetString()
                    : null;
            return content?.Trim().ToUpperInvariant();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            Log.Warning(ex, "Decision model verdict call failed; gate fails open");
            return null;
        }
    }

    internal static string PresetPrompt(string preset) => preset switch
    {
        "route" => "Classify the request. Answer with exactly one token: ROUTE_STRONG for high-risk multi-file refactors or architectural design tasks, ROUTE_FAST otherwise.",
        "sufficient" => "Does the retrieved code contain the target class/method? Answer with exactly one token: SUFFICIENT or EXPAND.",
        "verify" => "Audit the draft answer. Answer with exactly one token: FAIL if it leaves TODO/rest-of-code placeholders, invents methods or types absent from the provided context, loops, or leaves unclosed code blocks; otherwise PASS.",
        "score" => "Score the draft answer 0-100 for correctness and completeness against the provided context. Answer with the integer score only.",
        _ => string.Empty,
    };

    // ── Generation ────────────────────────────────────────────────────────────

    /// <summary>
    /// The fix prompt for one retry attempt: the generic repair text plus, when the step declares a
    /// named instruction set for this attempt, that set's instructions. Each retry therefore carries
    /// its own variation instead of repeating the same prompt, and an attempt without an entry keeps
    /// the generic text.
    /// </summary>
    private string RetryFixInstructions(FlowStep step, int attempt, string? draft)
    {
        string baseText =
            $"The previous answer was flagged as possibly incomplete or wrong. Fix missing implementations, invented APIs, and unclosed blocks. Previous draft:\n{draft}";
        if (attempt - 1 < step.RetryInstructions.Count)
        {
            string? name = step.RetryInstructions[attempt - 1];
            InstructionSet? set = string.IsNullOrWhiteSpace(name)
                ? null
                : _settings.InstructionSets.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
            if (set is not null && !string.IsNullOrWhiteSpace(set.Instructions))
                return baseText + "\n\n" + set.Instructions;
        }
        return baseText;
    }

    /// <summary>Writes SSE comment frames at a fixed interval until cancelled, so silent phases
    /// (verdict calls, retries) never leave the client stream idle.</summary>
    private async Task KeepAliveAsync(Stream stream, int intervalSeconds, CancellationToken ct)
    {
        byte[] frame = ": keep-alive\n\n"u8.ToArray();
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), ct);
                lock (_writeLock)
                {
                    stream.WriteAsync(frame, ct).GetAwaiter().GetResult();
                    stream.FlushAsync(ct).GetAwaiter().GetResult();
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // The flow ended or the client hung up; either way the ticker is done.
        }
    }

    private async Task<string?> GenerateAsync(ModelMapping target, FlowRequest req, List<Chunk> chunks, string? fixInstructions, CancellationToken ct)
    {
        // Deep-clone: adding the original nodes to a new array would re-parent them and throw.
        JsonArray messages = [.. req.Messages.Select(m => m!.DeepClone())];
        if (chunks.Count > 0 && fixInstructions is null)
        {
            StringBuilder context = new();
            foreach (Chunk chunk in chunks)
                context.AppendLine($"--- {chunk.Title} ---\n{chunk.Content}\n");
            messages.Insert(0, new JsonObject { ["role"] = "system", ["content"] = context.ToString() });
        }
        if (fixInstructions is not null)
            messages.Add(new JsonObject { ["role"] = "user", ["content"] = fixInstructions });

        JsonObject body = new()
        {
            ["model"] = target.ModelName,
            ["messages"] = messages,
            ["stream"] = req.Stream,
        };
        if (req.ExtraBody is not null)
            foreach (KeyValuePair<string, JsonNode?> pair in req.ExtraBody)
                body[pair.Key] = pair.Value?.DeepClone();

        try
        {
            using HttpRequestMessage request = new(HttpMethod.Post, $"{target.UpstreamUrl.TrimEnd('/')}/v1/chat/completions")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            ApplyApiKey(request, target);
            using HttpResponseMessage response = await _http.SendAsync(
                request, req.Stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct);
            if (!response.IsSuccessStatusCode)
                return null;

            if (!req.Stream)
            {
                string text = await response.Content.ReadAsStringAsync(ct);
                using JsonDocument doc = JsonDocument.Parse(text);
                return doc.RootElement.TryGetProperty("choices", out JsonElement choices)
                    && choices.GetArrayLength() > 0
                    && choices[0].TryGetProperty("message", out JsonElement message)
                    && message.TryGetProperty("content", out JsonElement c)
                        ? c.GetString()
                        : null;
            }

            // Stream: relay SSE frames to the client while buffering the assistant text. The
            // upstream's own [DONE] is suppressed; the runner emits the terminal frame.
            StringBuilder buffer = new();
            await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
            using StreamReader reader = new(stream, Encoding.UTF8);
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) is not null)
            {
                if (!line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (line.Length > 0) WriteRaw(req, line + "\n");
                    continue;
                }
                string payload = line["data:".Length..].Trim();
                if (payload == "[DONE]")
                    continue;
                WriteRaw(req, line + "\n");
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(payload);
                    if (doc.RootElement.TryGetProperty("choices", out JsonElement choices)
                        && choices.GetArrayLength() > 0
                        && choices[0].TryGetProperty("delta", out JsonElement delta)
                        && delta.TryGetProperty("content", out JsonElement c)
                        && c.ValueKind == JsonValueKind.String)
                    {
                        buffer.Append(c.GetString());
                    }
                }
                catch (JsonException) { /* keep-alive or comment frame */ }
            }
            return buffer.Length > 0 ? buffer.ToString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            Log.Warning(ex, "Flow generation against {Model} failed", target.ProxyName);
            return null;
        }
    }

    private void WriteFrame(FlowRequest req, string kind, string? content)
    {
        if (req.ClientStream is null)
            return;
        string frame = kind == "done"
            ? "data: [DONE]\n\n"
            : $"data: {JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content } } } })}\n\n";
        WriteRaw(req, frame);
    }

    private void WriteRaw(FlowRequest req, string text)
    {
        if (req.ClientStream is null)
            return;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        lock (_writeLock)
        {
            req.ClientStream.Write(bytes, 0, bytes.Length);
            req.ClientStream.Flush();
        }
    }

    private void ApplyApiKey(HttpRequestMessage request, ModelMapping mapping)
    {
        string? key = _settings.ResolveApiKey(mapping);
        if (!string.IsNullOrWhiteSpace(key))
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key.Trim());
    }

    private static string LastUserText(JsonArray messages)
    {
        for (int i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is not JsonObject message
                || message["role"]?.GetValue<string>() != "user"
                || message["content"] is null)
                continue;
            JsonNode content = message["content"]!;
            return content.GetValueKind() == JsonValueKind.String
                ? content.GetValue<string>() ?? string.Empty
                : string.Join('\n', content.AsArray().Select(p => p?["text"]?.GetValue<string>() ?? string.Empty));
        }
        return string.Empty;
    }

    private static string BuildDecideUser(JsonArray messages, List<Chunk> chunks)
    {
        StringBuilder user = new();
        user.Append("Request: ").Append(Truncate(LastUserText(messages), 2000));
        if (chunks.Count > 0)
            user.Append($"\nRetrieved {chunks.Count} code chunk(s).");
        return user.ToString();
    }

    private static string BuildVerifyUser(JsonArray messages, List<Chunk> chunks, string draft)
    {
        StringBuilder user = new();
        user.Append("Query: ").Append(Truncate(LastUserText(messages), 1000));
        if (chunks.Count > 0)
        {
            user.Append("\nContext:\n");
            foreach (Chunk chunk in chunks.Take(3))
                user.Append("--- ").Append(chunk.Title).Append(" ---\n").Append(Truncate(chunk.Content, 1000)).Append('\n');
        }
        user.Append("\nDraft:\n").Append(Truncate(draft, 2000));
        return user.ToString();
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}