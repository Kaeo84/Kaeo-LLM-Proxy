using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Kaeo.LlmProxy.Web;

/// <summary>
/// The dashboard's Heartbeats section — the web counterpart of the Windows Heartbeats tab:
/// per-model liveness-ping and SSE keep-alive counters, the ping interval, and the
/// auto-discovery status line. Counters live in <see cref="StatisticsService"/>, so the rows are
/// merged here exactly the way MainForm.RefreshHeartbeats merges them.
/// </summary>
internal static partial class DashboardEndpoints
{
    private static void MapHeartbeat(WebApplication app, ProxyHostController controller)
    {
        // One row per mapped model plus any unmapped name that still reported counters. A ping
        // registers under the proxy name or the upstream model name while keep-alive frames are
        // counted under the name the client requested, so a single mapping can land on two
        // snapshot keys; PickSnapshot merges them instead of hiding one feature's activity.
        app.MapGet("/api/heartbeat", () =>
        {
            AppSettings settings = controller.Settings;
            Dictionary<string, ConnectionHealthSnapshot> snapshots = controller.Stats
                .GetConnectionHealthStats()
                .ToDictionary(s => s.Model, StringComparer.OrdinalIgnoreCase);

            List<HeartbeatRow> rows = [];
            foreach (ModelMapping mapping in settings.ModelMappings)
            {
                string modelName = string.IsNullOrWhiteSpace(mapping.ProxyName)
                    ? mapping.ModelName
                    : mapping.ProxyName;

                if (string.IsNullOrWhiteSpace(modelName))
                    continue;

                ConnectionHealthSnapshot? proxySnapshot = null;
                ConnectionHealthSnapshot? modelSnapshot = null;
                if (!string.IsNullOrWhiteSpace(mapping.ProxyName))
                    snapshots.TryGetValue(mapping.ProxyName, out proxySnapshot);
                if (!string.IsNullOrWhiteSpace(mapping.ModelName))
                    snapshots.TryGetValue(mapping.ModelName, out modelSnapshot);
                ConnectionHealthSnapshot? snapshot = PickSnapshot(proxySnapshot, modelSnapshot);

                if (!string.IsNullOrWhiteSpace(mapping.ProxyName))
                    snapshots.Remove(mapping.ProxyName);
                if (!string.IsNullOrWhiteSpace(mapping.ModelName))
                    snapshots.Remove(mapping.ModelName);

                rows.Add(new HeartbeatRow(
                    modelName,
                    mapping.IsEnabled && mapping.EnableHeartbeats,
                    mapping.IsEnabled && mapping.EnableSseKeepAlive && settings.EnableSseKeepAlive,
                    snapshot?.Attempts ?? 0,
                    snapshot?.Failures ?? 0,
                    snapshot?.LastStatus ?? "Not checked",
                    snapshot?.LastError ?? string.Empty,
                    NeverOrDefault(snapshot?.LastAttemptUtc),
                    snapshot?.Count ?? 0,
                    NeverOrDefault(snapshot?.LastSentUtc)));
            }

            // Models that reported counters but are no longer mapped: neither feature's configuration
            // is known, so treat both as active rather than hiding the activity.
            rows.AddRange(snapshots.Values.Select(s => new HeartbeatRow(
                s.Model,
                true,
                true,
                s.Attempts,
                s.Failures,
                s.LastStatus,
                s.LastError,
                NeverOrDefault(s.LastAttemptUtc),
                s.Count,
                NeverOrDefault(s.LastSentUtc))));

            return Results.Json(new
            {
                heartbeatIntervalSeconds = settings.HeartbeatIntervalSeconds,
                minIntervalSeconds = AppSettings.MinHeartbeatIntervalSeconds,
                maxIntervalSeconds = AppSettings.MaxHeartbeatIntervalSeconds,
                discovery = new
                {
                    enabled = settings.EnableModelAutoDiscovery,
                    isRunning = controller.ModelDiscovery.IsRunning,
                    lastScanUtc = controller.ModelDiscovery.LastScanUtc,
                    lastResult = controller.ModelDiscovery.LastResult,
                },
                rows,
            });
        });

        // The section's "Reset counters" button: clears the in-memory connection-health counters,
        // matching the Windows tab's Reset button.
        app.MapPost("/api/heartbeat/reset", () =>
        {
            controller.Stats.ResetConnectionHealth();
            return Results.Json(new { ok = true });
        });
    }

    /// <summary>
    /// Turns a snapshot timestamp into null when the feature has never run for this model, so the
    /// front end can render an em dash instead of year 0001.
    /// </summary>
    private static DateTime? NeverOrDefault(DateTime? value) =>
        value is null or { Ticks: 0 } ? null : value;

    /// <summary>
    /// Combines the snapshots recorded under a mapping's proxy name and upstream model name.
    /// Mirrors MainForm.PickSnapshot: choosing one snapshot instead of merging would silently hide
    /// the other feature's activity.
    /// </summary>
    private static ConnectionHealthSnapshot? PickSnapshot(
        ConnectionHealthSnapshot? proxySnapshot,
        ConnectionHealthSnapshot? modelSnapshot)
    {
        if (proxySnapshot is null)
            return modelSnapshot;
        if (modelSnapshot is null)
            return proxySnapshot;

        // Same underlying entry reached through both names: merging would double every counter.
        if (string.Equals(proxySnapshot.Model, modelSnapshot.Model, StringComparison.OrdinalIgnoreCase))
            return proxySnapshot;

        return new ConnectionHealthSnapshot(
            proxySnapshot.Model,
            proxySnapshot.Attempts + modelSnapshot.Attempts,
            proxySnapshot.Count + modelSnapshot.Count,
            proxySnapshot.Failures + modelSnapshot.Failures,
            Later(proxySnapshot.LastAttemptUtc, modelSnapshot.LastAttemptUtc),
            Later(proxySnapshot.LastSentUtc, modelSnapshot.LastSentUtc),
            proxySnapshot.LastAttemptUtc >= modelSnapshot.LastAttemptUtc
                ? proxySnapshot.LastStatus
                : modelSnapshot.LastStatus,
            proxySnapshot.LastAttemptUtc >= modelSnapshot.LastAttemptUtc
                ? proxySnapshot.LastError
                : modelSnapshot.LastError);
    }

    /// <summary>Returns the later of two UTC timestamps, treating the default value as oldest.</summary>
    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>One model's connection-health row, covering both independent features.</summary>
    private sealed record HeartbeatRow(
        string Model,
        bool PingEnabled,
        bool KeepAliveEnabled,
        long Pings,
        long PingFailures,
        string LastStatus,
        string LastError,
        DateTime? LastPingUtc,
        long KeepAlivesSent,
        DateTime? LastKeepAliveUtc);
}