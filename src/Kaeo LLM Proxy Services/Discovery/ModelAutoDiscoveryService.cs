using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Serilog;

namespace Kaeo.LlmProxy.Services;

/// <summary>Outcome of a single model auto-discovery scan, for the dashboard and the Windows GUI.</summary>
/// <param name="Sources">Distinct upstreams scanned.</param>
/// <param name="FailedSources">Upstreams whose model list could not be read; their mappings were only judged on heartbeat evidence.</param>
/// <param name="Disabled">Mappings switched off because the model stayed unavailable past the grace period.</param>
/// <param name="BackUpstream">Mappings discovery had switched off whose model is upstream again; they stay off until their startup script or an operator enables them.</param>
/// <param name="Renamed">Mappings whose upstream model name was corrected to the id the endpoint actually reports.</param>
/// <param name="Messages">Per-source notes (errors and state changes) for display.</param>
internal sealed record ModelAutoDiscoveryResult(
    int Sources,
    int FailedSources,
    int Disabled,
    int BackUpstream,
    int Renamed,
    IReadOnlyList<string> Messages)
{
    public static ModelAutoDiscoveryResult None { get; } = new(0, 0, 0, 0, 0, []);

    public bool Changed => Disabled > 0 || BackUpstream > 0 || Renamed > 0;
}

/// <summary>
/// Retires <see cref="ModelMapping.AutoManaged"/> mappings whose model has gone away: it is either
/// absent from the upstream <c>/v1/models</c> list or unreachable for as long as the offline grace
/// period covers. It never creates mappings and never switches one back on.
/// </summary>
/// <remarks>
/// The split of responsibility is deliberate: a model's startup script owns its <em>identity</em> (the
/// friendly proxy name clients ask for) and its <em>placement</em> (the upstream URL it landed on),
/// while discovery owns <em>verification</em> — it reads the endpoint's model list and records the id
/// the server actually answers to. That is what keeps a reused port honest: if <c>:8082</c> used to
/// serve flint and now serves something else, the flint mapping is reported as a mismatch and retired
/// rather than silently re-pointed at the new tenant.
/// <para>
/// Every auto-managed mapping doubles as a discovery <em>source</em>: its upstream URL, credential and
/// upstream type identify one endpoint to poll. A mapping that is not auto-managed is invisible here —
/// turning auto-management on is the operator opting into being switched off automatically.
/// </para>
/// <para>
/// A model is only switched off on evidence: a <em>successful</em> model-list read whose ids do not
/// resolve to the mapping's model, or liveness probes that have kept failing. A failed read alone proves
/// nothing about which models exist, so an outage of the whole server never looks like "all the models
/// were deleted".
/// </para>
/// <para>
/// When a disabled model reappears it stays disabled, and the reason is rewritten to say so. Discovery
/// cannot know whether the upstream address on file is still the one the model answers on, so waking it
/// up would risk routing a live model at a dead port; the startup script's registration call is what
/// updates the address and wakes it, and an operator can always enable it by hand.
/// </para>
/// </remarks>
internal sealed class ModelAutoDiscoveryService : IDisposable
{
    /// <summary>
    /// Signature of the upstream model-list call, defaulted to
    /// <see cref="UpstreamModelMetadata.FetchModelsAsync"/> and overridable so tests can drive the
    /// reconciliation without a live server.
    /// </summary>
    internal delegate Task<UpstreamModelMetadata.FetchResult> ModelListFetcher(
        string upstreamUrl, string? apiKey, int timeoutSeconds, CancellationToken cancellationToken);

    private readonly AppSettings _settings;
    private readonly AppDatabase _database;
    private readonly ModelListFetcher _fetch;
    private readonly Func<string, int>? _heartbeatFailureCount;
    private readonly Func<DateTime> _utcNow;
    private readonly Action? _onMappingsChanged;
    private readonly SemaphoreSlim _scanGate = new(1, 1);

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _disposed;

    /// <summary>Raised after a scan that changed the mapping list, on the scanning thread.</summary>
    public event Action<ModelAutoDiscoveryResult>? ScanCompleted;

