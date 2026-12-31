using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Maieutics.Agent;
using Maieutics.Frontend;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

public sealed class FrontendRunStreamTests
{
    [Fact(Timeout = 30_000)]
    public async Task MetadataWaitersShareOnlyTheSameSessionAndRevision()
    {
        var changes = new FrontendMetadataUpdates();
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = TestContext.Current.CancellationToken;
        Task<FrontendEventFrame> Wait(string id, long revision, CancellationToken cancellation) =>
            changes.WaitAsync(id, false, revision, (_, _, ct) => signal.Task.WaitAsync(ct),
                static _ => new FrontendEventFrame("session.updated"), cancellation);

        var first = Wait("one", 2, token);
        var second = Wait("one", 2, token);
        var other = Wait("two", 2, token);
        var next = Wait("one", 3, token);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var abandoned = Wait("one", 2, cancelled.Token);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        signal.SetResult();
        var snapshot = await first;
        Assert.Same(snapshot, await second);
        Assert.NotSame(snapshot, await other);
        Assert.NotSame(snapshot, await next);
        Assert.NotSame(snapshot, await Wait("one", 2, token));
    }

    [Fact(Timeout = 30_000)]
    public async Task AnnouncementsWakeEveryWaitingConnection()
    {
        var streams = new FrontendRunStreams();
        var id = AgentSessionId.Create();
        var token = TestContext.Current.CancellationToken;
        var first = streams.WaitForRunAsync(id, null, token);
        var second = streams.WaitForRunAsync(id, null, token);
        var stream = FrontendRunStream.Create(id, new NeverCompletingRun(), null, NullLogger<FrontendRunStream>.Instance);
        streams.Announce(id, stream);
        Assert.Same(stream, await first);
        Assert.Same(stream, await second);
    }

    [Fact]
    public void LateProjectionReceivesReplayAndLiveFramesExactlyOnce()
    {
        var id = AgentSessionId.Create();
        var stream = FrontendRunStream.Create(id, new NeverCompletingRun(), null, NullLogger<FrontendRunStream>.Instance);
        var view = new FrontendConversationView(id.ToString());
        stream.DeferView("prompt", null);
        var data = JsonSerializer.SerializeToElement("display");
        stream.PublishPresentation("repl.display", "first", data, TestContext.Current.CancellationToken);
        Assert.True(stream.TryAttachView(view));
        Assert.False(stream.TryAttachView(view));
        stream.PublishPresentation("repl.display", "second", data, TestContext.Current.CancellationToken);
        Assert.Equal(["input", "display", "display"], view.Page(null, 10, null).Entries.Select(entry => entry.Kind));
    }

    [Fact(Timeout = 30_000)]
    public async Task InputRequestPresentationIsFlattenedOntoTheWireFrame()
    {
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            new NeverCompletingRun(),
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);

        stream.PublishPresentation(
            "input.request",
            displayId: null,
            JsonSerializer.SerializeToElement(
                new FrontendInputRequest("input-abc-1", "Name:", true),
                FrontendEventJsonContext.Default.FrontendInputRequest),
            TestContext.Current.CancellationToken);

