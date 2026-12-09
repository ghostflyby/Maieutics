using System.Threading.Channels;
using Maieutics.Agent;

namespace Maieutics.Frontend;

/// <summary>Maps Agent history notifications onto the session socket's frame stream. The
/// observer runs synchronously on the committing thread, so it only writes to an owned
/// bounded channel; the socket's pump performs the awaited send. History notifications are
/// live UI signals, not replayable run events: a slow socket drops the oldest notice while
/// the session description remains the authoritative current usage.</summary>
internal sealed class FrontendHistoryObserver(
    ChannelWriter<FrontendEventFrame> writer,
    AgentSessionId sessionId,
    Func<FrontendContextUsage?> context) : IAgentHistoryObserver
{
    public void OnHistoryEvent(AgentHistoryEvent historyEvent)
    {
        if (historyEvent.SessionId != sessionId) return;
        var (type, history) = historyEvent switch
        {
            AgentHistoryCompacted compacted => ("history.compacted", new FrontendHistoryEvent(
                compacted.Version,
                compacted.SummarizedTurns,
                compacted.RetainedTurns,
                compacted.Trigger,
                context())),
            AgentHistoryTrimmed trimmed => ("history.trimmed", new FrontendHistoryEvent(
                trimmed.Version,
                trimmed.RemovedTurns,
                trimmed.RetainedTurns,
                trimmed.Reason,
                context())),
            _ => (null, null)
        };
        if (type is null || history is null) return;

        writer.TryWrite(new FrontendEventFrame(type, History: history));
    }
}
