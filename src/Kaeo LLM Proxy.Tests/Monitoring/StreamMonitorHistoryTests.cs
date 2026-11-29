using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Guards the live-stream registry lifecycle: a disposed session must leave the live list and
/// land in history carrying the terminal <see cref="StreamState.Completed"/> state — never the
/// state it happened to have at the moment of removal. The bug this covers froze finished
/// streams as "Streaming" in the dashboard for the whole 15-minute history window, because a
/// stream that ends within the quiet-window of its last frame computes as Streaming at removal.
/// </summary>
public sealed class StreamMonitorHistoryTests
{
    private static RequestLog NewLog(string requestId) => new()
    {
        RequestId = requestId,
        Method = "POST",
        OllamaPath = "/api/chat",
        Model = "test-model",
    };

    [Fact]
    public void StreamActiveUntilDisposalEntersHistoryAsCompleted()
    {
        StreamMonitor monitor = new();

        using (StreamMonitorSession session = monitor.Begin(NewLog("req-1"), StreamKind.Ollama))
        {
            // Frames right up to disposal: the live state at removal is "Streaming",
            // exactly the value that used to freeze in history.
            session.OnUpstreamLine("{\"done\":false}");
            session.OnForwarded("{\"done\":false}");

            StreamSnapshot live = Assert.Single(monitor.Snapshot());
            Assert.Equal(StreamState.Streaming, live.State);
            Assert.Equal(DateTime.MinValue, live.EndedUtc);
        }

        Assert.Empty(monitor.Snapshot());

        StreamSnapshot history = Assert.Single(monitor.RecentHistory());
        Assert.Equal("req-1", history.RequestId);
        Assert.Equal(StreamState.Completed, history.State);
        Assert.True(history.EndedUtc > DateTime.MinValue);
        Assert.True(history.EndedUtc >= history.StartedUtc);

        // The captured tails survive into history for the detail dialog.
        Assert.Contains("done", history.RawUpstreamText, StringComparison.Ordinal);
        Assert.Contains("done", history.ForwardedText, StringComparison.Ordinal);
    }

    [Fact]
    public void StreamThatNeverReceivedFramesEntersHistoryAsCompleted()
    {
        StreamMonitor monitor = new();

        // Disposed while still "Connecting" (no upstream bytes ever arrived).
        using (monitor.Begin(NewLog("req-2"), StreamKind.Sse))
        {
        }

        Assert.Empty(monitor.Snapshot());
        StreamSnapshot history = Assert.Single(monitor.RecentHistory());
        Assert.Equal(StreamState.Completed, history.State);
    }

    [Fact]
    public void ClearHistoryDropsCompletedStreamsAndLeavesLiveOnesAlone()
    {
        StreamMonitor monitor = new();

        using StreamMonitorSession live = monitor.Begin(NewLog("req-live"), StreamKind.Sse);
        using (monitor.Begin(NewLog("req-done"), StreamKind.Ollama))
        {
        }

        Assert.Single(monitor.RecentHistory());

        Assert.Equal(1, monitor.ClearHistory());
        Assert.Empty(monitor.RecentHistory());

        // The in-flight stream is not history: clearing must not touch it.
        Assert.Equal("req-live", Assert.Single(monitor.Snapshot()).RequestId);

        // A second clear with nothing buffered is a no-op, not an error.
        Assert.Equal(0, monitor.ClearHistory());

        // A stream that completes afterwards re-enters the emptied history as usual.
        live.Dispose();
        Assert.Equal("req-live", Assert.Single(monitor.RecentHistory()).RequestId);
    }
}