        var (frames, channel) = stream.Subscribe(sinceSequence: 0);
        var frame = frames.Single(entry => entry.Type == "input.request");
        Assert.Equal("input-abc-1", frame.RequestId);
        Assert.Equal("Name:", frame.Prompt);
        Assert.True(frame.Password);
        Assert.Null(frame.Data);
        stream.Unsubscribe(channel);
        await Task.CompletedTask;
    }

    [Fact(Timeout = 30_000)]
    public async Task AnApprovalInputRequestKeepsItsDiscriminatorAndContextOnTheWire()
    {
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            new NeverCompletingRun(),
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);

        stream.PublishPresentation(
            "input.request",
            displayId: null,
            JsonSerializer.SerializeToElement(
                new FrontendInputRequest(
                    "approve-abc-1",
                    "Allow 'remove_file' to run?",
                    Password: false,
                    Schema: null,
                    ServerId: null,
                    Kind: FrontendInputKind.Approval,
                    Tool: "remove_file",
                    Reason: "It may destroy data."),
                FrontendEventJsonContext.Default.FrontendInputRequest),
            TestContext.Current.CancellationToken);

        var (frames, channel) = stream.Subscribe(sinceSequence: 0);
        var frame = frames.Single(entry => entry.Type == "input.request");

        // The lift is hand-written, so a forgotten field silently disappears from the wire
        // and the frontend can no longer tell an approval from a plain prompt.
        Assert.Equal(FrontendInputKind.Approval, frame.Kind);
        Assert.Equal("remove_file", frame.Tool);
        Assert.Equal("It may destroy data.", frame.Reason);
        Assert.Equal("approve-abc-1", frame.RequestId);
        stream.Unsubscribe(channel);
        await Task.CompletedTask;
    }

    [Fact(Timeout = 30_000)]
    public async Task APendingInputRequestReplaysForAReconnectingClient()
    {
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            new NeverCompletingRun(),
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);

        stream.PublishPresentation(
            "input.request",
            displayId: null,
            JsonSerializer.SerializeToElement(
                new FrontendInputRequest(
                    "approve-replay-1",
                    "Allow 'remove_file' to run?",
                    Password: false,
                    Schema: null,
                    ServerId: null,
                    Kind: FrontendInputKind.Approval,
                    Tool: "remove_file",
                    Reason: "It may destroy data."),
                FrontendEventJsonContext.Default.FrontendInputRequest),
            TestContext.Current.CancellationToken);

        // The reconnecting client resumes from the last sequence it observed. The request
        // carries no sequence of its own, so the replay decision is explicit: without it the
        // request is answerable in principle but invisible in practice, and the user can only
        // let it time out.
        var (frames, channel) = stream.Subscribe(sinceSequence: 1);
        var frame = frames.Single(entry => entry.Type == "input.request");
        Assert.Equal("approve-replay-1", frame.RequestId);
        Assert.Equal(FrontendInputKind.Approval, frame.Kind);
        Assert.Equal("remove_file", frame.Tool);
        Assert.Equal("It may destroy data.", frame.Reason);
        stream.Unsubscribe(channel);
        await Task.CompletedTask;
    }

    [Fact(Timeout = 30_000)]
    public async Task AnUnsequencedNonRequestFrameIsNotReplayed()
    {
        // The widening must be exactly "pending requests", not "every unsequenced frame":
        // replaying display noise would duplicate rendered output on every reconnect.
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            new NeverCompletingRun(),
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);

        stream.PublishPresentation(
            "repl.display",
            "display-1",
            JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement>
            {
                ["text/plain"] = JsonSerializer.SerializeToElement("hi")
            }),
            TestContext.Current.CancellationToken);

        var (frames, channel) = stream.Subscribe(sinceSequence: 1);
        Assert.DoesNotContain(frames, entry => entry.Type == "repl.display");
        stream.Unsubscribe(channel);
        await Task.CompletedTask;
    }

    [Fact]
    public void TheApprovalKindReachesTheWireAsAString()
    {
        // Every other assertion in this file round-trips through the same JSON context, so a
        // numeric enum encoding would pass all of them while no real client could read it.
        // This pins the raw JSON the extension actually parses.
        var frame = new FrontendEventFrame(
            "input.request",
            RequestId: "approve-wire-1",
            Prompt: "Allow 'remove_file' to run?",
            Password: false,
            Kind: FrontendInputKind.Approval,
            Tool: "remove_file",
            Reason: "It may destroy data.");

        var json = JsonSerializer.Serialize(frame, FrontendEventJsonContext.Default.FrontendEventFrame);

        Assert.Contains("\"kind\":\"approval\"", json);
        Assert.Contains("\"tool\":\"remove_file\"", json);
        Assert.Contains("\"reason\":\"It may destroy data.\"", json);
        // The numeric form is what the default source-generated converter emits; it must not
        // reappear.
        Assert.DoesNotContain("\"kind\":2", json);
    }

    [Fact(Timeout = 30_000)]
    public async Task OtherPresentationFramesKeepTheDisplayIdAndBundleData()
    {
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            new NeverCompletingRun(),
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);
        var bundle = JsonSerializer.SerializeToElement(
            new Dictionary<string, JsonElement>
            {
                ["text/plain"] = JsonSerializer.SerializeToElement("hi")
            });

        stream.PublishPresentation(
            "repl.display",
            "display-1",
            bundle,
            TestContext.Current.CancellationToken);

        var (frames, channel) = stream.Subscribe(sinceSequence: 0);
        var frame = frames.Single(entry => entry.Type == "repl.display");
        Assert.Equal("display-1", frame.DisplayId);
        Assert.NotNull(frame.Data);
        Assert.Equal("hi", frame.Data!.Value.GetProperty("text/plain").GetString());
        stream.Unsubscribe(channel);
        await Task.CompletedTask;
    }

    [Fact(Timeout = 30_000)]
    public async Task ReplayMarksSettledStartsHistoricalAndOmitsTheirInputRequests()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var run = ScriptedRun.HeldDeltas(0);
        await using var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            run,
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);
        var (_, liveChannel) = stream.Subscribe(sinceSequence: 0);
        stream.Start(null);

        try
        {
            var liveStart = await liveChannel.Reader.ReadAsync(deadline.Token);
            Assert.Equal("run.started", liveStart.Type);
            Assert.True(liveStart.RunActive);
            stream.PublishPresentation(
                "input.request",
                displayId: null,
                JsonSerializer.SerializeToElement(
                    new FrontendInputRequest("approve-replay-1", "Allow?", Password: false),
                    FrontendEventJsonContext.Default.FrontendInputRequest),
                deadline.Token);
            var (active, channel) = stream.Subscribe(sinceSequence: 0);
            try
            {
                var started = Assert.Single(active, frame => frame.Type == "run.started");
                Assert.True(started.RunActive);
                Assert.Contains(active, frame => frame.RequestId == "approve-replay-1");
            }
            finally
            {
                stream.Unsubscribe(channel);
            }
        }
        finally
        {
            stream.Unsubscribe(liveChannel);
            run.Release();
        }

        var (settled, _) = await WaitForCompletedReplayAsync(stream, sinceSequence: 0, deadline.Token);
        var historical = Assert.Single(settled, frame => frame.Type == "run.started");
        Assert.False(historical.RunActive);
        Assert.DoesNotContain(settled, frame => frame.Type == "input.request");
        Assert.Contains(settled, frame => frame.Type == "run.completed");
        Assert.Contains("\"runActive\":false", JsonSerializer.Serialize(
            historical,
            FrontendEventJsonContext.Default.FrontendEventFrame));
    }

    [Fact(Timeout = 30_000)]
    public async Task CompletedRunReplaysTheEntireBufferThroughTheSnapshot()
    {
        // A completed run holding more frames than the subscriber queue capacity must
        // deliver every retained frame: the replay travels as the initial snapshot instead
        // of being written into the bounded queue before any reader exists.
        var deltas = 1500;
        var run = ScriptedRun.Deltas(deltas);
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            run,
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);
        stream.Start(null);

        var (initial, channel) = await WaitForCompletedReplayAsync(stream, sinceSequence: 0, TestContext.Current.CancellationToken);
        Assert.True(channel.Reader.Completion.IsCompleted);

        // run.started + run.status(busy) + deltas + run.completed + run.status(idle).
        Assert.Equal(deltas + 4, initial.Count);
        Assert.True(initial.Count > FrontendRunStream.SubscriberQueueCapacity);
        Assert.Equal(Enumerable.Range(1, deltas).Select(index => (long)index), initial.Where(frame => frame.Sequence is { }).Select(frame => frame.Sequence!.Value));
        Assert.Equal("run.completed", initial[^2].Type);
        Assert.Equal("run.status", initial[^1].Type);

        await stream.DisposeAsync();
        await run.Completion;
    }

    [Fact(Timeout = 30_000)]
    public async Task CompletedReplayReleasesAllViewCallbacks()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var run = ScriptedRun.Deltas(1);
        await using var stream = FrontendRunStream.Create(
            AgentSessionId.Create(), run, presentationRouter: null, NullLogger<FrontendRunStream>.Instance);
        FrontendBranchTarget? observed = null;
        var target = new FrontendBranchTarget(run.Id.ToString(), 1, true);
        stream.AttachViewPublisher(static _ => { });
        stream.AttachCommittedTarget(() => target, (_, branch) => observed = branch);
        stream.Start(null);
        await stream.Settled.WaitAsync(deadline.Token);
        Assert.Equal(target, observed);
        Assert.Null(ViewPublisher(stream));
        Assert.Null(TerminalViewPublisher(stream));
        Assert.Null(CommittedTarget(stream));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_viewPublisher")]
    private static extern ref Action<FrontendEventFrame>? ViewPublisher(FrontendRunStream stream);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_terminalViewPublisher")]
    private static extern ref Action<FrontendEventFrame, FrontendBranchTarget?>? TerminalViewPublisher(FrontendRunStream stream);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_committedTarget")]
    private static extern ref Func<FrontendBranchTarget?>? CommittedTarget(FrontendRunStream stream);

    [Fact(Timeout = 30_000)]
    public async Task ResumeBehindRetentionYieldsMissingFrameAndTheRetainedTail()
    {
        // After retention evicts the front of the buffer, a resuming client whose next
        // expected frame precedes the oldest retained sequence must receive run.missing
        // followed by the retained tail — never a silently truncated replay.
        var deltas = 4200;
        var run = ScriptedRun.Deltas(deltas);
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            run,
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);
        stream.Start(null);

        var (initial, channel) = await WaitForCompletedReplayAsync(stream, sinceSequence: 5, TestContext.Current.CancellationToken);
        Assert.True(channel.Reader.Completion.IsCompleted);

        Assert.Equal("run.missing", initial[0].Type);
        // The buffer retains the last ReplayRetention frames overall; the terminal pair
        // (run.completed plus the trailing run.status) occupies two of those slots, so the
        // oldest retained delta is deltas - (ReplayRetention - 2) + 1. The trailing
        // run.status carries no sequence and is not replayable for a resuming subscriber.
        var retainedDeltas = FrontendRunStream.ReplayRetention - 2;
        var oldestRetainedDelta = deltas - retainedDeltas + 1;
        Assert.Equal(1 + retainedDeltas + 1, initial.Count);
        Assert.Equal(oldestRetainedDelta, initial[1].Sequence);
        Assert.Equal(deltas, initial[^2].Sequence);
        Assert.Equal("run.completed", initial[^1].Type);
        Assert.Equal(initial.Where(frame => frame.Sequence is { }).Select(frame => frame.Sequence!.Value).Count(), initial.Where(frame => frame.Sequence is { }).Select(frame => frame.Sequence!.Value).Distinct().Count());

        await stream.DisposeAsync();
        await run.Completion;
    }

    [Fact(Timeout = 30_000)]
    public async Task LiveResumeBehindRetentionYieldsMissingFrameDuringTheRun()
    {
        // The live branch carries the same gap detection: resuming behind the retained
        // window while the run is still in flight opens with run.missing plus the tail.
        var deltas = 4200;
        var run = ScriptedRun.HeldDeltas(deltas);
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            run,
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);
        stream.Start(null);

        // Wait until the buffer has been filled to capacity AND the pump has published the
        // whole held delta range: "count reached the cap" alone also matches mid-fill (the
        // gap frame plus a full window appears as soon as the first eviction fires, while
        // the oldest retained delta is still drifting), which asserted a sequence the run
        // had not reached yet — a race that only slow runners lost. Each buffer append
        // completes the replay signal, so the wait is append-driven: one snapshot per
        // append, and the settled shape is asserted synchronously once observed.
        var oldestRetainedDelta = deltas - FrontendRunStream.ReplayRetention + 1;
        IReadOnlyList<FrontendEventFrame> snapshot;
        while (true)
        {
            // Capture the append signal BEFORE the snapshot: the signal-swap and the
            // append share the stream lock, so an append between the snapshot and the
            // capture cannot strand the waiter on an already-consumed signal. The run
            // is held mid-flight here, so appends are the only advancing event.
            var appended = stream.ReplayAppended;
            var (initial, channel) = stream.Subscribe(sinceSequence: 5);
            snapshot = initial;
            var settled = initial.Count >= 1 + FrontendRunStream.ReplayRetention &&
                          initial[1].Sequence == oldestRetainedDelta;
            stream.Unsubscribe(channel);
            if (settled) break;

            await appended.WaitAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal("run.missing", snapshot[0].Type);
        // Mid-run the buffer holds the last ReplayRetention deltas; the run is held before
        // any terminal frame publishes, so the oldest retained delta is
        // deltas - ReplayRetention + 1.
        Assert.Equal(deltas - FrontendRunStream.ReplayRetention + 1, snapshot[1].Sequence);

        run.Release();
        await WaitForCompletedReplayAsync(stream, sinceSequence: 0, TestContext.Current.CancellationToken);
        await stream.DisposeAsync();
        await run.Completion;
    }

    [Theory(Timeout = 30_000)]
    [InlineData(FrontendRunStream.ReplayRetention - 1)]
    [InlineData(FrontendRunStream.ReplayRetention)]
    public async Task ChildFrameEvictionReportsTheMissingParentHistory(int childFrames)
    {
        var run = ScriptedRun.HeldDeltas(3);
        await using var stream = FrontendRunStream.Create(
            run.SessionId, run, null, NullLogger.Instance);
        stream.Start(null);
        try
        {
            while (true)
            {
                var appended = stream.ReplayAppended;
                var (snapshot, subscription) = stream.Subscribe(0);
                stream.Unsubscribe(subscription);
                if (snapshot.Any(frame => frame.Sequence == 3)) break;
                await appended.WaitAsync(TestContext.Current.CancellationToken);
            }

            var childId = AgentRunId.Create().Value.ToString("N");
            for (var index = 1; index <= childFrames; index++)
                stream.PublishChildFrame(new FrontendEventFrame("assistant.delta", RunId: childId, Sequence: index));

            var (frames, channel) = stream.Subscribe(1);
            stream.Unsubscribe(channel);
            Assert.Equal("run.missing", frames[0].Type);
        }
        finally
        {
            run.Release();
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task PumpFailureCancelsAndDisposesTheRunExactlyOnce()
    {
        // A pump that dies on an unanticipated exception must settle the run it owns: the
        // producer parks in the run's bounded events channel, so without a bounded cancel
        // the completion task, the stream disposal, and the session's turn gate never
        // release.
        var run = ScriptedRun.FaultingAfter(2);
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            run,
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);
        stream.Start(null);

        var (_, channel) = stream.Subscribe(sinceSequence: 0);
        await foreach (var frame in channel.Reader.ReadAllAsync(TestContext.Current.CancellationToken))
            if (frame.Type == "run.failed")
                break;

        // Before the fix this disposal hung on the pump's completion: nothing settled the
        // run, so the pump never reached its disposal task. The pump must cancel and
        // dispose the run exactly once.
        await stream.DisposeAsync();
        Assert.Equal(1, run.CancelCount);
        Assert.Equal(1, run.DisposeCount);
        Assert.True(run.Completion.IsCompleted);
        stream.Unsubscribe(channel);
    }

    [Fact(Timeout = 30_000)]
    public async Task DisposingACompletedStreamDisposesTheRunExactlyOnce()
    {
        var run = ScriptedRun.Deltas(3);
        var stream = FrontendRunStream.Create(
            AgentSessionId.Create(),
            run,
            presentationRouter: null,
            NullLogger<FrontendRunStream>.Instance);
        stream.Start(null);
        await WaitForCompletedReplayAsync(stream, sinceSequence: 0, TestContext.Current.CancellationToken);

        await stream.DisposeAsync();
        await stream.DisposeAsync();
        Assert.Equal(1, run.DisposeCount);
        Assert.Equal(0, run.CancelCount);
        await run.Completion;
    }

    [Theory(Timeout = 30_000)]
    [InlineData("cancel")]
    [InlineData("completion")]
    [InlineData("dispose")]
    [InlineData("both")]
    public async Task ShutdownUsesOneBudgetAndKeepsOwnershipAfterTimeout(string blockedStage)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var clock = new FakeTimeProvider();
        var run = new UncooperativeRun(blockedStage);
        var stream = FrontendRunStream.Create(run.SessionId, run, null, NullLogger.Instance, clock);
        stream.Start(null);
        try
        {
            await run.EventsStarted.Task.WaitAsync(deadline.Token);
            var dispose = stream.DisposeAsync().AsTask();
            await stream.SettlementBudgetRegistered.WaitAsync(deadline.Token);
            await run.CancelRequested.Task.WaitAsync(deadline.Token);
            if (blockedStage == "both")
            {
                clock.Advance(TimeSpan.FromSeconds(10));
                run.AllowCancellation();
                await run.DisposeStarted.Task.WaitAsync(deadline.Token);
                clock.Advance(FrontendRunStream.ShutdownCancelTimeout - TimeSpan.FromSeconds(10));
            }
            else
            {
                if (blockedStage == "dispose") await run.DisposeStarted.Task.WaitAsync(deadline.Token);
                clock.Advance(FrontendRunStream.ShutdownCancelTimeout);
            }

            await Assert.ThrowsAnyAsync<TimeoutException>(() => dispose.WaitAsync(deadline.Token));
            await Assert.ThrowsAnyAsync<TimeoutException>(() => stream.Settled.WaitAsync(deadline.Token));
            Assert.False(run.Disposed.Task.IsCompleted);
        }
        finally
        {
            run.Release();
            await run.Disposed.Task.WaitAsync(deadline.Token);
        }
    }

    /// <summary>Waits for the run's pump to reach its terminal frame and returns the
    /// completed-run replay snapshot taken at <paramref name="sinceSequence" />. The
    /// append signal is captured before each snapshot (the swap and the append share
    /// the stream lock, closing the stranded-waiter window); completion is detected by
    /// the channel the subscription itself holds, which MarkCompleted completes.</summary>
    private static async Task<(IReadOnlyList<FrontendEventFrame> Initial, Channel<FrontendEventFrame> Channel)>
        WaitForCompletedReplayAsync(
            FrontendRunStream stream,
            long sinceSequence,
            CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var appended = stream.ReplayAppended;
            var (initial, channel) = stream.Subscribe(sinceSequence);
            if (channel.Reader.Completion.IsCompleted) return (initial, channel);

            // The run may have completed between the signal capture and this subscribe;
            // the channel check above catches it. Otherwise one more append (or the
            // completion transition, which notifies the same signal) re-checks.
            stream.Unsubscribe(channel);
            await appended.WaitAsync(deadline.Token);
        }
    }

    /// <summary>
    ///     An Agent fault is observable only through the frontend: `Maieutics.Agent` emits no
    ///     log records by design (docs/contracts/logging.md), and the `run.failed` frame carries its
    ///     code only to clients still attached. Pin the log record, or a failed run becomes
    ///     an unexplained 4xx/timeout for whoever investigates.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AnAgentFailureLogsItsProtocolCode()
    {
        var logger = new CapturingLogger();
        var run = ScriptedRun.FaultingWith(
            count: 2,
            new AgentContentCompatibilityException("text/unknown", new InvalidOperationException("boom")));
        var stream = FrontendRunStream.Create(AgentSessionId.Create(), run, presentationRouter: null, logger);
        stream.Start(null);

        var (_, channel) = stream.Subscribe(sinceSequence: 0);
        await foreach (var frame in channel.Reader.ReadAllAsync(TestContext.Current.CancellationToken))
            if (frame.Type == "run.failed")
                break;
        stream.Unsubscribe(channel);
        await stream.DisposeAsync();

        var runId = run.Id.Value.ToString("N");
        var record = Assert.Single(logger.Records, entry => entry.Message.Contains("agent_unsupported_response", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, record.Level);
        Assert.Contains(runId, record.Message);
        Assert.IsType<AgentContentCompatibilityException>(record.Exception);
    }

    /// <summary>
    ///     When the pump stops with the run still incomplete, the settlement cancels it, so
    ///     the outcome a caller observes is that cancellation rather than the run's own
    ///     result. Without a record the two are indistinguishable in the logs.
    /// </summary>
    [Fact(Timeout = 30_000)]
    public async Task AnIncompletePumpSettlementLogsThatItCancelledTheRun()
    {
        var logger = new CapturingLogger();
        var run = ScriptedRun.FaultingAfter(2);
        var stream = FrontendRunStream.Create(AgentSessionId.Create(), run, presentationRouter: null, logger);
        stream.Start(null);

        var (_, channel) = stream.Subscribe(sinceSequence: 0);
        await foreach (var frame in channel.Reader.ReadAllAsync(TestContext.Current.CancellationToken))
            if (frame.Type == "run.failed")
                break;
        stream.Unsubscribe(channel);
        await stream.DisposeAsync();

        var runId = run.Id.Value.ToString("N");
        Assert.Contains(logger.Records, entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains(runId, StringComparison.Ordinal) &&
            entry.Message.Contains("still incomplete", StringComparison.Ordinal));
        // The settle line must state the outcome; the cancellation the sweep issues is what
        // the run's completion reports, so a reader can tell it apart from the run's own result.
        Assert.Contains(logger.Records, entry =>
            entry.Message.Contains(runId, StringComparison.Ordinal) &&
            entry.Message.Contains("settled with outcome", StringComparison.Ordinal));
    }

    /// <summary>Captures records so tests can assert on the diagnostic surface.</summary>
    private sealed class CapturingLogger : ILogger
    {
        // The pump thread appends while the test thread asserts; a plain list would
        // both tear enumerations and race the settlement records into the snapshot.
        private readonly Lock _gate = new();
        private readonly List<(LogLevel Level, string Message, Exception? Exception)> _records = [];

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Records
        {
            get
            {
                lock (_gate)
                {
                    return _records.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _records.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }

    /// <summary>A run whose pump is never started; presentation publishing only needs
    /// the identity and the replay buffer.</summary>
    private sealed class NeverCompletingRun : IAgentRun
    {
        public AgentRunId Id { get; } = AgentRunId.Create();

        public AgentSessionId SessionId { get; } = AgentSessionId.Create();

        public IAsyncEnumerable<AgentEvent> Events => AsyncEnumerableEmpty();

        // Never completed: the fake never starts a pump, so nobody observes it.
        public Task<AgentRunResult> Completion { get; } = new TaskCompletionSource<AgentRunResult>().Task;

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static async IAsyncEnumerable<AgentEvent> AsyncEnumerableEmpty()
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>A run with independently held teardown stages for virtual-time shutdown tests.</summary>
    private sealed class UncooperativeRun(string blockedStage) : IAgentRun
    {
        private readonly Channel<AgentEvent> _events = Channel.CreateBounded<AgentEvent>(1);
        private readonly TaskCompletionSource<AgentRunResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource EventsStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CancelRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DisposeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AgentRunId Id { get; } = AgentRunId.Create();
        public AgentSessionId SessionId { get; } = AgentSessionId.Create();
        public IAsyncEnumerable<AgentEvent> Events => ReadEventsAsync();
        public Task<AgentRunResult> Completion => _completion.Task;

        public async Task CancelAsync(CancellationToken cancellationToken = default)
        {
            CancelRequested.TrySetResult();
            if (blockedStage is "cancel" or "both") await _cancelRelease.Task;
            if (blockedStage != "completion") _completion.TrySetCanceled();
        }

        public async ValueTask DisposeAsync()
        {
            DisposeStarted.TrySetResult();
            if (blockedStage is "dispose" or "both") await _release.Task;
            Disposed.TrySetResult();
        }

        internal void AllowCancellation() => _cancelRelease.TrySetResult();
        internal void Release()
        {
            _cancelRelease.TrySetResult();
            _release.TrySetResult();
            _completion.TrySetCanceled();
        }

        private async IAsyncEnumerable<AgentEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            EventsStarted.TrySetResult();
            await foreach (var item in _events.Reader.ReadAllAsync(cancellationToken)) yield return item;
        }
    }

    /// <summary>A scripted run whose completion follows normal event exhaustion or explicit cancellation.</summary>
    private sealed class ScriptedRun : IAgentRun
    {
        private readonly Func<ScriptedRun, IAsyncEnumerable<AgentEvent>> _events;

        private readonly TaskCompletionSource<AgentRunResult> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _cancelCount;
        private int _disposeCount;

        private ScriptedRun(Func<ScriptedRun, IAsyncEnumerable<AgentEvent>> events) => _events = events;

        public AgentRunId Id { get; } = AgentRunId.Create();

        public AgentSessionId SessionId { get; } = AgentSessionId.Create();

        public IAsyncEnumerable<AgentEvent> Events => _events(this);

        public Task<AgentRunResult> Completion => _completion.Task;

        public int CancelCount => Volatile.Read(ref _cancelCount);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        /// <summary>Releases a run held mid-flight by <see cref="HeldDeltas" />.</summary>
        public void Release() => _hold.TrySetResult();

        /// <summary>A run streaming <paramref name="count" /> text deltas and completing.</summary>
        public static ScriptedRun Deltas(int count)
        {
            return new ScriptedRun(run => Iterate(run, count, gate: null, faultAfter: null));
        }

        /// <summary>A run streaming <paramref name="count" /> deltas and then waiting on a
        /// hold gate before completing, so tests can inspect mid-run replay state.</summary>
        public static ScriptedRun HeldDeltas(int count)
        {
            return new ScriptedRun(run => Iterate(run, count, gate: run._hold, faultAfter: null));
        }

        /// <summary>A run that throws after <paramref name="count" /> deltas and never
        /// completes on its own, modeling a producer parked in the bounded event channel
        /// while the pump dies on an unanticipated failure.</summary>
        public static ScriptedRun FaultingAfter(int count)
        {
            return new ScriptedRun(run => Iterate(run, count, gate: null, faultAfter: count));
        }

        /// <summary>A run whose event stream faults with a typed <see cref="AgentException" />,
        /// modeling a run that fails with a protocol-visible cause.</summary>
        public static ScriptedRun FaultingWith(int count, Exception failure)
        {
            return new ScriptedRun(run => Iterate(run, count, gate: null, faultAfter: count, failure: failure));
        }

        public async Task CancelAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _cancelCount);
            // Mirrors the real run: cancellation unblocks the parked producer, whose
            // termination settles the completion task and releases the session's turn gate.
            await Task.Yield();
            _completion.TrySetResult(BuildResult());
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return ValueTask.CompletedTask;
        }

        private AgentRunResult BuildResult()
        {
            return new AgentRunResult(
                Id,
                new ChatMessage(ChatRole.User, "user"),
                new ChatMessage(ChatRole.Assistant, "answer"),
                new AgentTranscript(SessionId, 0, ImmutableArray<AgentTranscriptTurn>.Empty));
        }

        private static async IAsyncEnumerable<AgentEvent> Iterate(
            ScriptedRun run,
            int count,
            TaskCompletionSource? gate,
            int? faultAfter,
            Exception? failure = null)
        {
            var messageId = AgentMessageId.Create();
            for (var sequence = 1; sequence <= count; sequence++)
            {
                yield return new AgentTextDelta(run.Id, sequence, messageId, $"d{sequence}");
                if (faultAfter is { } fault && sequence == fault)
                    throw failure ?? new InvalidOperationException("The content mapping failed unexpectedly.");
            }

            if (gate is not null) await gate.Task.ConfigureAwait(false);
            run._completion.TrySetResult(run.BuildResult());
        }
    }
}
