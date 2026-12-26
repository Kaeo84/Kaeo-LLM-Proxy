using System.Collections.Concurrent;

namespace Kaeo.LlmProxy.Module.WebBrowsing.Core;

/// <summary>
/// Keeps one <see cref="BrowserSession"/> per MCP session id and closes the ones that go quiet.
/// </summary>
/// <remarks>
/// The module has no shutdown hook — <c>IKaeoModule</c> is initialised once and
/// left alone — so the sessions cannot be closed by the host. A browser left running because a
/// model stopped answering would outlive the conversation that started it, so the manager owns a
/// low-frequency sweep instead. It starts on first use rather than at module construction, so a
/// proxy that never serves a browse call never starts a timer.
/// </remarks>
internal sealed class BrowserSessionManager : IAsyncDisposable
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, BrowserSession> _sessions = new(StringComparer.Ordinal);
    private readonly Func<WebBrowsingSettings> _currentSettings;
    private readonly BrowserPool _pool = new();
    private System.Threading.Timer? _sweeper;
    private int _sweeping;

    public BrowserSessionManager(Func<WebBrowsingSettings> currentSettings)
    {
        _currentSettings = currentSettings ?? throw new ArgumentNullException(nameof(currentSettings));
    }

    /// <summary>Number of live sessions. Exposed for the settings page and tests.</summary>
    public int SessionCount => _sessions.Count;

    /// <summary>
    /// Gets the session for <paramref name="sessionId"/>, creating it on first use.
    /// </summary>
    public BrowserSession GetOrCreate(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        BrowserSession session = _sessions.GetOrAdd(
            sessionId,
            id => new BrowserSession(_pool, _currentSettings));

        _sweeper ??= new System.Threading.Timer(_ => Sweep(), null, SweepInterval, SweepInterval);
        return session;
    }

    /// <summary>Closes and forgets one session. Returns false when it was not open.</summary>
    public async Task<bool> CloseAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        if (!_sessions.TryRemove(sessionId, out BrowserSession? session)) return false;

        await session.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Closes sessions idle for longer than the configured timeout. Re-entrant-safe: the timer can
    /// fire while a previous sweep is still waiting on a browser to close.
    /// </summary>
    private void Sweep()
    {
        if (Interlocked.Exchange(ref _sweeping, 1) == 1) return;
        try
        {
            _ = SweepAsync();
        }
        finally
        {
            Interlocked.Exchange(ref _sweeping, 0);
        }
    }

    private async Task SweepAsync()
    {
        try
        {
            WebBrowsingSettings settings = _currentSettings();
            DateTime cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(settings.IdleTimeoutMinutes);

            foreach ((string id, BrowserSession session) in _sessions)
            {
                if (session.LastUsedUtc > cutoff) continue;
                if (!_sessions.TryRemove(id, out BrowserSession? removed)) continue;

                await removed.DisposeAsync().ConfigureAwait(false);
            }

            await _pool.SweepIdleAsync(TimeSpan.FromMinutes(settings.IdleTimeoutMinutes)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A sweep that throws would otherwise kill the timer for the rest of the process's life.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _sweeper?.Dispose();
        _sweeper = null;

        foreach (string id in _sessions.Keys)
        {
            if (_sessions.TryRemove(id, out BrowserSession? session))
                await session.DisposeAsync().ConfigureAwait(false);
        }

        await _pool.DisposeAsync().ConfigureAwait(false);
    }
}
