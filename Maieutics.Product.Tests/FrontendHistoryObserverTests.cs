using System.Threading.Channels;
using Maieutics.Agent;
using Maieutics.Frontend;

namespace Maieutics.Product.Tests;

/// <summary>The session socket's history tap maps Agent notifications onto typed frames with
/// refreshed context usage and never throws into the committing thread.</summary>
public sealed class FrontendHistoryObserverTests
{
    [Fact]
    public void CompactedAndTrimmedNotificationsMapToTypedFrames()
    {
        var channel = Channel.CreateUnbounded<FrontendEventFrame>();
        var usage = new FrontendContextUsage(120, 1_000, 0.12, 3);
        var sessionId = AgentSessionId.Create();
        var observer = new FrontendHistoryObserver(channel.Writer, sessionId, () => usage);

        observer.OnHistoryEvent(new AgentHistoryCompacted(sessionId, 4, 5, 2, "command"));
        observer.OnHistoryEvent(new AgentHistoryTrimmed(sessionId, 5, 1, 2, "evicted"));

        Assert.True(channel.Reader.TryRead(out var compacted));
        Assert.Equal("history.compacted", compacted.Type);
        Assert.Equal(4, compacted.History?.Version);
        Assert.Equal(5, compacted.History?.RemovedTurns);
        Assert.Equal("command", compacted.History?.Trigger);
        Assert.Equal(usage, compacted.History?.Context);

        Assert.True(channel.Reader.TryRead(out var trimmed));
        Assert.Equal("history.trimmed", trimmed.Type);
        Assert.Equal(1, trimmed.History?.RemovedTurns);
        Assert.Equal("evicted", trimmed.History?.Trigger);
    }
}
