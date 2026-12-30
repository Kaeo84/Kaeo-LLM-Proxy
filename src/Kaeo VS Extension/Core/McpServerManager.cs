using Microsoft.VisualStudio.Shell;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.VisualStudio.Threading;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Kaeo.LlmProxy.VSExtension.Core;

/// <summary>
/// Manages all configured MCP servers: connects to them (HTTP Streamable or stdio),
/// pulls tool definitions via tools/list, caches them, and routes tool executions.
/// </summary>
internal sealed class McpServerManager
{
    private readonly ExtensionSettingsStore _settings;

    /// <summary>
    /// The live server map. Re-initialization builds a fresh dictionary and swaps the reference
    /// under <see cref="_serversLock"/>; readers snapshot the reference under the same lock and
    /// enumerate the (immutable-after-publish) snapshot. This avoids "Collection was modified"
    /// when a settings-change re-init races the heartbeat timer or a tool execution.
    /// </summary>
    private Dictionary<string, McpServer> _servers = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly object _serversLock = new();
    // RS0030's recommended JTF-aware gate; NotRecognized keeps SemaphoreSlim semantics.
    private readonly ReentrantSemaphore _initGate = ReentrantSemaphore.Create(
        1, ThreadHelper.JoinableTaskContext, ReentrantSemaphore.ReentrancyMode.NotRecognized);
    private int _heartbeatRunning;
    private Timer? _heartbeatTimer;
    private TimeSpan _heartbeatInterval = TimeSpan.FromMinutes(5);

    /// <summary>A stable snapshot of the server map safe to enumerate without holding the lock.</summary>
    private Dictionary<string, McpServer> ServersSnapshot
    {
        get { lock (_serversLock) return _servers; }
    }

    /// <summary>The settings instance <see cref="InitializeAsync"/> loaded; pulls are cached back into it.</summary>
    private ExtensionSettings? _loadedSettings;

    /// <summary>Raised when a server's health status changes.</summary>
    public event Action<McpServer, bool>? ServerHealthChanged;

