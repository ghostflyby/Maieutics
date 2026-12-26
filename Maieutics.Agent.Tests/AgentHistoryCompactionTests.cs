using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent.Tests;

/// <summary>Covers the typed history lifecycle: explicit and automatic compaction, durable
/// summary turns, and retention notifications.</summary>
public sealed class AgentHistoryCompactionTests
{
    [Fact(Timeout = 30_000)]
    public async Task ExplicitCompactionReplacesOlderTurnsWithOneDurableSummaryTurn()
    {
        var token = TestContext.Current.CancellationToken;
        var client = new CompactionChatClient("earlier work was summarized");
        var store = new InMemoryTranscriptStore();
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(client,
                new AgentSessionOptions { CompactionRetainTurns = 1 })),
            transcriptStore: store);
        var observer = new RecordingObserver();
        using var subscription = session.SubscribeHistory(observer);

        await CompleteTurnAsync(session, "one", token);
        await CompleteTurnAsync(session, "two", token);
        await CompleteTurnAsync(session, "three", token);
        Assert.Equal(3, session.GetTranscriptSnapshot().Turns.Length);

        var result = await session.CompactHistoryAsync("test", token);

        Assert.Equal(2, result.SummarizedTurns);
        Assert.Equal(2, result.RetainedTurns);
        Assert.Equal(1, client.SummaryCalls);
        var snapshot = session.GetTranscriptSnapshot();
        Assert.Equal(4, snapshot.Version);
        Assert.Equal(2, snapshot.Turns.Length);
        Assert.True(snapshot.Turns[0].IsSummary);
        Assert.Contains("earlier work was summarized", snapshot.Turns[0].Messages[0].Text);
        Assert.Equal("three", snapshot.Turns[1].Messages[0].Text);
        var compacted = Assert.Single(observer.Events.OfType<AgentHistoryCompacted>());
        Assert.Equal(2, compacted.SummarizedTurns);
        Assert.Equal("test", compacted.Trigger);

        // The raw turns stay stored for audit/export; the summary is an additional durable turn.
        var stored = Assert.IsType<AgentTranscript>(store.LoadTranscript(session.Id));
        Assert.Equal(4, stored.Turns.Length);
        Assert.Single(stored.Turns.Where(static turn => turn.IsSummary));
        var coverage = Assert.IsType<AgentSummaryCoverage>(snapshot.Turns[0].SummaryCoverage);
        Assert.Equal(stored.Turns.Take(2).Select(static turn => turn.RunId.Value), coverage.ReplacedRunIds);
        Assert.Equal([stored.Turns[2].RunId.Value], coverage.RetainedRunIds);

        var resumed = AgentSession.Resume(
            new FixedProfileProvider(new AgentRunProfile(client,
                new AgentSessionOptions { CompactionRetainTurns = 2 })),
            store,
            session.Id);
        var resumedSnapshot = resumed.GetTranscriptSnapshot();
        Assert.Equal(stored.Version, resumedSnapshot.Version);
        Assert.Equal(snapshot.Turns.Select(static turn => turn.RunId),
            resumedSnapshot.Turns.Select(static turn => turn.RunId));
        await CompleteTurnAsync(resumed, "four", token);
        var requestTexts = client.LastStreamingRequest.Select(static message => message.Text).ToArray();
        Assert.Contains(requestTexts, text => text.Contains("earlier work was summarized", StringComparison.Ordinal));
        Assert.DoesNotContain("one", requestTexts);
        Assert.DoesNotContain("two", requestTexts);
        Assert.Contains("three", requestTexts);

        await resumed.CompactHistoryAsync("test", token);
        var fork = AgentSession.Fork(new FixedProfileProvider(client), store, session.Id,
            AgentSessionId.Create(), forkPointSeq: 6);
        var forked = fork.GetTranscriptSnapshot();
        Assert.Equal(6, forked.Version);
        var nextCoverage = Assert.IsType<AgentSummaryCoverage>(forked.Turns[0].SummaryCoverage);
        Assert.Equal([snapshot.Turns[0].RunId.Value], nextCoverage.ReplacedRunIds);
        Assert.Equal(forked.Turns.Skip(1).Select(static turn => turn.RunId.Value), nextCoverage.RetainedRunIds);
        var historicalFork = AgentSession.Fork(new FixedProfileProvider(client), store, session.Id,
            AgentSessionId.Create(), forkPointSeq: 3);
        Assert.Equal(stored.Turns.Take(3).Select(static turn => turn.RunId),
            historicalFork.GetTranscriptSnapshot().Turns.Select(static turn => turn.RunId));
        Assert.Equal(resumed.GetTranscriptSnapshot().Turns.Select(static turn => turn.RunId),
            forked.Turns.Select(static turn => turn.RunId));
        Assert.Equal("three", forked.Turns[1].Messages[0].Text);
        Assert.Equal("four", forked.Turns[2].Messages[0].Text);
    }

    [Fact(Timeout = 30_000)]
    public async Task LifecycleReportsCompactionBeforeAndAfterWithNullableRunId()
    {
        var token = TestContext.Current.CancellationToken;
        var events = new List<AgentLifecycleEvent>();
        var client = new CompactionChatClient("summary");
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(client, new AgentSessionOptions
            {
                CompactionRetainTurns = 1,
                Lifecycle = (item, _) =>
                {
                    lock (events) events.Add(item);
                    return Task.FromResult(true);
                }
            })));
        await CompleteTurnAsync(session, "one", token);
        await CompleteTurnAsync(session, "two", token);
        await session.CompactHistoryAsync("manual", token);

        var before = Assert.Single(events, static item => item.Event == "compaction.before");
        Assert.Null(before.RunId);
        Assert.Equal("manual", before.Trigger);
        Assert.Equal(2, before.TurnCount);
        Assert.Equal(1, before.CutoffTurns);
        Assert.Equal(1, before.RetainedTurns);
        var after = Assert.Single(events, static item => item.Event == "compaction.after");
        Assert.Null(after.RunId);
        Assert.Equal("manual", after.Trigger);
        Assert.Equal(1, after.SummarizedTurns);
        Assert.Equal(2, after.RetainedTurns);
        Assert.Equal("summary".Length, after.SummaryCharacters);
    }

    [Fact(Timeout = 30_000)]
    public async Task AutomaticCompactionCarriesTheCurrentRunId()
    {
        var token = TestContext.Current.CancellationToken;
        var events = new List<AgentLifecycleEvent>();
        var client = new CompactionChatClient("auto summary");
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions
                {
                    AutoCompactionThreshold = 0.5,
                    CompactionRetainTurns = 1,
                    Lifecycle = (item, _) =>
                    {
                        lock (events) events.Add(item);
                        return Task.FromResult(true);
                    }
                },
                contextWindow: 10)));
        await CompleteTurnAsync(session, "first question", token);
        await CompleteTurnAsync(session, "second question", token);
        await using var third = await session.StartTurnAsync(AgentTurn.FromText("third question"), token);
        await foreach (var _ in third.Events.WithCancellation(token))
        {
        }
        await third.Completion.WaitAsync(token);

        var before = Assert.Single(events, static item => item.Event == "compaction.before");
        Assert.Equal(third.Id.Value, before.RunId);
        var after = Assert.Single(events, static item => item.Event == "compaction.after");
        Assert.Equal(third.Id.Value, after.RunId);
        Assert.Equal("auto", after.Trigger);
    }

    [Fact(Timeout = 30_000)]
    public async Task AutomaticThresholdCompactionRunsBeforeTheFirstProviderRequest()
    {
        var token = TestContext.Current.CancellationToken;
        var client = new CompactionChatClient("auto summary");
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions
                {
                    AutoCompactionThreshold = 0.5,
                    CompactionRetainTurns = 1
                },
                contextWindow: 10)));
        var observer = new RecordingObserver();
        using var subscription = session.SubscribeHistory(observer);

        await CompleteTurnAsync(session, "first question", token);
        await CompleteTurnAsync(session, "second question", token);

        await CompleteTurnAsync(session, "third question", token);

        Assert.Equal(1, client.SummaryCalls);
        var compacted = Assert.Single(observer.Events.OfType<AgentHistoryCompacted>());
        Assert.Equal("auto", compacted.Trigger);
        var requestTexts = client.LastStreamingRequest.Select(static message => message.Text).ToArray();
        Assert.Contains(requestTexts, text => text.Contains("auto summary", StringComparison.Ordinal));
    }

    [Fact(Timeout = 30_000)]
    public async Task CustomCompositionReceivesRequestMetadataAndSuppliesInstructions()
    {
        var token = TestContext.Current.CancellationToken;
        var client = new CompactionChatClient("summary");
        var requests = new List<AgentCompactionComposeRequest>();
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(client, new AgentSessionOptions
            {
                CompactionRetainTurns = 1,
                CompactionInputCharacters = 4_096,
                ComposeCompactionInstructions = (request, _) =>
                {
                    requests.Add(request);
                    return Task.FromResult("CUSTOM COMPACTION INSTRUCTIONS");
                }
            })));
        await CompleteTurnAsync(session, "one", token);
        await CompleteTurnAsync(session, "two", token);

        await session.CompactHistoryAsync("manual", token);

        var request = Assert.Single(requests);
        Assert.Equal(session.Id, request.SessionId);
        Assert.Equal("manual", request.Trigger);
        Assert.Equal(2, request.TurnCount);
        Assert.Equal(1, request.CutoffTurns);
        Assert.Equal(1, request.RetainedTurns);
        Assert.Equal(4_096, request.CompactionInputCharacters);
        Assert.Equal("CUSTOM COMPACTION INSTRUCTIONS", client.LastCompactionOptions?.Instructions);
    }

    [Fact(Timeout = 30_000)]
    public async Task EmptyOversizedOrFailingCompositionFallsBackToDefault()
    {
        var token = TestContext.Current.CancellationToken;
        var cases = new Func<AgentCompactionComposeRequest, CancellationToken, Task<string>>[]
        {
            static (_, _) => Task.FromResult(string.Empty),
            static (_, _) => Task.FromResult(new string('x', 16_385)),
            static (_, _) => Task.FromException<string>(new InvalidOperationException("host failed"))
        };
        foreach (var compose in cases)
        {
            var client = new CompactionChatClient("summary");
            var session = new AgentSession(
                new FixedProfileProvider(new AgentRunProfile(client, new AgentSessionOptions
                {
                    CompactionRetainTurns = 1,
                    ComposeCompactionInstructions = compose
                })));
            await CompleteTurnAsync(session, "one", token);
            await CompleteTurnAsync(session, "two", token);

            await session.CompactHistoryAsync("manual", token);

            Assert.Contains(
                "You compress an ongoing coding-assistant conversation",
                client.LastCompactionOptions?.Instructions);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task EvictionEmitsTypedTrimNotification()
    {
        var token = TestContext.Current.CancellationToken;
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(
                new CompactionChatClient("unused"),
                new AgentSessionOptions { MaxRetainedTurns = 1 })),
            transcriptStore: new InMemoryTranscriptStore());
        var observer = new RecordingObserver();
        using var subscription = session.SubscribeHistory(observer);

        await CompleteTurnAsync(session, "one", token);
        await CompleteTurnAsync(session, "two", token);

        var trimmed = Assert.Single(observer.Events.OfType<AgentHistoryTrimmed>());
        Assert.Equal(1, trimmed.RemovedTurns);
        Assert.Equal(1, trimmed.RetainedTurns);
        Assert.Equal("evicted", trimmed.Reason);
        Assert.Single(session.GetTranscriptSnapshot().Turns);
    }

    [Fact]
    public void ResumeStartsAtTheLastStoredSummaryTurn()
    {
        var sessionId = AgentSessionId.Create();
        var store = new InMemoryTranscriptStore();
        store.AppendTurn(sessionId, new AgentTranscriptTurn(
            AgentRunId.Create(),
            [new ChatMessage(ChatRole.User, "replaced question"), new ChatMessage(ChatRole.Assistant, "replaced answer")]), []);
        store.AppendTurn(sessionId, new AgentTranscriptTurn(
            AgentRunId.Create(),
            [new ChatMessage(ChatRole.User, "[Conversation summary]\nkept"), new ChatMessage(ChatRole.Assistant, "ack")],
            summary: true), []);
        store.AppendTurn(sessionId, new AgentTranscriptTurn(
            AgentRunId.Create(),
            [new ChatMessage(ChatRole.User, "retained question"), new ChatMessage(ChatRole.Assistant, "answer")]), []);

        var resumed = AgentSession.Resume(new FixedProfileProvider(new CompactionChatClient("unused")), store, sessionId, objectStore: null);

        var snapshot = resumed.GetTranscriptSnapshot();
        Assert.Equal(2, snapshot.Turns.Length);
        Assert.True(snapshot.Turns[0].IsSummary);
        Assert.StartsWith("[Conversation summary]", snapshot.Turns[0].Messages[0].Text);
        Assert.Equal("retained question", snapshot.Turns[1].Messages[0].Text);
    }

    [Fact]
    public void ContextUsageEstimatesTokensAndRatioFromRetainedHistory()
    {
        var sessionId = AgentSessionId.Create();
        var store = new InMemoryTranscriptStore();
        store.AppendTurn(sessionId, new AgentTranscriptTurn(
            AgentRunId.Create(),
            [new ChatMessage(ChatRole.User, "12345678"), new ChatMessage(ChatRole.Assistant, "12345678")]), []);
        var session = AgentSession.Resume(new FixedProfileProvider(new CompactionChatClient("unused")), store, sessionId);

        var usage = session.GetContextUsage(100_000);

        Assert.Equal(1, usage.RetainedTurns);
        Assert.True(usage.UsedTokens > 0);
        Assert.NotNull(usage.Ratio);
        Assert.True(usage.Ratio < 0.01);
        Assert.Null(session.GetContextUsage(null).Ratio);
    }

    private static async Task CompleteTurnAsync(AgentSession session, string text, CancellationToken token)
    {
        await using var run = await session.StartTurnAsync(AgentTurn.FromText(text), token);
        await foreach (var _ in run.Events.WithCancellation(token))
        {
        }

        await run.Completion.WaitAsync(token);
    }

    /// <summary>Streams one assistant answer per turn and answers non-streaming maintenance
    /// requests with a fixed summary, which is how compaction talks to the provider.</summary>
    private sealed class CompactionChatClient(string summary) : IChatClient
    {
        private readonly Lock _gate = new();
        private IReadOnlyList<ChatMessage> _lastStreamingRequest = [];
        private ChatOptions? _lastCompactionOptions;

        internal int SummaryCalls { get; private set; }

        internal IReadOnlyList<ChatMessage> LastStreamingRequest
        {
            get { lock (_gate) return _lastStreamingRequest; }
        }

        internal ChatOptions? LastCompactionOptions
        {
            get { lock (_gate) return _lastCompactionOptions; }
        }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                SummaryCalls++;
                _lastCompactionOptions = options;
            }
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, summary)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            lock (_gate) _lastStreamingRequest = messages.Select(static message => message.Clone()).ToArray();
            return StreamAsync(cancellationToken);
        }

        private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "answer");
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class RecordingObserver : IAgentHistoryObserver
    {
        private readonly Lock _gate = new();
        private readonly List<AgentHistoryEvent> _events = [];

        internal IReadOnlyList<AgentHistoryEvent> Events
        {
            get { lock (_gate) return _events.ToArray(); }
        }

        public void OnHistoryEvent(AgentHistoryEvent historyEvent)
        {
            lock (_gate) _events.Add(historyEvent);
        }
    }

    private sealed class InMemoryTranscriptStore : IAgentTranscriptStore
    {
        private readonly Lock _gate = new();
        private readonly List<AgentTranscriptTurn> _turns = [];

        public void AppendTurn(AgentSessionId sessionId, AgentTranscriptTurn turn, IReadOnlyList<string> objectReferences)
        {
            lock (_gate) _turns.Add(turn);
        }

        public AgentTranscript LoadTranscript(AgentSessionId sessionId)
        {
            lock (_gate)
                return new AgentTranscript(sessionId, _turns.Count, _turns.ToImmutableArray());
        }

        public IReadOnlyList<AgentSessionDescriptor> ListSessions() => [];
    }
}
