using System.Net;
using System.Net.Sockets;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Infrastructure.Mcp;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Core.Modules;
using Microsoft.Data.Sqlite;
using Serilog;

namespace Kaeo.LlmProxy.Services.Mcp;

/// <summary>
/// Owns the built-in MCP server lifecycle: persists endpoint settings through
/// <see cref="McpServerSettingsRepository"/>, (re)starts the listener on apply, and surfaces
/// status for the MCP tab. Tools are contributed by loaded modules via
/// <see cref="McpServerOptionsFactory"/>.
/// </summary>
internal sealed class McpServerService : IAsyncDisposable
{
    private readonly McpServerSettingsRepository _repository;
    private readonly McpServerOptionsFactory _optionsFactory;
    private readonly ModuleHost _moduleHost;
    private readonly StatisticsService _statistics;
    private readonly ProxyAccessService _access;

    private McpServerHost? _host;
    private McpApiExplorer? _apiExplorer;
    private string _status = "Stopped";

    // Serializes start/stop/restart/apply so a settings apply and a dashboard Start click cannot
    // both create hosts and race on the listener bind (leaking the losing host's listener).
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    public McpServerService(AppDatabase database, ModuleHost moduleHost, StatisticsService statistics, ProxyAccessService access)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(moduleHost);
        ArgumentNullException.ThrowIfNull(statistics);
        ArgumentNullException.ThrowIfNull(access);

