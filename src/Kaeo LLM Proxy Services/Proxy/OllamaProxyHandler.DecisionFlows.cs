using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Module.CodeVector;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services.DecisionFlows;

namespace Kaeo.LlmProxy.Services;

/// <summary>
/// Decision-flow entry point for OpenAI chat-completions requests. When the requested model is a
/// flow mapping and the global switch is on, the request runs through the flow's step graph
/// instead of the transparent passthrough; every other chat request falls through to passthrough
/// with its body handed over pre-read so the stream is never consumed twice.
/// </summary>
internal sealed partial class OllamaProxyHandler
{
    // Lazily built host-side code search. The engine lives in Core, so flows search code with no
    // module loaded; the MCP code_search tool is only the fallback for stores the host build did
    // not open (e.g. a custom VectorDatabasePath the module owns exclusively).
    private CodeVectorSearchService? _codeSearch;

    private async Task<bool> TryHandleDecisionFlowAsync(
        HttpListenerRequest req, HttpListenerResponse resp, RequestLog log, CancellationToken ct)
    {
        string bodyText = req.HasEntityBody ? await ReadBodyAsync(req, ct) : string.Empty;

        ModelMapping? mapping = null;
        FlowDefinition? flowDefinition = null;
        JsonArray messages = [];
        bool stream = false;
        JsonObject? extra = null;

        if (_settings.EnableDecisionFlows && bodyText.Length > 0)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(bodyText);
                JsonElement root = doc.RootElement;
                if (root.TryGetProperty("model", out JsonElement modelEl)
                    && modelEl.ValueKind == JsonValueKind.String
                    && _settings.FindModelMapping(modelEl.GetString()!) is { } candidate
                    && candidate.FlowId is int flowId
                    && _settings.Flows.FirstOrDefault(f => f.Id == flowId) is { } flow
                    && flow.Definition.Steps.Count > 0)
                {
                    mapping = candidate;
                    flowDefinition = flow.Definition;
                    if (root.TryGetProperty("messages", out JsonElement messagesEl)
                        && messagesEl.ValueKind == JsonValueKind.Array)
                    {
                        JsonArray parsed = new();
                        foreach (JsonElement message in messagesEl.EnumerateArray())
                            parsed.Add(JsonNode.Parse(message.GetRawText()));
                        messages = parsed;
                    }
                    stream = root.TryGetProperty("stream", out JsonElement streamEl)
                        && streamEl.ValueKind == JsonValueKind.True;
                    extra = JsonNode.Parse(root.GetRawText()) as JsonObject;
                    foreach (string key in new[] { "model", "messages", "stream" })
                        extra?.Remove(key);
                }
            }
            catch (JsonException)
            {
                // Not parseable JSON: let passthrough surface the upstream's own error.
            }
        }

        if (mapping is null)
        {
            await PassthroughAsync(req, resp, log, ct, null, bodyText);
            return true;
        }

        log.Model = mapping.ProxyName;
        log.UpstreamPath = "(decision flow)";

        _codeSearch ??= new CodeVectorSearchService(_moduleHost.Database, _settings);
        DecisionFlowRunner runner = new(
            _settings,
            _httpClient,
            async (query, topK, searchCt) =>
            {
                IReadOnlyList<SearchResult> results = await _codeSearch.SearchAsync(query, topK, searchCt);
                if (results.Count > 0)
                {
                    List<DecisionFlowRunner.Chunk> chunks = [];
                    foreach (SearchResult result in results)
                        chunks.Add(new DecisionFlowRunner.Chunk(
                            $"{result.FilePath} (lines {result.StartLine}-{result.EndLine})", result.Text, result.Similarity));
                    return chunks;
                }
                string? text = await _mcpServer.CallToolAsync("code_search",
                    new JsonObject { ["query"] = query, ["topK"] = topK }, searchCt);
                return text is null ? [] : DecisionFlowRunner.ParseCodeSearch(text);
            });

        DecisionFlowRunner.FlowResult result = await runner.RunAsync(new DecisionFlowRunner.FlowRequest
        {
            Flow = flowDefinition!,
            Messages = messages,
            Stream = stream,
            ExtraBody = extra,
            ClientStream = stream ? resp.OutputStream : null,
        }, ct);

        log.DebugSummary = result.Trace;
        log.StatusCode = 200;
        log.Status = RequestStatus.Success;

        if (result.Streamed)
        {
            resp.StatusCode = 200;
            resp.ContentType = "text/event-stream";
            resp.Close();
        }
        else
        {
            await WriteJsonRawAsync(resp, result.Body ?? "{}", ct);
        }
        return true;
    }
}