    /// <summary>UTC time of the last completed scan, or null when none has run.</summary>
    public DateTime? LastScanUtc { get; private set; }

    /// <summary>Result of the last completed scan, or null when none has run.</summary>
    public ModelAutoDiscoveryResult? LastResult { get; private set; }

    /// <summary>True while the background scan loop is running.</summary>
    public bool IsRunning => _loop is { IsCompleted: false };

    /// <param name="heartbeatFailureCount">
    /// Consecutive failed liveness probes for a proxy model name. Supplies the evidence for models whose
    /// upstream answers nothing at all, so a moved port can still be retired; without it only a
    /// successful model-list read can switch anything off.
    /// </param>
    public ModelAutoDiscoveryService(
        AppSettings settings,
        AppDatabase database,
        Action? onMappingsChanged = null,
        ModelListFetcher? fetch = null,
        Func<DateTime>? utcNow = null,
        Func<string, int>? heartbeatFailureCount = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(database);

        _settings = settings;
        _database = database;
        _onMappingsChanged = onMappingsChanged;
        _fetch = fetch ?? UpstreamModelMetadata.FetchModelsAsync;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _heartbeatFailureCount = heartbeatFailureCount;
    }

    /// <summary>
    /// Starts the background scan loop. Idempotent: a second call while it is running does nothing.
    /// The loop reads its interval and master switch from settings on every iteration, so changing
    /// them in either GUI takes effect without a restart.
    /// </summary>
    public void Start()
    {
        if (_disposed || IsRunning)
            return;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;

        _loop = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(
                        TimeSpan.FromSeconds(Math.Max(1, _settings.ModelAutoDiscoveryIntervalSeconds)), token)
                        .ConfigureAwait(false);

                    if (!_settings.EnableModelAutoDiscovery)
                        continue;

                    await RunOnceAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    // The loop must outlive any single failure: a bad upstream or a locked database
                    // would otherwise silently stop auto-discovery for the life of the process.
                    Log.Warning(ex, "Model auto-discovery scan failed");
                }
            }
        }, token);

        Log.Information(
            "Model auto-discovery started. IntervalSeconds={Interval} OfflineGraceMinutes={Grace}",
            _settings.ModelAutoDiscoveryIntervalSeconds,
            _settings.ModelAutoDiscoveryOfflineMinutes);
    }

    /// <summary>Stops the background scan loop and waits for an in-flight scan to finish.</summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? cts = _cts;
        Task? loop = _loop;
        _cts = null;
        _loop = null;

        if (cts is null)
            return;

        try
        {
            cts.Cancel();
            if (loop is not null)
                await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Error while stopping model auto-discovery");
        }
        finally
        {
            cts.Dispose();
        }

        Log.Information("Model auto-discovery stopped");
    }

    /// <summary>
    /// Runs one scan synchronously and returns what it did. Safe to call from a request handler
    /// ("Discover now") while the background loop is running: scans are serialised, and the second
    /// caller simply waits its turn.
    /// </summary>
    public async Task<ModelAutoDiscoveryResult> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ModelAutoDiscoveryResult result = await ScanCoreAsync(cancellationToken).ConfigureAwait(false);
            LastScanUtc = _utcNow();
            LastResult = result;
            return result;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<ModelAutoDiscoveryResult> ScanCoreAsync(CancellationToken cancellationToken)
    {
        List<DiscoverySource> sources;
        List<ModelMapping> snapshot;
        lock (AppSettings.ModelMappingsSyncRoot)
        {
            snapshot = _settings.ModelMappings;
            sources = BuildSources(snapshot);
        }

        if (sources.Count == 0)
            return ModelAutoDiscoveryResult.None;

        int failedSources = 0;
        int disabled = 0;
        int backUpstream = 0;
        int renamed = 0;
        bool changed = false;
        List<string> messages = [];
        int heartbeatFailureThreshold = ResolveHeartbeatFailureThreshold();

        foreach (DiscoverySource source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();

            UpstreamModelMetadata.FetchResult fetch = await _fetch(
                source.UpstreamUrl,
                _settings.ResolveApiKey(source.Anchor),
                _settings.ModelDiscoveryTimeoutSeconds,
                cancellationToken).ConfigureAwait(false);

            HashSet<string>? present;
            if (fetch.ErrorMessage is not null)
            {
                // A failed read proves nothing about which models exist. Report it, then let the
                // heartbeat counters decide: they keep running while the model list is unreadable.
                failedSources++;
                messages.Add($"{source.UpstreamUrl}: {fetch.ErrorMessage}");
                Log.Debug(
                    "Model auto-discovery could not read the model list from {Upstream}: {Error}",
                    source.UpstreamUrl, fetch.ErrorMessage);
                present = null;
            }
            else
            {
                present = new HashSet<string>(fetch.Models, StringComparer.OrdinalIgnoreCase);
            }

            lock (AppSettings.ModelMappingsSyncRoot)
            {
                if (!ReferenceEquals(_settings.ModelMappings, snapshot))
                {
                    // A GUI replaced the list between snapshot and now (the Windows grid commits by
                    // swapping the whole list). Skip the rest of this scan rather than writing a
                    // stale list back over the operator's edit; the next scan starts from the new one.
                    messages.Add("Scan skipped: the model list changed while it was running.");
                    Log.Debug("Model auto-discovery aborted: the mapping list was replaced mid-scan");
                    break;
                }

                ReconcileOutcome outcome = ReconcileSource(
                    source, present, messages, heartbeatFailureThreshold);
                disabled += outcome.Disabled;
                backUpstream += outcome.BackUpstream;
                renamed += outcome.Renamed;
                changed |= outcome.Changed;
            }
        }

        ModelAutoDiscoveryResult result = new(
            sources.Count, failedSources, disabled, backUpstream, renamed, messages);

        if (changed)
        {
            try
            {
                // SaveModelMappings raises ModelMappingsSaved, which re-syncs the Windows grid.
                _database.SaveModelMappings(snapshot);
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                // Sharing violation with another instance: the in-memory change stands and the next
                // scan retries the write.
                Log.Warning(ex, "Could not persist auto-discovered model mappings");
            }

            Log.Information(
                "Model auto-discovery: disabled {Disabled}, back upstream {BackUpstream}, renamed {Renamed}",
                disabled, backUpstream, renamed);

            try
            {
                _onMappingsChanged?.Invoke();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error while applying auto-discovered model mappings to the proxy");
            }

            ScanCompleted?.Invoke(result);
        }

        return result;
    }

    /// <summary>
    /// How many consecutive failed liveness probes mean "unavailable for the whole grace period". Two is
    /// the floor: one failure can be a restart mid-request or a transient timeout, and the model list
    /// read usually clears that up on the next scan anyway.
    /// </summary>
    private int ResolveHeartbeatFailureThreshold()
    {
        if (_heartbeatFailureCount is null)
            return int.MaxValue;

        double graceSeconds = TimeSpan.FromMinutes(
            Math.Max(1, _settings.ModelAutoDiscoveryOfflineMinutes)).TotalSeconds;
        return (int)Math.Max(2d, Math.Ceiling(graceSeconds / Math.Max(1, _settings.HeartbeatIntervalSeconds)));
    }

    /// <summary>
    /// Applies one source's evidence to its mappings: switches off models that are absent from the list
    /// or unreachable past the grace period, and notes models that came back without enabling them.
    /// <paramref name="present"/> is null when the model list could not be read. Caller holds
    /// <see cref="AppSettings.ModelMappingsSyncRoot"/>.
    /// </summary>
    private ReconcileOutcome ReconcileSource(
        DiscoverySource source,
        HashSet<string>? present,
        List<string> messages,
        int heartbeatFailureThreshold)
    {
        DateTime now = _utcNow();
        TimeSpan grace = TimeSpan.FromMinutes(Math.Max(1, _settings.ModelAutoDiscoveryOfflineMinutes));
        int disabled = 0;
        int backUpstream = 0;
        bool changed = false;

        foreach (ModelMapping mapping in source.Members)
        {
            // Liveness probes are keyed by proxy name, which is also the routing key.
            int probeFailures = _heartbeatFailureCount?.Invoke(mapping.ProxyName) ?? 0;
            bool? available = present switch
            {
                null => probeFailures >= heartbeatFailureThreshold ? false : null,
                _ => present.Contains(mapping.ModelName),
            };

            if (available == false)
            {
                if (mapping.AutoMissingSinceUtc is null)
                {
                    mapping.AutoMissingSinceUtc = now;
                    changed = true;
                }

                // Already off — either discovery got here first, or an operator switched it off. Either
                // way there is nothing to disable, and an operator's decision is never second-guessed.
                if (mapping.AutoDisabledUtc is not null || !mapping.IsEnabled)
                    continue;

                if (now - mapping.AutoMissingSinceUtc.Value < grace)
                    continue;

                mapping.IsEnabled = false;
                mapping.AutoDisabledUtc = now;
                mapping.AutoDisabledReason = present is null
                    ? $"Unreachable since {mapping.AutoMissingSinceUtc.Value:u} "
                        + $"({probeFailures} consecutive liveness probes failed)."
                    : $"Not present in the upstream model list since {mapping.AutoMissingSinceUtc.Value:u}.";
                disabled++;
                changed = true;
                messages.Add($"{mapping.ProxyName}: disabled, {mapping.AutoDisabledReason}");
                Log.Information("Model auto-discovery disabled {Model}: {Reason}",
                    mapping.ProxyName, mapping.AutoDisabledReason);
                continue;
            }

            // No evidence either way (unreadable list, probes still healthy): leave the mapping alone.
            if (available is null)
                continue;

            if (mapping.AutoMissingSinceUtc is not null)
            {
                mapping.AutoMissingSinceUtc = null;
                changed = true;
            }

            if (mapping.AutoDisabledUtc is null)
                continue;

            // The model is upstream again, but discovery does not switch it on: the port on file may be
            // the one it left, and the startup script that relaunched it is the only thing that knows
            // the new one. Rewrite the reason so the dashboard says why it is still off.
            mapping.AutoDisabledReason =
                $"Back upstream since {now:u}; it stays off until its startup script updates the mapping "
                + "or an operator enables it.";
            backUpstream++;
            changed = true;
            messages.Add($"{mapping.ProxyName}: back upstream, left disabled until it is re-registered.");
            Log.Information(
                "Model auto-discovery found {Model} upstream again; leaving it disabled", mapping.ProxyName);
        }

        return new ReconcileOutcome(disabled, backUpstream, Renamed: 0, changed);
    }

    /// <summary>
    /// Groups auto-managed mappings by upstream endpoint. The first auto-managed mapping of each group
    /// (by proxy name, for a stable choice) supplies the credential and upstream type used to poll it.
    /// </summary>
    private static List<DiscoverySource> BuildSources(List<ModelMapping> mappings)
    {
        List<DiscoverySource> sources = [];
        foreach (IGrouping<string, ModelMapping> group in mappings
            .Where(m => m.AutoManaged && !string.IsNullOrWhiteSpace(m.UpstreamUrl))
            .GroupBy(
                m => $"{m.UpstreamUrl.Trim()}\u001f{m.CredentialName}\u001f{(int)m.UpstreamType}",
                StringComparer.OrdinalIgnoreCase))
        {
            List<ModelMapping> members = [.. group.OrderBy(m => m.ProxyName, StringComparer.OrdinalIgnoreCase)];
            sources.Add(new DiscoverySource(members[0].UpstreamUrl.Trim(), members[0], members));
        }

        return sources;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            _cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped.
        }

        _cts?.Dispose();
        _cts = null;
        _loop = null;
        _scanGate.Dispose();
    }

    private readonly record struct ReconcileOutcome(
        int Disabled, int BackUpstream, int Renamed, bool Changed);

    /// <summary>
    /// One upstream endpoint to poll and the auto-managed mappings that point at it (in stable proxy-name
    /// order). <see cref="Anchor"/> is only the mapping whose credential and upstream type the poll uses.
    /// </summary>
    private sealed record DiscoverySource(
        string UpstreamUrl,
        ModelMapping Anchor,
        IReadOnlyList<ModelMapping> Members);
}