using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Modules;

/// <summary>
/// The MCP activity log a module writes to is created after the proxy host, and the host loads its
/// registered modules before that happens. Anything written in that window used to be discarded —
/// which meant a module that failed at startup, the one thing the operator needs to see, never
/// reached the MCP logs. These tests pin the buffering behaviour that fixed it.
/// </summary>
public class LateBoundActivityLogTests
{
    [Fact]
    public void WritesBeforeBinding_AreReplayedOnceTheTargetArrives()
    {
        var log = new LateBoundActivityLog();
        var sink = new RecordingActivityLog();

        log.Write(new McpActivityEntry("Module", "load") { Target = "first", IsError = true });
        log.Write(new McpActivityEntry("Module", "prune") { Target = "second" });

        Assert.Empty(sink.Entries);

        log.SetTarget(sink);

        Assert.Equal(["first", "second"], sink.Entries.Select(e => e.Target));
        Assert.True(sink.Entries[0].IsError);
    }

    /// <summary>
    /// Replay order is oldest first so the log reads the way the startup actually happened.
    /// </summary>
    [Fact]
    public void Replay_KeepsChronologicalOrder()
    {
        var log = new LateBoundActivityLog();
        for (int i = 0; i < 25; i++)
            log.Write(new McpActivityEntry("Module", "load") { Target = i.ToString() });

        var sink = new RecordingActivityLog();
        log.SetTarget(sink);

        Assert.Equal(Enumerable.Range(0, 25).Select(i => i.ToString()), sink.Entries.Select(e => e.Target));
    }

    [Fact]
    public void WritesAfterBinding_GoStraightThrough()
    {
        var log = new LateBoundActivityLog();
        var sink = new RecordingActivityLog();
        log.SetTarget(sink);

        log.Write(new McpActivityEntry("Module", "load") { Target = "live" });

        Assert.Single(sink.Entries);
        Assert.Equal("live", sink.Entries[0].Target);
    }

    /// <summary>
    /// Rebinding (the host is rebuilt when the MCP settings are applied) must not replay the
    /// backlog a second time — duplicated startup failures in the log would be read as fresh ones.
    /// </summary>
    [Fact]
    public void SecondBinding_DoesNotReplayTheBacklog()
    {
        var log = new LateBoundActivityLog();
        var first = new RecordingActivityLog();
        log.Write(new McpActivityEntry("Module", "load") { Target = "startup" });
        log.SetTarget(first);

        var second = new RecordingActivityLog();
        log.SetTarget(second);
        log.Write(new McpActivityEntry("Module", "load") { Target = "after-rebind" });

        Assert.Single(first.Entries);
        Assert.Equal("after-rebind", Assert.Single(second.Entries).Target);
    }

    /// <summary>
    /// A sink that throws on one replayed entry must not lose the entries after it, and must not
    /// throw back into host startup.
    /// </summary>
    [Fact]
    public void FailingSink_DoesNotAbortTheReplayOrEscape()
    {
        var log = new LateBoundActivityLog();
        log.Write(new McpActivityEntry("Module", "load") { Target = "doomed" });
        log.Write(new McpActivityEntry("Module", "load") { Target = "survivor" });

        var sink = new FlakyActivityLog();
        log.SetTarget(sink);

        Assert.Equal("survivor", Assert.Single(sink.Accepted).Target);
    }

    /// <summary>
    /// The buffer is bounded so a host that never binds cannot accumulate entries forever. Startup
    /// diagnostics are a handful per module, so the cap must comfortably exceed a real startup.
    /// </summary>
    [Fact]
    public void Buffer_IsBoundedButCoversARealStartup()
    {
        var log = new LateBoundActivityLog();
        for (int i = 0; i < 400; i++)
            log.Write(new McpActivityEntry("Module", "load") { Target = i.ToString() });

        var sink = new RecordingActivityLog();
        log.SetTarget(sink);

        // At least the documented 256-entry allowance, and strictly fewer than the 400 written.
        Assert.InRange(sink.Entries.Count, 256, 399);
        Assert.Equal("0", sink.Entries[0].Target);
    }

    [Fact]
    public void SetTarget_RejectsNothingToWriteTo()
    {
        Assert.Throws<ArgumentNullException>(() => new LateBoundActivityLog().SetTarget(null!));
    }

    private sealed class RecordingActivityLog : IMcpActivityLog
    {
        public List<McpActivityEntry> Entries { get; } = [];

        public void Write(McpActivityEntry entry) => Entries.Add(entry);
    }

    /// <summary>
    /// Throws on its first write (the way a sink whose database is not ready might) and accepts
    /// everything after that, proving the replay loop keeps going.
    /// </summary>
    private sealed class FlakyActivityLog : IMcpActivityLog
    {
        private int _writes;

        public List<McpActivityEntry> Accepted { get; } = [];

        public void Write(McpActivityEntry entry)
        {
            if (++_writes == 1)
                throw new InvalidOperationException("the sink is not ready");
            Accepted.Add(entry);
        }
    }
}
