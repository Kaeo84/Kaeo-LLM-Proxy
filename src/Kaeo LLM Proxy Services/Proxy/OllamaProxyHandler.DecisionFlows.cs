using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    private async Task<bool> TryHandleDecisionFlowAsync(
        HttpListenerRequest req, HttpListenerResponse resp, RequestLog log, CancellationToken ct)
    {
        string bodyText = req.HasEntityBody ? await ReadBodyAsync(req, ct) : string.Empty;

        ModelMapping? mapping = null;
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
                    && candidate.IsFlow)
                {
                    mapping = candidate;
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

        DecisionFlowRunner runner = new(
            _settings,
            _httpClient,
            (name, args, callCt) => _mcpServer.CallToolAsync(name, args, callCt));

        DecisionFlowRunner.FlowResult result = await runner.RunAsync(new DecisionFlowRunner.FlowRequest
        {
            Flow = mapping,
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