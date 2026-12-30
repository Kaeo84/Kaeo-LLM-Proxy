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
    private readonly Func<string, JsonObject, CancellationToken, Task<string?>> _mcpToolCall;

    public DecisionFlowRunner(AppSettings settings, HttpClient http, Func<string, JsonObject, CancellationToken, Task<string?>> mcpToolCall)
    {
        _settings = settings;
        _http = http;
        _mcpToolCall = mcpToolCall;
    }

    /// <summary>One client request being run through a flow.</summary>
    internal sealed class FlowRequest
    {
        public required ModelMapping Flow { get; init; }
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

    internal async Task<FlowResult> RunAsync(FlowRequest req, CancellationToken ct)
    {
        FlowDefinition flow = req.Flow.Flow!;
        StringBuilder trace = new();
        List<Chunk> chunks = [];
        string? draft = null;
        string slot = "fast";

        ModelMapping? Resolve(int? id, string fallbackSlot) =>
            id is > 0 and int targetId ? _settings.FindModelMappingById(targetId) : null;

        ModelMapping? fast = Resolve(flow.FastModelId, "fast");
        ModelMapping? strong = flow.StrongModelId is > 0 ? Resolve(flow.StrongModelId, "strong") : fast;
        ModelMapping? decision = _settings.DecisionModelId is > 0 ? _settings.FindModelMappingById(_settings.DecisionModelId.Value) : null;

        foreach (FlowStep step in flow.Steps.Where(s => s.Enabled))
        {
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
                    string? verdict = await VerdictAsync(decision, step, BuildDecideUser(req.Messages, chunks), ct);
                    if (verdict is not null)
                    {
                        bool strongRoute = verdict.Contains("STRONG", StringComparison.Ordinal)
                            || verdict.Contains("EXPAND", StringComparison.Ordinal);
                        slot = strongRoute ? "strong" : "fast";
                        trace.Append($"gate2={verdict}; ");
                    }
                    break;
                }
                case FlowStepKind.Generate:
                {
                    ModelMapping target = (slot == "strong" ? strong : fast) ?? fast;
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
                    if (verdict is not null && verdict.Contains("FAIL", StringComparison.Ordinal))
                    {
                        int attempts = 0;
                        while (attempts < step.MaxRetries)
                        {
                            attempts++;
                            ModelMapping target = (step.OnFail == FlowStepFailAction.Escalate ? strong : fast) ?? strong ?? fast;
                            if (target is null)
                                break;
                            draft = await GenerateAsync(target, req, chunks,
                                $"The previous answer was flagged as possibly incomplete or wrong. Fix missing implementations, invented APIs, and unclosed blocks. Previous draft:\n{draft}", ct);
                            trace.Append($"retry{attempts}={slot}; ");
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

    private async Task<List<Chunk>> SearchCodeAsync(string query, int topK, CancellationToken ct)
    {
        JsonObject args = new() { ["query"] = query, ["topK"] = topK };
        string? text = await _mcpToolCall("code_search", args, ct);
        return text is null ? [] : ParseCodeSearch(text);
    }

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
        _ => string.Empty,
    };

    // ── Generation ────────────────────────────────────────────────────────────

    private async Task<string?> GenerateAsync(ModelMapping target, FlowRequest req, List<Chunk> chunks, string? fixInstructions, CancellationToken ct)
    {
        JsonArray messages = [.. req.Messages];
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

    private static void WriteRaw(FlowRequest req, string text)
    {
        if (req.ClientStream is null)
            return;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        req.ClientStream.Write(bytes, 0, bytes.Length);
        req.ClientStream.Flush();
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