        _repository = new McpServerSettingsRepository(database);
        _optionsFactory = new McpServerOptionsFactory(moduleHost);
        _moduleHost = moduleHost;
        _statistics = statistics;
        _access = access;
    }

    public bool IsRunning => _host?.IsRunning == true;

    /// <summary>
    /// Listen address the running host bound to (from the settings snapshot used at start).
    /// Empty while not running.
    /// </summary>
    public string ListenAddress { get; private set; } = string.Empty;

    /// <summary>Listen port the running host bound to. Zero while not running.</summary>
    public int ListenPort { get; private set; }

    /// <summary>Client-facing MCP endpoint URL when running; otherwise null.</summary>
    public string? EndpointUrl => _host is { IsRunning: true } host ? host.EndpointUrl : null;

    /// <summary>Current display status (also delivered via <see cref="StatusChanged"/>).</summary>
    public string Status => _status;

    /// <summary>Aggregate statistics and request logs for the MCP server.</summary>
    public StatisticsService Statistics => _statistics;

    public event EventHandler<string>? StatusChanged;

    /// <summary>Explorer serving the MCP OpenAPI document and Scalar page while running.</summary>
    public McpApiExplorer? ApiExplorer => _apiExplorer;

    public McpServerSettings LoadSettings() => _repository.LoadServerSettings();

    public void SaveSettings(McpServerSettings settings) => _repository.SaveServerSettings(settings);

    /// <summary>
    /// Calls an MCP tool exposed by this server over its own HTTP endpoint (JSON-RPC
    /// <c>tools/call</c>) and returns the first text content of the result, or null when the
    /// server is not running or the call failed. Used by host features that reuse module tools
    /// in-process — decision flows call the Code Vector Store's <c>code_search</c> this way —
    /// without the host referencing any module assembly.
    /// </summary>
    public async Task<string?> CallToolAsync(string toolName, System.Text.Json.Nodes.JsonObject arguments, CancellationToken cancellationToken = default)
    {
        string? endpoint = EndpointUrl;
        if (endpoint is null)
            return null;

        try
        {
            string body = System.Text.Json.JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/call",
                @params = new { name = toolName, arguments },
            });
            using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");

            using HttpResponseMessage response = await new HttpClient().SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ExtractToolText(text);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.IO.IOException)
        {
            Serilog.Log.Warning(ex, "MCP tool call {Tool} failed", toolName);
            return null;
        }
    }

    /// <summary>
    /// Pulls the first text block out of a tools/call reply, which is either a plain JSON-RPC
    /// document or an SSE stream whose data frames carry one.
    /// </summary>
    internal static string? ExtractToolText(string body)
    {
        IEnumerable<string> jsonBodies = body.Contains("data:", StringComparison.Ordinal)
            ? body.Split('\n')
                .Where(l => l.StartsWith("data:", StringComparison.Ordinal))
                .Select(l => l["data:".Length..].Trim())
                .Where(l => l.Length > 0)
            : [body];

        foreach (string json in jsonBodies)
        {
            try
            {
                using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("result", out System.Text.Json.JsonElement result)
                    && result.TryGetProperty("content", out System.Text.Json.JsonElement content)
                    && content.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (System.Text.Json.JsonElement block in content.EnumerateArray())
                    {
                        if (block.TryGetProperty("text", out System.Text.Json.JsonElement text)
                            && text.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            return text.GetString();
                        }
                    }
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Not a JSON frame; keep looking.
            }
        }

        return null;
    }

    /// <summary>
    /// Starts the server when the persisted enabled flag is set, or unconditionally when
    /// <paramref name="forceStart"/> is true (an explicit dashboard Start click). Otherwise a no-op.
    /// </summary>
    public async Task StartAsync(bool forceStart = false, CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            await StartCoreAsync(forceStart, cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StartCoreAsync(bool forceStart, CancellationToken cancellationToken, McpServerSettings? settings = null)
    {
        // L15: accept an already-loaded snapshot so ApplySettingsAsync does not read the DB twice.
        settings ??= _repository.LoadServerSettings();
        if (!settings.Enabled && !forceStart)
        {
            RaiseStatus("Disabled");
            return;
        }

        try
        {
            if (_host is { IsRunning: true })
                await _host.StopAsync();

            // Recreate the host so fresh endpoint/auth settings always apply. The explorer is
            // only attached when enabled; the host 404s the spec/scalar paths without it.
            _host = new McpServerHost(settings, _optionsFactory.Build, _statistics, _access);
            // L14: rebuild the host snapshot each start so proxy port/explorer changes are reflected.
            _apiExplorer = settings.EnableApiExplorer ? new McpApiExplorer(_host, _moduleHost.BuildHostInfo()) : null;
            _host.ApiExplorer = _apiExplorer;

            await _host.StartAsync(cancellationToken);
            ListenAddress = string.IsNullOrWhiteSpace(settings.ListenAddress)
                ? "localhost"
                : settings.ListenAddress.Trim();
            ListenPort = settings.ListenPort;
            RaiseStatus($"Running at {_host.EndpointUrl}");
        }
        catch (Exception ex) when (ex is IOException or SocketException or HttpListenerException or ArgumentException or InvalidOperationException or SqliteException)
        {
            // Do not leave the previous run's endpoint on display next to a failure status.
            ListenAddress = string.Empty;
            ListenPort = 0;
            _apiExplorer = null;
            RaiseStatus($"Failed to start: {ex.Message}");
            Log.Error(ex, "MCP server failed to start");
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        if (_host is { IsRunning: true })
            await _host.StopAsync();

        _apiExplorer = null;
        ListenAddress = string.Empty;
        ListenPort = 0;
        RaiseStatus("Stopped");
    }

    /// <summary>Stops the server when running, then starts it again with the persisted settings.</summary>
    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken);
        try
        {
            if (_host is { IsRunning: true })
                await _host.StopAsync();

            await StartCoreAsync(forceStart: true, cancellationToken);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>Re-reads persisted settings and restarts (or stops) the listener accordingly.</summary>
    public async Task ApplySettingsAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            McpServerSettings settings = _repository.LoadServerSettings();
            if (settings.Enabled)
            {
                await StartCoreAsync(forceStart: false, CancellationToken.None, settings);
            }
            else if (_host is { IsRunning: true })
            {
                await StopCoreAsync();
            }
            else
            {
                RaiseStatus("Disabled");
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_host is { IsRunning: true })
                await _host.StopAsync();
            _host = null;
            _apiExplorer = null;
        }
        finally
        {
            _lifecycleLock.Release();
        }

        // L17: the lifecycle lock is terminal here; release its wait handle.
        _lifecycleLock.Dispose();
    }

    private void RaiseStatus(string status)
    {
        _status = status;
        try
        {
            StatusChanged?.Invoke(this, status);
        }
        catch (Exception ex)
        {
            // L16: a throwing subscriber (e.g. UI marshaling) must not masquerade as a start
            // failure when this is raised inside the lifecycle try-block.
            Log.Warning(ex, "MCP status subscriber threw while handling status {Status}", status);
        }
    }
}
