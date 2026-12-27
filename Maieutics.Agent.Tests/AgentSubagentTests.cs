using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using ScriptedChatClient = Maieutics.Testing.ScriptedChatClient;

namespace Maieutics.Agent.Tests;

public sealed class AgentSubagentTests
{
    [Fact(Timeout = 30_000)]
    public async Task RegisteredChildIsNotCountedAgainAsAnInFlightStartup()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var cancellationToken = budget.Token;
        IAgentSubagentSpawner? spawner = null;
        Task<IAgentSubagentHandle>? sibling = null;
        var starts = 0;
        var sink = new StartupCallbackSink(() =>
        {
            if (Interlocked.Increment(ref starts) == 1 && spawner is { } parent)
                sibling = parent.StartChildAsync(new AgentSubagentSpec { Input = "sibling", Tools = [] }, cancellationToken).AsTask();
        });
        var spawn = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            spawner = AgentSubagentContext.GetRequired(arguments);
            var first = await spawner.StartChildAsync(new AgentSubagentSpec { Input = "first", Tools = [] }, token);
            var second = await Assert.IsType<Task<IAgentSubagentHandle>>(sibling).WaitAsync(token);
            var results = await Task.WhenAll(first.Completion, second.Completion).WaitAsync(token);
            Assert.All(results, result => Assert.Equal(AgentSubagentStatus.Completed, result.Status));
            return SpawnValue("completed", null, null);
        });
        using var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("spawn", "agent_spawn")),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, MaxChildrenPerTurn = 2, EventSink = sink }
        }, [spawn]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), budget.Token);
        await ReadEventsAsync(run, budget.Token);
        Assert.Equal("done", (await run.Completion.WaitAsync(budget.Token)).AssistantMessage.Text);
        Assert.Equal(2, starts);
    }

    private sealed class NoopSubagentSink : IAgentSubagentEventSink
    {
        public ValueTask OnSubagentEventAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentEvent agentEvent,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class StartupCallbackSink(Action onStarted) : IAgentSubagentEventSink, IAgentSubagentLifecycleSink
    {
        public ValueTask OnSubagentStartedAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentRunId childRunId,
            CancellationToken cancellationToken)
        {
            onStarted();
            return ValueTask.CompletedTask;
        }

        public ValueTask OnSubagentEventAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentEvent agentEvent,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask OnSubagentSettledAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentRunId childRunId,
            AgentSubagentStatus status,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    [Fact(Timeout = 30_000)]
    public async Task LifecycleHookReportsSubagentStartedAndSettledWithProfile()
    {
        var events = new List<AgentLifecycleEvent>();
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec
                {
                    Input = "review task",
                    Profile = "reviewer"
                }, token)
                .ConfigureAwait(false);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), result.Report, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("spawn", "agent_spawn")),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new NoopSubagentSink() },
            Lifecycle = (item, _) =>
            {
                lock (events) events.Add(item);
                if (item.Event == "subagent.settled") settled.TrySetResult();
                return Task.FromResult(true);
            }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        await settled.Task.WaitAsync(TestContext.Current.CancellationToken);

        AgentLifecycleEvent[] snapshot;
        lock (events) snapshot = [.. events];
        var started = Assert.Single(snapshot, static item => item.Event == "subagent.started");
        Assert.Equal(session.Id.Value, started.SessionId);
        Assert.Equal(run.Id.Value, started.RunId);
        Assert.NotNull(started.ChildSessionId);
        Assert.NotNull(started.ChildRunId);
        Assert.Equal("reviewer", started.Profile);
        var finished = Assert.Single(snapshot, static item => item.Event == "subagent.settled");
        Assert.Equal(session.Id.Value, finished.SessionId);
        Assert.Equal(run.Id.Value, finished.RunId);
        Assert.Equal(started.ChildSessionId, finished.ChildSessionId);
        Assert.Equal(started.ChildRunId, finished.ChildRunId);
        Assert.Equal("reviewer", finished.Profile);
        Assert.Equal("completed", finished.Status);
    }

    [Fact(Timeout = 30_000)]
    public async Task RunSpawnedChildNotificationsCarryTheOwningSessionAndParentRun()
    {
        var sink = new OriginRecordingSink();
        var handleSource = new TaskCompletionSource<IAgentSubagentHandle>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            handleSource.TrySetResult(handle);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), result.Report, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("done"),
            (_, _) => StreamAsync("next"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            MaxRetainedTurns = 1,
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = sink }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        await sink.Settled.Task.WaitAsync(TestContext.Current.CancellationToken);

        var handle = await handleSource.Task.WaitAsync(TestContext.Current.CancellationToken);
        var report = Assert.Single(session.GetRecentChildReports());
        Assert.Equal(handle.RunId.Value, report.RunId);
        Assert.Equal(AgentSubagentStatus.Completed, report.Status);
        Assert.Equal("child report", report.Report);
        Assert.Empty(session.SubagentHost.ListChildren());
        var notifications = sink.Notifications;
        Assert.Contains("started", notifications.Select(notification => notification.Kind));
        Assert.Contains("event", notifications.Select(notification => notification.Kind));
        Assert.Contains("settled", notifications.Select(notification => notification.Kind));
        foreach (var notification in notifications)
        {
            Assert.Equal(session.Id, notification.OwnerSessionId);
            Assert.Equal(notification.OwnerRunId, run.Id);
            Assert.Equal(handle.SessionId, notification.ChildSessionId);
            Assert.Equal(handle.RunId, notification.ChildRunId);
        }

        var token = TestContext.Current.CancellationToken;
        await using var next = await session.StartTurnAsync(AgentTurn.FromText("Another turn"), token);
        await ReadEventsAsync(next, token);
        await next.Completion.WaitAsync(token);
        Assert.Empty(session.GetRecentChildReports());
    }

    [Fact(Timeout = 30_000)]
    public async Task NestedChildNotificationsCarryTheRootOwnerOfTheSpawnChain()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var sink = new OriginRecordingSink();
        var grandchild = new TaskCompletionSource<IAgentSubagentHandle>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var nested = AgentToolContext.GetRequired(arguments).ParentRun is not null;
            var handle = await AgentSubagentContext.GetRequired(arguments).StartChildAsync(
                new AgentSubagentSpec
                {
                    Input = nested ? "grandchild" : "child",
                    Tools = nested ? [] : ["agent_spawn"]
                }, token);
            if (nested) grandchild.TrySetResult(handle);
            var result = await handle.Completion.WaitAsync(token);
            Assert.Equal(AgentSubagentStatus.Completed, result.Status);
            return SpawnValue("completed", result.Report, null);
        });
        using var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("parent-spawn", "agent_spawn")),
            (_, _) => StreamAsync(ToolCallUpdate("child-spawn", "agent_spawn")),
            (_, _) => StreamAsync("grandchild report"),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("parent report"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 2, EventSink = sink }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("parent"), budget.Token);
        await ReadEventsAsync(run, budget.Token);
        await run.Completion.WaitAsync(budget.Token);
        var grandchildHandle = await grandchild.Task.WaitAsync(budget.Token);
        var reports = session.GetRecentChildReports();
        Assert.Equal(2, reports.Length);
        Assert.Contains(reports, report => report.RunId == grandchildHandle.RunId.Value &&
                                           report.Report == "grandchild report");

        // Every frame of the spawn tree rolls up to the top-level display owner, so a nested
        // child never addresses an intermediate session that has no frontend stream.
        foreach (var item in sink.Notifications)
        {
            Assert.Equal(session.Id, item.OwnerSessionId);
            Assert.Equal(run.Id, item.OwnerRunId);
        }
        Assert.Contains(sink.Notifications,
            item => item.Kind == "started" && item.ChildSessionId == grandchildHandle.SessionId);
        Assert.Contains(sink.Notifications,
            item => item.Kind == "event" && item.ChildSessionId == grandchildHandle.SessionId);
        Assert.Contains(sink.Notifications,
            item => item.Kind == "settled" && item.ChildSessionId == grandchildHandle.SessionId);
    }

    [Fact(Timeout = 30_000)]
    public async Task DetachedChildNotificationsCarryTheOwningSessionWithoutAParentRun()
    {
        var sink = new OriginRecordingSink();
        var subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = sink };
        var session = new AgentSession(
            new ScriptedChatClient((_, _) => StreamAsync("detached report")),
            new AgentSessionOptions { Subagents = subagents });
        var handle = await session.SubagentHost.StartDetachedChildAsync(
            new AgentSubagentSpec { Input = "detached task" },
            new AgentSessionOptions { Subagents = subagents },
            [],
            TestContext.Current.CancellationToken);

        await session.SubagentHost.WaitDetachedAsync(
            handle.RunId, Timeout.InfiniteTimeSpan, TestContext.Current.CancellationToken);
        await sink.Settled.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.NotEmpty(sink.Notifications);
        foreach (var item in sink.Notifications)
        {
            Assert.Equal(session.Id, item.OwnerSessionId);
            Assert.Null(item.OwnerRunId);
            Assert.Equal(handle.SessionId, item.ChildSessionId);
            Assert.Equal(handle.RunId, item.ChildRunId);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task BlockingSpawnReturnsChildReportAndParentTranscriptStaysTurnShaped()
    {
        var collector = new EventCollector();
        var childResults = new TaskCompletionSource<AgentSubagentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            childResults.TrySetResult(result);
            return SpawnValue("completed", result.Report, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var childResult = await childResults.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal("done", result.AssistantMessage.Text);
        Assert.Equal(AgentSubagentStatus.Completed, childResult.Status);
        Assert.Equal("child report", childResult.Report);
        Assert.NotEqual(session.Id, childResult.SessionId);
        var finished = events.OfType<AgentToolFinished>().Single();
        Assert.Equal("ok", finished.Result.GetProperty("status").GetString());
        var transcript = session.GetTranscriptSnapshot();
        var item = Assert.Single(transcript.Turns);
        Assert.Equal("done", item.Messages[^1].Text);
        await collector.Settled.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Contains(collector.Events, pair => pair.Event is AgentTextDelta);
        Assert.All(collector.Events.Select(pair => pair.SessionId), id => Assert.True(id == childResult.SessionId));
    }

    [Fact(Timeout = 30_000)]
    public async Task ParentCancellationCancelsRunningChildAndPreservesParentContext()
    {
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handleSource = new TaskCompletionSource<IAgentSubagentHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            handleSource.TrySetResult(handle);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), null, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            (_, token) => WaitAfterTextAsync("child started", childStarted, token));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new EventCollector() }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        await childStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        await run.CancelAsync(TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await run.Completion.WaitAsync(TestContext.Current.CancellationToken); });
        var handle = await handleSource.Task.WaitAsync(TestContext.Current.CancellationToken);
        var childResult = await handle.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AgentSubagentStatus.Cancelled, childResult.Status);
        Assert.Equal(AgentSubagentStatus.Cancelled, Assert.Single(session.GetRecentChildReports()).Status);
        var turn = Assert.Single(session.GetTranscriptSnapshot().Turns);
        Assert.True(turn.Truncated);
        Assert.Equal("Spawn", turn.Messages[0].Text);
        var result = Assert.Single(turn.Messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>());
        Assert.Equal("call", result.CallId);
        Assert.Equal("cancelled", Assert.IsType<JsonElement>(result.Result).GetProperty("status").GetString());
        Assert.DoesNotContain(turn.Messages, message => message.Text.Contains("child started", StringComparison.Ordinal));
    }

    [Fact(Timeout = 30_000)]
    public async Task HighVolumeChildEventsStayConsumedAndDoNotStallTheChild()
    {
        var collector = new EventCollector();
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), result.Report, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            (_, _) => StreamTextsAsync(300),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            EventBufferCapacity = 8,
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Single(events.OfType<AgentToolFinished>());
        await collector.Settled.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(collector.Events.Select(pair => pair.Event).OfType<AgentTextDelta>().Count() >= 300);
    }

    [Fact(Timeout = 30_000)]
    public async Task DepthBudgetExhaustedLeavesChildWithoutSpawnContext()
    {
        var childResults = new TaskCompletionSource<AgentSubagentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(
                    new AgentSubagentSpec { Input = "child task", Tools = ["child_probe"] },
                    token)
                .ConfigureAwait(false);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            childResults.TrySetResult(result);
            return result.Status == AgentSubagentStatus.Completed
                ? SpawnValue("completed", result.Report, null)
                : SpawnValue(result.Status.ToString(), null, result.Failure?.GetType().Name);
        });
        var childProbe = CreateSpawnTool("child_probe", (arguments, _) => Task.FromResult<JsonElement?>(SpawnValue(
            AgentSubagentContext.GetRequired(arguments).SessionId.ToString(), null, null)));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            (_, _) => StreamAsync(ToolCallUpdate("grandchild", "child_probe")),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new EventCollector() }
        }, [spawnTool, childProbe]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var childResult = await childResults.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentSubagentStatus.Failed, childResult.Status);
        Assert.Equal(AgentSubagentStatus.Failed, Assert.Single(session.GetRecentChildReports()).Status);
        Assert.IsType<AgentToolInvocationException>(childResult.Failure);
        var item = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal(nameof(AgentToolInvocationException), item.Result.GetProperty("value")
            .GetProperty("failureType").GetString());
        Assert.Single(session.GetTranscriptSnapshot().Turns);
    }

    [Fact(Timeout = 30_000)]
    public async Task PerTurnChildBudgetExhaustionFailsTheSpawnTyped()
    {
        var spawnCalls = 0;
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            if (Interlocked.Increment(ref spawnCalls) > 1)
            {
                try
                {
                    await AgentSubagentContext.GetRequired(arguments)
                        .StartChildAsync(new AgentSubagentSpec { Input = "second child" }, token)
                        .ConfigureAwait(false);
                    return SpawnValue("completed", null, null);
                }
                catch (AgentSubagentBudgetExceededException exception)
                {
                    return SpawnValue("budget_exhausted", null, exception.LimitName);
                }
            }

            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "first child" }, token)
                .ConfigureAwait(false);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), result.Report, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("first", "agent_spawn")),
            (_, _) => StreamAsync("report one"),
            (_, _) => StreamAsync(ToolCallUpdate("second", "agent_spawn")),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions
            {
                MaxDepth = 1,
                MaxChildrenPerTurn = 1,
                EventSink = new EventCollector()
            }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, events.OfType<AgentToolFinished>().Count());
        Assert.Equal(nameof(AgentSubagentOptions.MaxChildrenPerTurn), events.OfType<AgentToolFinished>().Last().Result.GetProperty("value")
            .GetProperty("failureType").GetString());
        Assert.Single(session.GetTranscriptSnapshot().Turns);
    }

    [Fact(Timeout = 30_000)]
    public async Task JoinTerminatesUnsettledChildAtRunEndWithoutStallingCommit()
    {
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handleSource = new TaskCompletionSource<IAgentSubagentHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            handleSource.TrySetResult(handle);
            return SpawnValue("started", null, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            // Route by request shape, never by arrival order: the spawn tool returns before
            // the child's first request, so the parent's next request and the child's only
            // request race for the same scripted slot. The parent's post-tool request carries
            // the function result; the child's first request is a single user message. Both
            // slots share the router because either side may dequeue first.
            (messages, token) => messages.Any(message =>
                message.Contents.Any(content => content is FunctionResultContent))
                ? StreamAsync("done")
                : WaitWithoutOutputAsync(childStarted, token),
            (messages, token) => messages.Any(message =>
                message.Contents.Any(content => content is FunctionResultContent))
                ? StreamAsync("done")
                : WaitWithoutOutputAsync(childStarted, token));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new EventCollector() }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var handle = await handleSource.Task.WaitAsync(TestContext.Current.CancellationToken);
        await childStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal("done", result.AssistantMessage.Text);
        Assert.Single(session.GetTranscriptSnapshot().Turns);
        Assert.Equal("ok", events.OfType<AgentToolFinished>().Single().Result.GetProperty("status").GetString());
        var childResult = await handle.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AgentSubagentStatus.Cancelled, childResult.Status);
    }

    [Fact(Timeout = 30_000)]
    public async Task SinkFailureTerminatesChildInsteadOfStallingIt()
    {
        var collector = new EventCollector { FailAfter = 2 };
        var childResults = new TaskCompletionSource<AgentSubagentResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            childResults.TrySetResult(result);
            return SpawnValue(result.Status.ToString(), null, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            (_, token) => StreamUntilCanceledAsync(token),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var childResult = await childResults.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentSubagentStatus.Cancelled, childResult.Status);
        Assert.Equal(2, collector.Events.Count());
        Assert.Equal(nameof(AgentSubagentStatus.Cancelled), events.OfType<AgentToolFinished>().Single().Result.GetProperty("value")
            .GetProperty("status").GetString());
    }

    [Fact]
    public void PositiveDepthWithoutEventSinkFailsConfiguration()
    {
        var client = new ScriptedChatClient((_, _) => StreamAsync("done"));

        Assert.ThrowsAny<InvalidOperationException>(() => new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1 }
        }));
    }

    [Fact(Timeout = 30_000)]
    public async Task SubagentDepthCeilingOutsideTheSupportedRangeIsRejected()
    {
        var session = new AgentSession(new ScriptedChatClient((_, _) => StreamAsync("done")));
        var options = new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new EventCollector() }
        };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await session.SubagentHost.StartDetachedChildAsync(
                new AgentSubagentSpec { Input = "x", MaxDepth = 9 },
                options,
                [],
                TestContext.Current.CancellationToken);
        });
    }

    [Fact(Timeout = 30_000)]
    public async Task UnknownAllowlistToolNameRejectsTheSpec()
    {
        var session = new AgentSession(new ScriptedChatClient((_, _) => StreamAsync("done")));
        var tool = AIFunctionFactory.Create(
            (string text) => text,
            new AIFunctionFactoryOptions { Name = "known" });
        var tools = ImmutableDictionary.Create<string, AIFunction>(StringComparer.Ordinal).Add("known", tool);
        var parentRunId = AgentRunId.Create();
        var spawner = session.SubagentHost.CreateSpawner(
            parentRunId,
            new AgentSubagentOwner(session.Id, parentRunId),
            tools,
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new EventCollector() }
            }, static () => throw new InvalidOperationException("Invalid tools must fail before acquisition."),
            static () => false);

        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
        {
            await spawner.StartChildAsync(
                new AgentSubagentSpec { Input = "x", Tools = ["nope"] }, TestContext.Current.CancellationToken);
        });
    }

    [Fact(Timeout = 30_000)]
    public async Task ChildProfileFiltersCanOnlyRemoveParentTools()
    {
        var collector = new EventCollector();
        var spawn = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var child = await AgentSubagentContext.GetRequired(arguments).StartChildAsync(
                new AgentSubagentSpec
                {
                    Input = "child",
                    AllowedTools = ["keep", "drop"],
                    ExcludeTools = ["keep"]
                }, token);
            var result = await child.Completion.WaitAsync(token);
            return SpawnValue("completed", result.Report, null);
        });
        var keep = AIFunctionFactory.Create(
            (string input) => input, new AIFunctionFactoryOptions { Name = "keep" });
        var drop = AIFunctionFactory.Create(
            (string input) => input, new AIFunctionFactoryOptions { Name = "drop" });
        using var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("spawn", "agent_spawn")),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("parent report"));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
            },
            [spawn, keep, drop]);

        await using var run = await session.StartTurnAsync(
            AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["agent_spawn", "drop", "keep"], ToolNames(0));
        Assert.Equal(["drop"], ToolNames(1));
        Assert.Equal(["agent_spawn", "drop", "keep"], ToolNames(2));

        string[] ToolNames(int request)
        {
            return (client.Options[request]?.Tools ?? [])
                .OfType<AIFunction>()
                .Select(static function => function.Name)
                .OrderBy(static name => name, StringComparer.Ordinal)
                .ToArray();
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task AsyncSpawnThenWaitReturnsTheChildReportWhenTheChildCompletesMidTurn()
    {
        var collector = new EventCollector();
        IAgentSubagentHandle? spawned = null;
        var postToolCalls = 0;
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            spawned = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            return SpawnValue("started", spawned.RunId.Value.ToString("N"), null);
        });
        var waitTool = CreateSpawnTool("agent_wait", async (arguments, token) =>
        {
            var result = await AgentSubagentContext.GetRequired(arguments)
                .WaitChildAsync(spawned!.RunId, Timeout.InfiniteTimeSpan, token)
                .ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), result.Report, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            // Every slot after the first routes by shape: a single user message is a child
            // request, any request carrying a function result is a parent post-tool request.
            // Never mix explicit mid-slots with a racing child.
            Route, Route, Route);
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        }, [spawnTool, waitTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal("done", result.AssistantMessage.Text);
        Assert.NotNull(spawned);
        Assert.Equal("async report", events.OfType<AgentToolFinished>().Last().Result.GetProperty("value")
            .GetProperty("report").GetString());
        await collector.Settled.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Contains(collector.Events, pair => pair.Event is AgentTextDelta);

        IAsyncEnumerable<ChatResponseUpdate> Route(IReadOnlyList<ChatMessage> messages, CancellationToken token)
        {
            return messages.Any(message =>
                message.Contents.Any(content => content is FunctionResultContent))
                ? Interlocked.Increment(ref postToolCalls) == 1
                    ? StreamAsync(ToolCallUpdate("wait", "agent_wait"))
                    : StreamAsync("done")
                : StreamAsync("async report");
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task WaitTimesOutTypedWhileTheChildKeepsRunningUntilTheTurnJoinsIt()
    {
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handleSource = new TaskCompletionSource<IAgentSubagentHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var spawner = AgentSubagentContext.GetRequired(arguments);
            var handle = await spawner
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            handleSource.TrySetResult(handle);
            try
            {
                await spawner.WaitChildAsync(handle.RunId, TimeSpan.FromMilliseconds(500), token)
                    .ConfigureAwait(false);
                return SpawnValue("completed", null, null);
            }
            catch (AgentSubagentWaitTimeoutException)
            {
                return SpawnValue("timeout", null, null);
            }
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            (_, token) => WaitWithoutOutputAsync(childStarted, token),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new EventCollector() }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal("timeout", events.OfType<AgentToolFinished>().Single().Result.GetProperty("value")
            .GetProperty("status").GetString());
        var handle = await handleSource.Task.WaitAsync(TestContext.Current.CancellationToken);
        var childResult = await handle.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AgentSubagentStatus.Cancelled, childResult.Status);
        Assert.Single(session.GetTranscriptSnapshot().Turns);
    }

    [Fact(Timeout = 30_000)]
    public async Task CancelChildTerminatesTheRunningChildAndReturnsItsResult()
    {
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handleSource = new TaskCompletionSource<IAgentSubagentHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var spawner = AgentSubagentContext.GetRequired(arguments);
            var handle = await spawner
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            handleSource.TrySetResult(handle);
            var result = await spawner.CancelChildAsync(handle.RunId, token).ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), null, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            (_, token) => WaitWithoutOutputAsync(childStarted, token),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new EventCollector() }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(nameof(AgentSubagentStatus.Cancelled), events.OfType<AgentToolFinished>().Single().Result.GetProperty("value")
            .GetProperty("status").GetString());
        var handle = await handleSource.Task.WaitAsync(TestContext.Current.CancellationToken);
        var childResult = await handle.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(AgentSubagentStatus.Cancelled, childResult.Status);
    }

    [Fact(Timeout = 30_000)]
    public async Task CancelOnATerminalChildReturnsItsResultUnchanged()
    {
        var postToolCalls = 0;
        IAgentSubagentHandle? spawned = null;
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            spawned = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            var result = await spawned.Completion.WaitAsync(token).ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), result.Report, null);
        });
        var cancelTool = CreateSpawnTool("agent_cancel", async (arguments, token) =>
        {
            var result = await AgentSubagentContext.GetRequired(arguments)
                .CancelChildAsync(spawned!.RunId, token).ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), result.Report, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("spawn", "agent_spawn")),
            Route, Route, Route);
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new EventCollector() }
        }, [spawnTool, cancelTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var finishes = events.OfType<AgentToolFinished>().ToList();
        Assert.Equal(2, finishes.Count());
        Assert.Equal("b report", finishes[0].Result.GetProperty("value").GetProperty("report").GetString());
        Assert.Equal(nameof(AgentSubagentStatus.Completed), finishes[1].Result.GetProperty("value").GetProperty("status").GetString());
        Assert.Equal("b report", finishes[1].Result.GetProperty("value").GetProperty("report").GetString());

        IAsyncEnumerable<ChatResponseUpdate> Route(IReadOnlyList<ChatMessage> messages, CancellationToken token)
        {
            return messages.Any(message =>
                message.Contents.Any(content => content is FunctionResultContent))
                ? Interlocked.Increment(ref postToolCalls) == 1
                    ? StreamAsync(ToolCallUpdate("call", "agent_cancel"))
                    : StreamAsync("done")
                : StreamAsync("b report");
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task UnknownChildRunIdFailsTypedOnWaitAndCancel()
    {
        var unknown = AgentRunId.Create();
        var probeTool = CreateSpawnTool("agent_wait", async (arguments, token) =>
        {
            var spawner = AgentSubagentContext.GetRequired(arguments);
            try
            {
                await spawner.WaitChildAsync(unknown, TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                return SpawnValue("waited", null, null);
            }
            catch (AgentSubagentNotFoundException)
            {
                try
                {
                    await spawner.CancelChildAsync(unknown, token).ConfigureAwait(false);
                    return SpawnValue("cancelled", null, null);
                }
                catch (AgentSubagentNotFoundException)
                {
                    return SpawnValue("not_found", null, null);
                }
            }
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_wait")),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new EventCollector() }
        }, [probeTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Probe"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal("not_found", events.OfType<AgentToolFinished>().Single().Result.GetProperty("value")
            .GetProperty("status").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task OverlappingChildrenReportOnlyAfterBothHaveStarted()
    {
        var collector = new EventCollector();
        var startedSignals = new ConcurrentQueue<TaskCompletionSource>(
        [
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        ]);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childrenStarted = 0;
        IAgentSubagentHandle? first = null;
        IAgentSubagentHandle? second = null;
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var spawner = AgentSubagentContext.GetRequired(arguments);
            first = await spawner.StartChildAsync(new AgentSubagentSpec { Input = "child a" }, token)
                .ConfigureAwait(false);
            second = await spawner.StartChildAsync(new AgentSubagentSpec { Input = "child b" }, token)
                .ConfigureAwait(false);
            return SpawnValue("spawned", null, null);
        });
        var waitTool = CreateSpawnTool("agent_wait", async (arguments, token) =>
        {
            var spawner = AgentSubagentContext.GetRequired(arguments);
            var firstResult = await spawner.WaitChildAsync(first!.RunId, Timeout.InfiniteTimeSpan, token)
                .ConfigureAwait(false);
            var secondResult = await spawner.WaitChildAsync(second!.RunId, Timeout.InfiniteTimeSpan, token)
                .ConfigureAwait(false);
            return SpawnPair(
                firstResult.Status.ToString(),
                secondResult.Status.ToString(),
                firstResult.Report,
                secondResult.Report);
        });
        var postToolCalls = 0;
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            // Every slot after the first routes by shape. A child signals its own start and
            // then holds until BOTH children started, so a sequential runtime deadlocks into
            // the test deadline instead of passing.
            Route, Route, Route, Route);
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        }, [spawnTool, waitTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var finishes = events.OfType<AgentToolFinished>().ToList();
        Assert.Equal(2, finishes.Count());
        Assert.Equal("overlap report", finishes[1].Result.GetProperty("value").GetProperty("reportA").GetString());
        Assert.Equal("overlap report", finishes[1].Result.GetProperty("value").GetProperty("reportB").GetString());
        Assert.Equal(nameof(AgentSubagentStatus.Completed), finishes[1].Result.GetProperty("value").GetProperty("statusA").GetString());
        Assert.Equal(nameof(AgentSubagentStatus.Completed), finishes[1].Result.GetProperty("value").GetProperty("statusB").GetString());
        Assert.Equal(2, collector.Events.Select(pair => pair.SessionId).Distinct().Count());

        IAsyncEnumerable<ChatResponseUpdate> Route(IReadOnlyList<ChatMessage> messages, CancellationToken token)
        {
            return messages.Any(message =>
                message.Contents.Any(content => content is FunctionResultContent))
                ? Interlocked.Increment(ref postToolCalls) == 1
                    ? StreamAsync(ToolCallUpdate("wait", "agent_wait"))
                    : StreamAsync("done")
                : WaitBothStartedAsync(startedSignals, bothStarted, () => Interlocked.Increment(ref childrenStarted), token);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task LifecycleSinkSeesStartedBeforeEventsAndSettledAfterTheChildDrains()
    {
        var collector = new OrderedLifecycleSink();
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            return SpawnValue(result.Status.ToString(), result.Report, null);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "agent_spawn")),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        }, [spawnTool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        await collector.Settled.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "started", "event", "settled" }, collector.Order);
        Assert.Equal(AgentSubagentStatus.Completed, collector.SettledStatus);
    }

    [Fact(Timeout = 30_000)]
    public async Task DetachedReportSurvivesSettlementAfterSessionTurnCommit()
    {
        var token = TestContext.Current.CancellationToken;
        var collector = new EventCollector();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async IAsyncEnumerable<ChatResponseUpdate> Detached([EnumeratorCancellation] CancellationToken cancellation)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellation);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "late report");
        }

        using var client = new ScriptedChatClient((_, cancellation) => Detached(cancellation),
            (_, _) => StreamAsync("parent committed"));
        var options = new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        };
        var session = new AgentSession(client, options);
        var child = await session.SubagentHost.StartDetachedChildAsync(
            new AgentSubagentSpec { Input = "detached" }, options, [], token);
        try
        {
            await started.Task.WaitAsync(token);
            await using var run = await session.StartTurnAsync(AgentTurn.FromText("parent"), token);
            await ReadEventsAsync(run, token);
            await run.Completion.WaitAsync(token);
            Assert.Empty(session.GetRecentChildReports());
        }
        finally
        {
            release.TrySetResult();
        }
        await collector.Settled.Task.WaitAsync(token);
        var report = Assert.Single(session.GetRecentChildReports());
        Assert.Equal(child.RunId.Value, report.RunId);
        Assert.Equal("late report", report.Report);
        Assert.Single(session.GetTranscriptSnapshot().Turns);
    }

    [Fact(Timeout = 30_000)]
    public async Task DetachedChildRunsSessionScopedAndStaysAddressable()
    {
        var collector = new EventCollector();
        var session = new AgentSession(
            new ScriptedChatClient((_, _) => StreamAsync("detached report")),
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
            });
        var spawnerOptions = new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        };
        var handle = await session.SubagentHost.StartDetachedChildAsync(
            new AgentSubagentSpec { Input = "detached task" },
            spawnerOptions,
            [],
            TestContext.Current.CancellationToken);

        var result = await session.SubagentHost
            .WaitDetachedAsync(handle.RunId, Timeout.InfiniteTimeSpan, TestContext.Current.CancellationToken);
        Assert.Equal(AgentSubagentStatus.Completed, result.Status);
        Assert.Equal("detached report", result.Report);
        Assert.NotNull(session.SubagentHost.FindChild(handle.RunId));
        Assert.Single(session.SubagentHost.ListChildren());
        // Wait returns at the child's completion; the pump may still be draining the last
        // buffered events into the sink. The settled notification fires strictly after the
        // drain, so events are deterministic from here.
        await collector.Settled.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.NotEmpty(collector.Events);

        var cancelled = await session.SubagentHost
            .CancelDetachedAsync(handle.RunId, TestContext.Current.CancellationToken);
        Assert.Equal(AgentSubagentStatus.Completed, cancelled.Status);
    }

    [Fact(Timeout = 30_000)]
    public async Task DetachedChildrenAreCappedAndUnknownRunsFailTyped()
    {
        var session = new AgentSession(
            new ScriptedChatClient((_, _) => StreamAsync("done")),
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions { MaxDepth = 1, MaxDetachedChildren = 1, EventSink = new EventCollector() }
            });
        var spawnerOptions = new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, MaxDetachedChildren = 1, EventSink = new EventCollector() }
        };

        await session.SubagentHost.StartDetachedChildAsync(
            new AgentSubagentSpec { Input = "first" }, spawnerOptions, [], TestContext.Current.CancellationToken);

        var token = TestContext.Current.CancellationToken;

        var second = () => session.SubagentHost.StartDetachedChildAsync(
            new AgentSubagentSpec { Input = "second" }, spawnerOptions, [], token);
        Assert.Equal(nameof(AgentSubagentOptions.MaxDetachedChildren), (await Assert.ThrowsAnyAsync<AgentSubagentBudgetExceededException>(async () => { await second.Invoke(); })).LimitName);

        await Assert.ThrowsAnyAsync<AgentSubagentNotFoundException>(async () =>
        {
            await session.SubagentHost.WaitDetachedAsync(
                AgentRunId.Create(), TimeSpan.FromSeconds(1), CancellationToken.None);
        });
    }

    [Fact(Timeout = 30_000)]
    public async Task ActiveRunSpawnerResolvesDuringTheTurnAndJoinsItsChildren()
    {
        var collector = new EventCollector();
        var sessionRef = new SessionRef();
        AgentSubagentStatus orchestrationStatus = default;

        var orchestrateTool = CreateSpawnTool("orchestrate", async (_, token) =>
        {
            // Inside the tool call the session's run is in flight: the orchestration surface
            // resolves to the run-owned spawner, and the child it spawns is joined before the
            // turn commits.
            if (sessionRef.Session is not { } owner)
                return SpawnValue("no-session", null, null);
            var spawner = owner.TryCreateActiveRunSpawner();
            if (spawner is null)
                return SpawnValue("no-active-run", null, null);
            var handle = await spawner
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            var result = await handle.Completion.WaitAsync(token).ConfigureAwait(false);
            orchestrationStatus = result.Status;
            return SpawnValue(result.Status.ToString(), result.Report, null);
        });

        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("call", "orchestrate")),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        }, [orchestrateTool]);
        sessionRef.Session = session;

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(AgentSubagentStatus.Completed, orchestrationStatus);
        Assert.Equal("child report", events.OfType<AgentToolFinished>().Single().Result.GetProperty("value")
            .GetProperty("report").GetString());
        Assert.Null(session.TryCreateActiveRunSpawner());
    }

    [Fact(Timeout = 30_000)]
    public async Task SessionWideWaitAndCancelByIdCoverDetachedChildren()
    {
        var collector = new EventCollector();
        var session = new AgentSession(
            new ScriptedChatClient((_, _) => StreamAsync("detached report")),
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
            });
        var spawnerOptions = new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = collector }
        };

        var handle = await session.SubagentHost.StartDetachedChildAsync(
            new AgentSubagentSpec { Input = "detached task" },
            spawnerOptions,
            [],
            TestContext.Current.CancellationToken);

        var waited = await session.SubagentHost
            .WaitChildByIdAsync(handle.RunId, Timeout.InfiniteTimeSpan, TestContext.Current.CancellationToken);
        Assert.Equal(AgentSubagentStatus.Completed, waited.Status);
        Assert.Equal("detached report", waited.Report);

        var cancelled = await session.SubagentHost
            .CancelChildByIdAsync(handle.RunId, TestContext.Current.CancellationToken);
        Assert.Equal(AgentSubagentStatus.Completed, cancelled.Status);

        await Assert.ThrowsAnyAsync<AgentSubagentNotFoundException>(async () =>
        {
            await session.SubagentHost.WaitChildByIdAsync(
                AgentRunId.Create(), TimeSpan.FromSeconds(1), CancellationToken.None);
        });
    }

    [Fact(Timeout = 30_000)]
    public async Task NestedChildrenPinTheCapturedModelAndDetachedChildrenAcquireTheNewModel()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var collector = new EventCollector();
        var spawnTool = CreateSpawnTool("agent_spawn", async (arguments, token) =>
        {
            var nested = AgentToolContext.GetRequired(arguments).ParentRun is not null;
            var child = await AgentSubagentContext.GetRequired(arguments).StartChildAsync(
                new AgentSubagentSpec
                {
                    Input = nested ? "grandchild" : "child",
                    Instructions = nested ? "Grandchild task instruction" : "Child task instruction",
                    Tools = nested ? [] : ["agent_spawn"]
                }, token);
            var result = await child.Completion.WaitAsync(token);
            Assert.Equal(AgentSubagentStatus.Completed, result.Status);
            return SpawnValue("completed", result.Report, null);
        });
        using var captured = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("parent-spawn", "agent_spawn")),
            (_, _) => StreamAsync(ToolCallUpdate("child-spawn", "agent_spawn")),
            (_, _) => StreamAsync("grandchild report"),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("parent report"));
        using var latest = new ScriptedChatClient((_, _) => StreamAsync("detached report"));
        var childOptions = new AgentSubagentOptions { MaxDepth = 2, EventSink = collector };
        var options = new AgentSessionOptions
        {
            SystemPrompt = "Captured base",
            SystemInstructions = ["Top-level instruction"],
            OutputTarget = AgentOutputTarget.Human(true),
            Subagents = childOptions,
            ComposeInstructions = static (request, _) =>
            {
                List<string> sections = request.Tools.Any(tool => tool.Name == "agent_spawn")
                    ? request.TaskInstructions is { } task
                        ? [task, "Output instructions", "Spawn instructions"]
                        : ["Output instructions", "Spawn instructions"]
                    : request.TaskInstructions is { } childTask
                        ? [childTask, "Output instructions"]
                        : ["Output instructions"];
                if (request.OutputTarget is { } outputTarget) sections.Add(outputTarget.Instructions);
                return Task.FromResult<ImmutableArray<string>>([.. sections]);
            }
        };
        var capturedCapabilities = AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling | AgentModelCapabilities.ImageInput;
        var provider = new SwitchingProvider(new AgentRunProfile(captured, options, capabilities: capturedCapabilities, tools: [spawnTool]),
            new AgentRunProfile(latest, options with { SystemPrompt = "Latest base" }));
        var session = new AgentSession(provider);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("parent"), budget.Token);
        await ReadEventsAsync(run, budget.Token);
        await run.Completion.WaitAsync(budget.Token);

        Assert.Equal(1, provider.Acquisitions);
        Assert.Equal(1, provider.Releases);
        Assert.All(captured.Instructions, instructions => Assert.Equal("Captured base", instructions));
        Assert.Equal(["Top-level instruction", "Output instructions", "Spawn instructions", AgentOutputTarget.Human(true).Instructions], Sections(captured, 0));
        Assert.Equal(["Child task instruction", "Output instructions", "Spawn instructions", AgentOutputTarget.ParentModel(capturedCapabilities).Instructions], Sections(captured, 1));
        Assert.Equal(["Grandchild task instruction", "Output instructions", AgentOutputTarget.ParentModel(capturedCapabilities).Instructions], Sections(captured, 2));

        var detached = await session.SubagentHost.StartDetachedChildAsync(
            new AgentSubagentSpec { Input = "detached", Instructions = "Detached task instruction" },
            options, [], budget.Token);
        Assert.Equal("detached report", (await detached.Completion.WaitAsync(budget.Token)).Report);
        Assert.Equal(2, provider.Acquisitions);
        Assert.Equal(2, provider.Releases);
        Assert.Equal("Latest base", Assert.Single(latest.Instructions));
        Assert.Equal(["Detached task instruction", "Output instructions", AgentOutputTarget.Unattended.Instructions], Sections(latest, 0));

        static string[] Sections(ScriptedChatClient client, int index) =>
            client.Requests[index].Where(message => message.Role == ChatRole.System).Select(message => message.Text).ToArray();
    }

    private sealed class SwitchingProvider(AgentRunProfile first, AgentRunProfile later) : IAgentRunProfileProvider
    {
        internal int Acquisitions { get; private set; }
        internal int Releases { get; private set; }

        public Task<IAgentRunProfileLease> AcquireAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IAgentRunProfileLease>(new Lease(this, ++Acquisitions == 1 ? first : later));
        }

        private sealed class Lease(SwitchingProvider owner, AgentRunProfile profile) : IAgentRunProfileLease
        {
            public AgentRunProfile Profile { get; } = profile;

            public ValueTask DisposeAsync()
            {
                owner.Releases++;
                return ValueTask.CompletedTask;
            }
        }
    }

    private static AIFunction CreateSpawnTool(
        string name,
        Func<AIFunctionArguments, CancellationToken, Task<JsonElement?>> body)
    {
        ValueTask<JsonElement?> Invoke(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            return new ValueTask<JsonElement?>(body(arguments, cancellationToken));
        }

        return AIFunctionFactory.Create(
            (Func<AIFunctionArguments, CancellationToken, ValueTask<JsonElement?>>)Invoke,
            new AIFunctionFactoryOptions
            {
                Name = name,
                Description = $"Test spawn tool {name}.",
                SerializerOptions = AgentTestJsonContext.Default.Options,
                ExcludeResultSchema = true
            });
    }

    private static JsonElement SpawnValue(string status, string? report, string? failureType)
    {
        return JsonSerializer.SerializeToElement(
            new SpawnToolValue(status, report, failureType),
            SubagentTestJsonContext.Default.SpawnToolValue);
    }

    private static JsonElement SpawnPair(string statusA, string statusB, string? reportA, string? reportB)
    {
        return JsonSerializer.SerializeToElement(
            new SpawnPairValue(statusA, statusB, reportA, reportB),
            SubagentTestJsonContext.Default.SpawnPairValue);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WaitBothStartedAsync(
        ConcurrentQueue<TaskCompletionSource> startedSignals,
        TaskCompletionSource bothStarted,
        Func<int> countStarted,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!startedSignals.TryDequeue(out var started))
            throw new InvalidOperationException("The test scripted more child requests than children.");
        started.TrySetResult();
        if (countStarted() == 2)
            bothStarted.TrySetResult();
        await bothStarted.Task.WaitAsync(cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, "overlap report");
    }

    private static async Task<List<AgentEvent>> ReadEventsAsync(IAgentRun run, CancellationToken cancellationToken)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in run.Events.WithCancellation(cancellationToken))
            events.Add(agentEvent);
        return events;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(ChatResponseUpdate update)
    {
        await Task.Yield();
        yield return update;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamTextsAsync(int count)
    {
        for (var index = 0; index < count; index++)
        {
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, $"t{index}");
        }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamUntilCanceledAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var index = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatResponseUpdate(ChatRole.Assistant, $"c{index++}");
            await Task.Yield();
        }
        // The stream ends only when the test cancels it.
        // ReSharper disable once IteratorNeverReturns
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WaitAfterTextAsync(
        string text,
        TaskCompletionSource waiting,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
        waiting.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WaitWithoutOutputAsync(
        TaskCompletionSource waiting,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        waiting.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        yield break;
    }

    private static ChatResponseUpdate ToolCallUpdate(
        string callId,
        string name,
        params (string Name, object? Value)[] arguments)
    {
        return new ChatResponseUpdate(
            ChatRole.Assistant,
            [
                new FunctionCallContent(
                    callId,
                    name,
                    arguments.ToDictionary(static argument => argument.Name, static argument => argument.Value))
            ]);
    }

    private sealed class EventCollector : IAgentSubagentEventSink, IAgentSubagentLifecycleSink
    {
        private readonly Lock _gate = new();

        public List<(AgentSessionId SessionId, AgentEvent Event)> Events { get; } = [];

        public int FailAfter { get; init; } = int.MaxValue;

        /// <summary>Completes when a child's settled notification fires — the pump emits it
        /// strictly after the child's event stream drained, so awaiting it makes buffered
        /// event assertions deterministic.</summary>
        public TaskCompletionSource Settled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnSubagentStartedAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentRunId childRunId,
            CancellationToken cancellationToken)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask OnSubagentEventAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentEvent agentEvent,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Events.Add((childSessionId, agentEvent));
                if (Events.Count >= FailAfter)
                    throw new InvalidOperationException("The test sink failed on purpose.");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnSubagentSettledAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentRunId childRunId,
            AgentSubagentStatus status,
            CancellationToken cancellationToken)
        {
            Settled.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SessionRef
    {
        public AgentSession? Session { get; set; }
    }

    private sealed class OriginRecordingSink : IAgentSubagentEventSink, IAgentSubagentLifecycleSink
    {
        private readonly Lock _gate = new();

        public List<(string Kind, AgentSessionId OwnerSessionId, AgentRunId? OwnerRunId,
            AgentSessionId ChildSessionId, AgentRunId ChildRunId)> Notifications
        { get; } = [];

        public TaskCompletionSource Settled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask OnSubagentStartedAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentRunId childRunId,
            CancellationToken cancellationToken)
        {
            Record("started", ownerSessionId, ownerRunId, childSessionId, childRunId);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnSubagentEventAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentEvent agentEvent,
            CancellationToken cancellationToken)
        {
            Record("event", ownerSessionId, ownerRunId, childSessionId, agentEvent.RunId);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnSubagentSettledAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentRunId childRunId,
            AgentSubagentStatus status,
            CancellationToken cancellationToken)
        {
            Record("settled", ownerSessionId, ownerRunId, childSessionId, childRunId);
            Settled.TrySetResult();
            return ValueTask.CompletedTask;
        }

        private void Record(string kind, AgentSessionId ownerSessionId, AgentRunId? ownerRunId,
            AgentSessionId childSessionId, AgentRunId childRunId)
        {
            lock (_gate)
            {
                Notifications.Add((kind, ownerSessionId, ownerRunId, childSessionId, childRunId));
            }
        }
    }

    private sealed class OrderedLifecycleSink : IAgentSubagentEventSink, IAgentSubagentLifecycleSink
    {
        private readonly Lock _gate = new();

        public List<string> Order { get; } = [];

        public AgentSubagentStatus SettledStatus { get; private set; }

        public TaskCompletionSource Settled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private bool _seenEvent;

        public ValueTask OnSubagentStartedAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentRunId childRunId,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Order.Add("started");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnSubagentEventAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentEvent agentEvent,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (!_seenEvent)
                {
                    _seenEvent = true;
                    Order.Add("event");
                }
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask OnSubagentSettledAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentRunId childRunId,
            AgentSubagentStatus status,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                Order.Add("settled");
                SettledStatus = status;
                Settled.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }
    }
}

internal sealed record SpawnToolValue(string Status, string? Report, string? FailureType);

internal sealed record SpawnPairValue(string StatusA, string StatusB, string? ReportA, string? ReportB);

[JsonSerializable(typeof(SpawnToolValue))]
[JsonSerializable(typeof(SpawnPairValue))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class SubagentTestJsonContext : JsonSerializerContext;