    public McpServerManager(ExtensionSettingsStore settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>
    /// Loads all enabled MCP servers from settings and attempts to connect + pull tool definitions.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _initGate.ExecuteAsync(async () =>
        {
            var all = await _settings.LoadAsync().ConfigureAwait(false);
            _loadedSettings = all;
            _heartbeatInterval = TimeSpan.FromMinutes(Math.Max(1, all.Defaults?.HeartbeatMinutes ?? 5));

            // Build a fresh map and swap it in atomically so a concurrent heartbeat/tool call
            // never observes a half-built collection.
            var map = new Dictionary<string, McpServer>(StringComparer.OrdinalIgnoreCase);
            foreach (var server in all.McpServers ?? [])
            {
                if (!server.Enabled || string.IsNullOrWhiteSpace(server.Name))
                    continue;
                // The built-in VS tools are synthesized in GetAvailableToolDefinitions; never connect/pull.
                if (string.Equals(server.Transport, "builtin", StringComparison.OrdinalIgnoreCase))
                    continue;
                map[server.Name!] = server;
            }
            lock (_serversLock) _servers = map;

            foreach (var server in map.Values)
                Observe(PullAndCacheAsync(server, ct));

            // Start heartbeat monitoring
            StartHeartbeat();
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Attaches a fault observer to a fire-and-forget task so a failure is logged instead of
    /// surfacing later as an UnobservedTaskException from the finalizer thread.
    /// </summary>
    private static void Observe(Task task)
    {
        // The continuation only logs; DebugLog never throws, so the continuation task
        // itself cannot fault and needs no further observation.
#pragma warning disable VSTHRD110
        task.ContinueWith(
            t => DebugLog.Error("Background MCP operation failed.", t.Exception),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
#pragma warning restore VSTHRD110
    }

    /// <summary>
    /// Starts periodic heartbeat monitoring for all enabled servers.
    /// </summary>
    private void StartHeartbeat()
    {
        StopHeartbeat();
        _heartbeatTimer = new Timer(
            _ => Observe(HeartbeatAsync()),
            null,
            _heartbeatInterval,
            _heartbeatInterval);
    }

    /// <summary>
    /// Stops the heartbeat timer.
    /// </summary>
    public void StopHeartbeat()
    {
        _heartbeatTimer?.Dispose();
        _heartbeatTimer = null;
    }

    /// <summary>
    /// Periodic health check for all enabled servers.
    /// </summary>
    private async Task HeartbeatAsync()
    {
        // Skip a tick if the previous heartbeat is still running (a slow probe must not stack
        // overlapping cycles that mutate the same servers concurrently).
        if (Interlocked.CompareExchange(ref _heartbeatRunning, 1, 0) != 0)
            return;
        try
        {
            // L10: only HTTP servers can be connectivity-probed. stdio has no test and builtin is
            // always available; probing them would throw and mark them permanently stale.
            foreach (var server in ServersSnapshot.Values.Where(s => s.Enabled
                && string.Equals(s.Transport, "http", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    await TestConnectionAsync(server).ConfigureAwait(false);
                    bool wasStale = server.Stale;
                    server.Stale = false;
                    if (wasStale)
                        ServerHealthChanged?.Invoke(server, true);
                }
                catch
                {
                    if (!server.Stale)
                    {
                        server.Stale = true;
                        ServerHealthChanged?.Invoke(server, false);
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _heartbeatRunning, 0);
        }
    }

    /// <summary>
    /// Returns all servers that are enabled but currently unhealthy.
    /// </summary>
    public IReadOnlyList<McpServer> GetUnhealthyServers()
    {
        return [.. ServersSnapshot.Values.Where(s => s.Enabled && s.Stale)];
    }

    /// <summary>
    /// Background pull used during initialization: never throws, so one dead server cannot fault
    /// an unobserved task. Cached definitions are kept and the server is marked stale.
    /// </summary>
    private async Task PullAndCacheAsync(McpServer server, CancellationToken ct)
    {
        try
        {
            await PullToolsAsync(server, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            server.Stale = true;
            DebugLog.Error($"MCP server '{server.Name}' could not be reached; keeping cached tools.", ex);
        }
    }

    /// <summary>
    /// Probes a server without changing any state. Performs the MCP <c>initialize</c> handshake so
    /// an endpoint that merely answers HTTP is not mistaken for a working server, and falls back to
    /// <c>tools/list</c> if the handshake is declined (some servers reject our protocol version but
    /// still serve tools). Returns a human-readable summary; throws when unreachable.
    /// </summary>
    public async Task<string> TestConnectionAsync(McpServer server, CancellationToken ct = default)
    {
        if (string.Equals(server.Transport, "stdio", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException(
                "The stdio transport is not implemented yet, so connectivity cannot be tested. Use an HTTP (streamable) endpoint.");

        if (string.IsNullOrWhiteSpace(server.Url))
            throw new InvalidOperationException("No URL is configured for this server.");

        if (!Uri.TryCreate(server.Url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("The URL must be an absolute http:// or https:// address.");

        // A dead endpoint would otherwise sit on HttpClient's 100s default and look like a hang.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;

        try
        {
            var (name, version) = await InitializeHttpAsync(server.Url!, server.ApiKey, token).ConfigureAwait(false);
            var summary = string.IsNullOrEmpty(version) ? name : $"{name} {version}";
            DebugLog.Info($"MCP test '{server.Name}': connected ({summary}).");
            return $"Connected to {summary}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            DebugLog.Warn($"MCP test '{server.Name}': timed out after 15s.");
            throw new TimeoutException("The server did not respond within 15 seconds.");
        }
        catch (Exception ex)
        {
            // initialize declined or unsupported - confirm the endpoint still serves tools before failing.
            var tools = await PullToolsHttpAsync(server.Url!, server.ApiKey, token).ConfigureAwait(false);
            DebugLog.Info($"MCP test '{server.Name}': connected via tools/list ({tools.Count} tools).");
            return $"Connected - {tools.Count} tool(s) available (initialize handshake declined: {ex.GetBaseException().Message})";
        }
    }

    /// <summary>Sends an MCP <c>initialize</c> request and returns the advertised server name/version.</summary>
    private static async Task<(string Name, string Version)> InitializeHttpAsync(string url, string? apiKey, CancellationToken ct)
    {
        var session = new McpHttpSession(GetSharedHttpClient(url));
        try
        {
            var doc = await SendJsonRpcAsync(session, CreateInitializeRequest(), apiKey, ct).ConfigureAwait(false);
            var info = doc?["result"]?["serverInfo"];
            return (TextOf(info?["name"]), TextOf(info?["version"]));
        }
        finally
        {
            // The probe opened a server-side session; release it so tests don't leak sessions.
            await TerminateSessionAsync(session).ConfigureAwait(false);
        }
    }

    /// <summary>Reads a JSON value as text without throwing when the server sends a non-string.</summary>
    private static string TextOf(JsonNode? node)
    {
        if (node is null)
            return string.Empty;
        try
        {
            return node.GetValue<string>() ?? string.Empty;
        }
        catch
        {
            return node.ToString();
        }
    }

    /// <summary>
    /// Pulls a server's tools without touching the settings file. Callers that own an
    /// <see cref="ExtensionSettings"/> instance (the settings window) use this and persist the
    /// merged result themselves, so two writers never race on the same file.
    /// </summary>
    public Task<IReadOnlyList<McpTool>> FetchToolsAsync(McpServer server, CancellationToken ct = default)
        => PullToolsAsync(server, persist: false, ct);

    /// <summary>
    /// Connects to the MCP server and pulls its tool definitions via tools/list, merging them with
    /// the cached list so a refresh never discards the user's per-tool enable choices.
    /// Throws when the server cannot be reached so an explicit refresh can report why.
    /// </summary>
    public async Task<IReadOnlyList<McpTool>> PullToolsAsync(McpServer server, bool persist = true, CancellationToken ct = default)
    {
        IReadOnlyList<McpTool> pulled;

        // HTTP Streamable transport: POST /mcp with JSON-RPC tools/list.
        if (string.Equals(server.Transport, "http", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(server.Url))
            pulled = await PullToolsHttpAsync(server.Url!, server.ApiKey, ct).ConfigureAwait(false);
        // stdio transport: spawn process and send JSON-RPC over stdin/stdout.
        else if (string.Equals(server.Transport, "stdio", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(server.Command))
            pulled = await PullToolsStdioAsync(server, ct).ConfigureAwait(false);
        else
            return server.Tools ?? [];

        server.Tools = [.. MergeTools(server.Tools, pulled)];
        server.Stale = false;
        server.LastSyncUtc = DateTime.UtcNow;

        if (persist)
            await PersistLoadedAsync().ConfigureAwait(false);

        return server.Tools;
    }

    /// <summary>
    /// Keeps each tool's enable flag across a refresh. Tools that disappeared drop out, new tools
    /// arrive enabled, and a tool the user switched off stays off even after the server is re-queried.
    /// </summary>
    internal static IReadOnlyList<McpTool> MergeTools(McpTool[]? previous, IReadOnlyList<McpTool> pulled)
    {
        var enabledByName = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in previous ?? [])
            if (!string.IsNullOrWhiteSpace(tool.Name))
                enabledByName[tool.Name!] = tool.Enabled;

        foreach (var tool in pulled)
            if (!string.IsNullOrWhiteSpace(tool.Name))
                tool.Enabled = !enabledByName.TryGetValue(tool.Name!, out var enabled) || enabled;

        return pulled;
    }

    /// <summary>
    /// Persists the MCP-owned fields (tool cache, sync time, health) so they survive a restart.
    /// Merges into the CURRENT on-disk settings under the store's write lock: saving the whole
    /// snapshot loaded at init would clobber concurrent edits (connections, preferences,
    /// instructions) made by the settings window or other tools.
    /// </summary>
    private async Task PersistLoadedAsync()
    {
        if (_loadedSettings is null)
            return;

        var owned = new Dictionary<string, McpServer>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in ServersSnapshot.Values)
            if (!string.IsNullOrWhiteSpace(server.Name))
                owned[server.Name!] = server;

        await _settings.UpdateAsync(current =>
        {
            foreach (var server in current.McpServers ?? [])
            {
                if (server.Name is null || !owned.TryGetValue(server.Name, out var live))
                    continue;
                server.Tools = live.Tools;
                server.Stale = live.Stale;
                server.LastSyncUtc = live.LastSyncUtc;
                server.LastError = live.LastError;
            }
            return Task.CompletedTask;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns tool definitions in the Ollama/OpenAI tool schema format for the /api/chat "tools" field.
    /// Includes both external MCP server tools and built-in VS tools.
    /// </summary>
    public IReadOnlyList<JsonObject> GetAvailableToolDefinitions(IReadOnlyList<string>? allowedNames = null)
    {
        var result = new List<JsonObject>();

        // Built-in VS tools: expose the shipped definitions, honoring the per-tool enable flags
        // persisted under the synthetic "builtin" server. When that entry has not been saved yet
        // (or the built-in server is absent) every built-in tool stays enabled, preserving prior behavior.
        var builtinEntry = (_loadedSettings?.McpServers ?? [])
            .FirstOrDefault(s => string.Equals(s.Transport, "builtin", StringComparison.OrdinalIgnoreCase));
        if (builtinEntry is null || builtinEntry.Enabled)
        {
            var builtinEnabledByName = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in builtinEntry?.Tools ?? [])
                if (!string.IsNullOrWhiteSpace(t.Name))
                    builtinEnabledByName[t.Name!] = t.Enabled;

            foreach (var tool in BuiltInVsTools.GetToolDefinitions())
            {
                if (string.IsNullOrWhiteSpace(tool.Name)) continue;
                if (builtinEnabledByName.TryGetValue(tool.Name!, out var en) && !en) continue;
                if (allowedNames is not null && !allowedNames.Contains(tool.Name))
                    continue;
                result.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description ?? string.Empty,
                        ["parameters"] = tool.Schema?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
                    }
                });
            }
        }

        // Add external MCP server tools
        foreach (var server in ServersSnapshot.Values)
        {
            if (!server.Enabled) continue;
            foreach (var tool in server.Tools ?? [])
            {
                if (!tool.Enabled) continue;
                var runtimeName = $"{server.Name}-{tool.Name}";
                if (allowedNames is not null && !allowedNames.Contains(runtimeName) && !allowedNames.Contains(tool.Name ?? ""))
                    continue;
                result.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = runtimeName,
                        ["description"] = tool.Description ?? string.Empty,
                        ["parameters"] = tool.Schema?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
                    }
                });
            }
        }
        return result;
    }

    /// <summary>
    /// Executes a tool by routing to the correct MCP server based on the "<server>-<tool>" name prefix.
    /// Built-in VS tools (prefixed with "vs_") are handled directly without external server routing.
    /// </summary>
    public async Task<string> ExecuteToolAsync(string toolName, string? argumentsJson, CancellationToken ct = default)
    {
        // Check if this is a built-in VS tool
        if (toolName.StartsWith("vs_", StringComparison.Ordinal))
        {
            return await BuiltInVsTools.ExecuteAsync(toolName, argumentsJson, ct).ConfigureAwait(false);
        }

        // Route by the exact "<server-key>-<tool-name>" composite the definitions advertise.
        // Splitting on the first dash breaks when a server name itself contains a dash
        // (e.g. "AI-on-Proxy"), so instead match the full prefix per enabled server - longest
        // server name first so a name that is a prefix of another resolves to the longer one.
        var enabledServers = ServersSnapshot.Values.Where(s => s.Enabled).ToList();
        foreach (var server in enabledServers.OrderByDescending(s => s.Name?.Length ?? 0))
        {
            var prefix = $"{server.Name}-";
            if (string.IsNullOrEmpty(server.Name) || !toolName.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var actualToolName = toolName.Substring(prefix.Length);
            if ((server.Tools ?? []).Any(t => t.Name == actualToolName))
                return await ExecuteOnServerAsync(server, actualToolName, argumentsJson, ct).ConfigureAwait(false);
        }

        // Fallback: a bare tool name with no server prefix.
        foreach (var server in enabledServers)
        {
            if ((server.Tools ?? []).Any(t => t.Name == toolName))
                return await ExecuteOnServerAsync(server, toolName, argumentsJson, ct).ConfigureAwait(false);
        }

        return $"Tool '{toolName}' not found in any enabled MCP server.";
    }

    private async Task<string> ExecuteOnServerAsync(McpServer server, string toolName, string? argsJson, CancellationToken ct)
    {
        try
        {
            if (string.Equals(server.Transport, "http", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(server.Url))
            {
                return await ExecuteToolHttpAsync(server.Url!, server.ApiKey, toolName, argsJson, ct).ConfigureAwait(false);
            }
            if (string.Equals(server.Transport, "stdio", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(server.Command))
            {
                return await ExecuteToolStdioAsync(server, toolName, argsJson, ct).ConfigureAwait(false);
            }
            return $"Server '{server.Name}' has no supported transport.";
        }
        catch (Exception ex)
        {
            DebugLog.Error($"MCP tool '{toolName}' on server '{server.Name}' failed.", ex);
            return $"Tool execution failed: {ex.Message}";
        }
    }

    // --- HTTP Streamable transport (JSON-RPC over /mcp) ---

    private const string McpSessionIdHeader = "Mcp-Session-Id";

    /// <summary>
    /// Tracks an MCP session: the (shared) HttpClient and the session ID returned by initialize.
    /// The client is owned by <see cref="SharedHttpClients"/>, so a session never disposes it.
    /// </summary>
    private sealed class McpHttpSession
    {
        public HttpClient Http { get; }
        public string? SessionId { get; set; }

        public McpHttpSession(HttpClient http) => Http = http;
    }

    /// <summary>
    /// Shared HttpClient cache keyed by endpoint + credential. Creating a client per MCP
    /// operation burned an ephemeral socket each time (TIME_WAIT churn) on busy sessions;
    /// cached clients live for the process lifetime and reuse pooled connections. Per-session
    /// state (Mcp-Session-Id) therefore rides on individual requests, never on
    /// DefaultRequestHeaders, so concurrent sessions cannot corrupt each other.
    /// </summary>
    private static readonly ConcurrentDictionary<string, HttpClient> SharedHttpClients =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the shared HttpClient for the given MCP endpoint, created on first use with
    /// optional Bearer auth.
    /// </summary>
    private static HttpClient GetSharedHttpClient(string url) =>
        SharedHttpClients.GetOrAdd(url, u =>
        {
            // net48: recycle pooled connections via the service-point lease so a
            // process-lifetime client picks up DNS changes instead of pinning sockets.
            ServicePointManager.FindServicePoint(new Uri(u)).ConnectionLeaseTimeout =
                (int)TimeSpan.FromMinutes(5).TotalMilliseconds;
            return new HttpClient { BaseAddress = new Uri(u) };
        });

    /// <summary>
    /// Initialized MCP sessions cached per endpoint so a tool call costs a single tools/call
    /// round-trip instead of re-running initialize + initialized + call every time. A session
    /// the server has expired (HTTP 404) is dropped and re-initialized once.
    /// </summary>
    private static readonly ConcurrentDictionary<string, McpHttpSession> HttpSessions =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, ReentrantSemaphore> SessionLocks =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Upper bound for a single MCP tools/call over HTTP (builds/test runs can be slow).</summary>
    private static readonly TimeSpan HttpToolCallTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Thrown when the server rejects a request because the MCP session has expired (404).</summary>
    private sealed class McpSessionExpiredException : Exception
    {
        public McpSessionExpiredException() : base("The MCP session expired (HTTP 404).") { }
    }

    /// <summary>Returns an initialized session for the endpoint, creating and caching it on first use.</summary>
    private static async Task<McpHttpSession> GetInitializedSessionAsync(string url, string? apiKey, CancellationToken ct)
    {
        var gate = SessionLocks.GetOrAdd(url, _ => ReentrantSemaphore.Create(
            1, ThreadHelper.JoinableTaskContext, ReentrantSemaphore.ReentrancyMode.NotRecognized));
        return await gate.ExecuteAsync(async () =>
        {
            if (HttpSessions.TryGetValue(url, out var existing))
                return existing;

            var session = new McpHttpSession(GetSharedHttpClient(url));
            await SendJsonRpcAsync(session, CreateInitializeRequest(), apiKey, ct).ConfigureAwait(false);
            await SendJsonRpcAsync(session, CreateInitializedNotification(), apiKey, ct).ConfigureAwait(false);
            HttpSessions[url] = session;
            return session;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Drops a cached session and best-effort terminates it server-side.</summary>
    private static void InvalidateSession(string url)
    {
        if (HttpSessions.TryRemove(url, out var old))
            Observe(TerminateSessionAsync(old));
    }

    /// <summary>Sends a DELETE for the session ID so the server can release its state.</summary>
    private static async Task TerminateSessionAsync(McpHttpSession session)
    {
        if (string.IsNullOrEmpty(session.SessionId))
            return;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Delete, string.Empty);
            request.Headers.TryAddWithoutValidation(McpSessionIdHeader, session.SessionId);
            using var resp = await session.Http.SendAsync(request).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DebugLog.Verbose($"MCP session teardown failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Sends a request on a cached initialized session, re-initializing once if the server
    /// reports the session expired.
    /// </summary>
    private static async Task<JsonNode?> SendWithSessionAsync(string url, string? apiKey, JsonObject body, CancellationToken ct)
    {
        var session = await GetInitializedSessionAsync(url, apiKey, ct).ConfigureAwait(false);
        try
        {
            return await SendJsonRpcAsync(session, body, apiKey, ct).ConfigureAwait(false);
        }
        catch (McpSessionExpiredException)
        {
            InvalidateSession(url);
            session = await GetInitializedSessionAsync(url, apiKey, ct).ConfigureAwait(false);
            return await SendJsonRpcAsync(session, body, apiKey, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Builds the MCP <c>initialize</c> JSON-RPC request body.</summary>
    private static JsonObject CreateInitializeRequest(int id = 0) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["method"] = "initialize",
        ["params"] = new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["clientInfo"] = new JsonObject { ["name"] = "Kaeo LLM Proxy", ["version"] = "1.0" },
            ["capabilities"] = new JsonObject(),
        }
    };

    /// <summary>Builds the MCP <c>notifications/initialized</c> notification body (no id).</summary>
    private static JsonObject CreateInitializedNotification() => new()
    {
        ["jsonrpc"] = "2.0",
        ["method"] = "notifications/initialized"
    };

    /// <summary>Builds a <c>tools/list</c> JSON-RPC request body.</summary>
    private static JsonObject CreateToolsListRequest(int id = 1) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["method"] = "tools/list",
        ["params"] = new JsonObject()
    };

    /// <summary>Builds a <c>tools/call</c> JSON-RPC request body.</summary>
    private static JsonObject CreateToolsCallRequest(string toolName, string? argsJson, int id = 2) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["method"] = "tools/call",
        ["params"] = new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = argsJson is null ? new JsonObject() : JsonNode.Parse(argsJson)
        }
    };

    /// <summary>Parses a <c>tools/list</c> JSON-RPC response into enabled <see cref="McpTool"/> entries.</summary>
    private static List<McpTool> ParseToolsList(JsonNode? response)
    {
        var tools = new List<McpTool>();
        if (response?["result"]?["tools"] is JsonArray arr)
        {
            foreach (var t in arr)
            {
                tools.Add(new McpTool
                {
                    Name = t?["name"]?.GetValue<string>(),
                    Description = t?["description"]?.GetValue<string>(),
                    Schema = t?["inputSchema"],
                    Enabled = true
                });
            }
        }
        return tools;
    }

    /// <summary>
    /// Parses an SSE-framed response body, concatenating continuation "data:" lines per event
    /// and correlating the JSON-RPC id so a leading notification/ping is not mistaken for the
    /// response. MCP Streamable HTTP wraps JSON-RPC responses in SSE frames like:
    ///   event: message
    ///   data: {"jsonrpc":"2.0",...}
    /// </summary>
    private static JsonNode? ParseSseResponse(string sseBody, int? expectedId)
    {
        if (string.IsNullOrWhiteSpace(sseBody))
            return null;

        // Some servers answer with plain JSON (no SSE framing).
        if (sseBody.TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            try { return JsonNode.Parse(sseBody); }
            catch (System.Text.Json.JsonException) { }
        }

        // An SSE event is a run of field lines terminated by a blank line; its payload is the
        // concatenation of all its "data:" lines (continuation lines are spec-legal).
        var events = new List<JsonNode>();
        var data = new StringBuilder();
        void Flush()
        {
            if (data.Length == 0)
                return;
            try
            {
                var node = JsonNode.Parse(data.ToString());
                if (node != null)
                    events.Add(node);
            }
            catch (System.Text.Json.JsonException) { }
            data.Clear();
        }

        foreach (var raw in sseBody.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                Flush();
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var payload = line.Substring("data:".Length);
                if (payload.StartsWith(" ", StringComparison.Ordinal))
                    payload = payload.Substring(1);
                if (data.Length > 0)
                    data.Append('\n');
                data.Append(payload);
            }
        }
        Flush();

        if (events.Count == 0)
            return null;

        // Prefer the event whose JSON-RPC id matches the request.
        if (expectedId is int id)
        {
            foreach (var e in events)
                if (e["id"] is JsonValue v && v.TryGetValue<int>(out var eid) && eid == id)
                    return e;
        }
        // Otherwise take the first event that carries a result/error (a response, not a notification).
        foreach (var e in events)
            if (e["result"] is not null || e["error"] is not null)
                return e;
        return events[0];
    }

    /// <summary>
    /// Sends a JSON-RPC POST to the MCP endpoint and returns the parsed response body.
    /// Handles SSE-framed responses and tracks the session ID.
    /// </summary>
    private static async Task<JsonNode?> SendJsonRpcAsync(McpHttpSession session, JsonObject body, string? apiKey, CancellationToken ct)
    {
        // The client is shared across sessions, so the per-session ID and credential must ride
        // on the request itself instead of the client's DefaultRequestHeaders.
        var request = new HttpRequestMessage(HttpMethod.Post, string.Empty)
        {
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        // MCP Streamable HTTP requires the client to accept both JSON and SSE responses.
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (!string.IsNullOrEmpty(session.SessionId))
            request.Headers.TryAddWithoutValidation(McpSessionIdHeader, session.SessionId);

        int? expectedId = null;
        if (body["id"] is JsonValue idValue && idValue.TryGetValue<int>(out var id))
            expectedId = id;

        JsonNode? result;
        using (request)
        {
            using var resp = await session.Http.SendAsync(request, ct).ConfigureAwait(false);

            // A 404 on a request that carried a session ID means the server expired the session.
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound && !string.IsNullOrEmpty(session.SessionId))
                throw new McpSessionExpiredException();
            resp.EnsureSuccessStatusCode();

            // Capture session ID from response if present
            if (resp.Headers.TryGetValues(McpSessionIdHeader, out var values))
                session.SessionId = values.FirstOrDefault();

            // Notifications return 202 Accepted with no body
            if (resp.StatusCode == System.Net.HttpStatusCode.Accepted)
                return null;

            var respText = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

            // Parse SSE-framed response, correlating the JSON-RPC id.
            result = ParseSseResponse(respText, expectedId);
        }

        return result;
    }

    private static async Task<IReadOnlyList<McpTool>> PullToolsHttpAsync(string url, string? apiKey, CancellationToken ct)
    {
        var doc = await SendWithSessionAsync(url, apiKey, CreateToolsListRequest(), ct).ConfigureAwait(false);
        return ParseToolsList(doc);
    }

    private static async Task<string> ExecuteToolHttpAsync(string url, string? apiKey, string toolName, string? argsJson, CancellationToken ct)
    {
        // Bound the call with a generous per-request timeout (the shared client's default is too
        // short for long-running tools such as builds/test runs) while remaining cancellable.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(HttpToolCallTimeout);
        try
        {
            var doc = await SendWithSessionAsync(url, apiKey, CreateToolsCallRequest(toolName, argsJson), timeoutCts.Token).ConfigureAwait(false);
            return doc?["result"]?.ToJsonString() ?? string.Empty;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"MCP tool '{toolName}' did not complete within {HttpToolCallTimeout.TotalMinutes:0} minutes.");
        }
    }

    // --- stdio transport (JSON-RPC over stdin/stdout of a child process) ---

        /// <summary>
        /// Spawns the configured command, sends MCP initialize + tools/list over stdin, and returns
        /// the tool definitions read from stdout. The process is killed after the exchange.
        /// </summary>
        private static async Task<IReadOnlyList<McpTool>> PullToolsStdioAsync(McpServer server, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(server.Command))
                return [];

            var args = server.Args ?? [];
            // net48: IsNullOrWhiteSpace has no nullable annotation, so assert non-null.
            var process = StartProcess(server.Command!, args);
            try
            {
                // Send initialize request
                await WriteJsonRpcAsync(process, CreateInitializeRequest(), ct).ConfigureAwait(false);
                await ReadJsonRpcAsync(process, expectedId: 0, ct).ConfigureAwait(false);

                // Send initialized notification
                await WriteJsonRpcAsync(process, CreateInitializedNotification(), ct).ConfigureAwait(false);

                // Send tools/list
                await WriteJsonRpcAsync(process, CreateToolsListRequest(), ct).ConfigureAwait(false);
                var toolsResponse = await ReadJsonRpcAsync(process, expectedId: 1, ct).ConfigureAwait(false);

                return ParseToolsList(toolsResponse);
            }
            finally
            {
                KillProcess(process);
            }
        }

        /// <summary>
        /// Spawns the configured command, sends MCP initialize + tools/call over stdin, returns the
        /// tool result from stdout. The process is killed after the exchange.
        /// </summary>
        private static async Task<string> ExecuteToolStdioAsync(McpServer server, string toolName, string? argsJson, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(server.Command))
                return "No command configured for this stdio server.";

            var commandArgs = server.Args ?? [];
            // net48: IsNullOrWhiteSpace has no nullable annotation, so assert non-null.
            var process = StartProcess(server.Command!, commandArgs);
            try
            {
                // Send initialize
                await WriteJsonRpcAsync(process, CreateInitializeRequest(), ct).ConfigureAwait(false);
                await ReadJsonRpcAsync(process, expectedId: 0, ct).ConfigureAwait(false);

                // Send initialized notification
                await WriteJsonRpcAsync(process, CreateInitializedNotification(), ct).ConfigureAwait(false);

                // Send tools/call
                await WriteJsonRpcAsync(process, CreateToolsCallRequest(toolName, argsJson), ct).ConfigureAwait(false);
                var response = await ReadJsonRpcAsync(process, expectedId: 2, ct).ConfigureAwait(false);

                return response?["result"]?.ToJsonString() ?? string.Empty;
            }
            finally
            {
                KillProcess(process);
            }
        }

        private static Process StartProcess(string command, string[] args)
        {
            var info = new ProcessStartInfo
            {
                FileName = command,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            // Join args with correct Windows (CommandLineToArgvW) quoting so embedded quotes,
            // empty arguments, and trailing backslashes survive the round-trip to the child.
            if (args.Length > 0)
                info.Arguments = string.Join(" ", args.Select(QuoteWindowsArg));

            var process = new Process { StartInfo = info };
            // Drain stderr continuously: MCP servers log there, and an unread redirected
            // stderr pipe fills its buffer and deadlocks the child mid-exchange.
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    DebugLog.Info($"[mcp:{command}] {e.Data}");
            };
            process.Start();
            process.BeginErrorReadLine();
            return process;
        }

        /// <summary>
        /// Quotes a single argument per the Windows CommandLineToArgvW rules: backslashes are
        /// literal except when they precede a double quote (2n+1 backslashes + quote => n
        /// backslashes + literal quote), and trailing backslashes are doubled before the closing
        /// quote. Arguments with no whitespace or quotes are returned unchanged; an empty
        /// argument becomes "".
        /// </summary>
        private static string QuoteWindowsArg(string arg)
        {
            if (arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"'))
                return arg;

            var sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private static async Task WriteJsonRpcAsync(Process process, JsonObject body, CancellationToken ct)
        {
            var json = body.ToJsonString() + "\n";
            var bytes = Encoding.UTF8.GetBytes(json);
            await process.StandardInput.BaseStream.WriteAsync(bytes, 0, bytes.Length, ct).ConfigureAwait(false);
            await process.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
        }

        /// <summary>Per-read timeout for stdio JSON-RPC responses.</summary>
        private static readonly TimeSpan StdioReadTimeout = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Reads stdout lines until the JSON-RPC response with <paramref name="expectedId"/>
        /// arrives, skipping notifications, log noise, and responses to other requests. Each
        /// read is bounded by <see cref="StdioReadTimeout"/>; on expiry the child is killed so
        /// the blocked reader thread is released and no orphan process survives.
        /// </summary>
        private static async Task<JsonNode?> ReadJsonRpcAsync(Process process, int expectedId, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // net48: ReadLineAsync has no CancellationToken overload. Use Task.Run with
                // synchronous ReadLine; swallow read faults so killing the process on timeout
                // cannot surface later as an UnobservedTaskException.
                var readTask = Task.Run(() =>
                {
                    try { return process.StandardOutput.ReadLine(); }
                    catch (Exception) { return null; }
                });

                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delayTask = Task.Delay(StdioReadTimeout, delayCts.Token);
                var completed = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
                if (completed != readTask)
                {
                    ct.ThrowIfCancellationRequested();
                    KillProcess(process);
                    throw new TimeoutException($"MCP stdio server did not respond within {StdioReadTimeout.TotalSeconds:0} seconds.");
                }

                // Release the pending delay timer promptly instead of letting it linger.
                delayCts.Cancel();

            var line = await readTask.ConfigureAwait(false) ?? throw new IOException("MCP stdio server closed its output stream before responding.");
            if (string.IsNullOrWhiteSpace(line))
                    continue;

                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch (System.Text.Json.JsonException) { continue; } // non-JSON log noise on stdout

                if (node is JsonObject obj
                    && obj["id"] is JsonValue idValue
                    && idValue.TryGetValue<int>(out var id)
                    && id == expectedId)
                {
                    return node;
                }
            }
        }

        private static void KillProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    // L6: net48 Process.Kill() terminates only the direct child; a `cmd /c npx ...`
                    // launcher leaves node grandchildren running. Kill the whole tree via taskkill /T,
                    // falling back to the direct child if taskkill is unavailable.
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = "taskkill",
                            Arguments = $"/PID {process.Id} /T /F",
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        };
                        using var killer = Process.Start(psi);
                        killer?.WaitForExit(5000);
                    }
                    catch
                    {
                        process.Kill();
                    }
                    process.WaitForExit(5000);
                }
            }
            catch
            {
                // Process already gone.
            }
            finally
            {
                process.Dispose();
            }
        }
    }
