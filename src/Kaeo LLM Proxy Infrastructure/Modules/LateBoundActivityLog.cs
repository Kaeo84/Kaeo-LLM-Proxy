using Kaeo.LlmProxy.Core.Modules;
using Serilog;

namespace Kaeo.LlmProxy.Infrastructure.Modules;

/// <summary>
/// Forwarding <see cref="IMcpActivityLog"/> handed to modules at initialization, before the
/// host's MCP log store exists. The real target is bound later by the host.
/// </summary>
/// <remarks>
/// Entries written before binding are <em>buffered</em> and replayed once a target arrives,
/// rather than dropped. Module load failures are recorded during
/// <see cref="ModuleHost.LoadRegisteredModules"/>, which necessarily runs before
/// <see cref="ModuleHost.BindActivityLog"/>: the proxy host, and with it the MCP log store, is
/// constructed after the WinForms application starts. Dropping them there would mean the one
/// failure class the operator most needs to see — a module that broke startup — never appears in
/// the MCP logs. The buffer is bounded so a host that never binds cannot grow without limit.
/// </remarks>
internal sealed class LateBoundActivityLog : IMcpActivityLog
{
    /// <summary>
    /// Cap on pre-bind entries. Generous for startup diagnostics (a handful per registered
    /// module at most) while keeping a host that never binds from accumulating indefinitely.
    /// </summary>
    private const int MaxPendingEntries = 256;

    private readonly object _sync = new();
    private readonly Queue<McpActivityEntry> _pending = new();
    private volatile IMcpActivityLog? _target;

    /// <summary>
    /// Binds the real sink once the host's MCP log store exists and replays anything written
    /// before binding, oldest first.
    /// </summary>
    public void SetTarget(IMcpActivityLog target)
    {
        ArgumentNullException.ThrowIfNull(target);

        McpActivityEntry[] replay;
        lock (_sync)
        {
            _target = target;
            replay = [.. _pending];
            _pending.Clear();
        }

        // Replayed outside the lock: the sink is an arbitrary implementation and should not run
        // its code while module threads contend on this lock.
        foreach (McpActivityEntry entry in replay)
        {
            try
            {
                target.Write(entry);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Replayed MCP activity entry could not be written: {Source} {Operation}",
                    entry.Source, entry.Operation);
            }
        }
    }

    public void Write(McpActivityEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        IMcpActivityLog? target = _target;
        if (target is not null)
        {
            target.Write(entry);
            return;
        }

        lock (_sync)
        {
            // Re-check under the lock: SetTarget may have bound between the fast path and here.
            if (_target is not null)
            {
                _target.Write(entry);
                return;
            }

            if (_pending.Count < MaxPendingEntries)
            {
                _pending.Enqueue(entry);
                return;
            }

            // Buffer overflow is the only remaining drop; keep it visible if wiring ever changes.
            Log.Debug("LateBoundActivityLog buffer is full; dropped an MCP activity entry before binding: {Source} {Operation}",
                entry.Source, entry.Operation);
        }
    }
}
