using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Frontend;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

/// <summary>Subagent frames on the session events stream (ADR 0030 phase 2b): a spawned
/// child's activity and lifecycle frames flow on the parent run's stream under the child's
/// own runId, replay best-effort, and the run cancel endpoint resolves live children.</summary>
public sealed class SubagentFrontendFramesTests
{
    [Fact(Timeout = 30_000)]
    public async Task ChildFramesFlowOnTheParentStreamUnderTheChildRunId()
    {
        await using var harness = CreateHarness(postToolParentResponse: "done", useTaskWait: true);

        var accepted = await harness.Service.StartTurnAsync(
            harness.Manager.Id.ToString(), "Spawn", TestContext.Current.CancellationToken);
        // Child display frames are observed only after the frontend has attached its stream.
        harness.ParentReady.TrySetResult();
        var handle = await harness.HandleSource.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (!harness.Service.TryGetRun(accepted.RunId, out var stream) || stream is null)
            throw new InvalidOperationException("The submitted run left no retained stream.");
        // Settled, not Completion: the run's completion task settles while the pump may
        // still be draining the last buffered events into the replay; Settled completes
        // strictly after the terminal frames are published, so the snapshot below is whole.
        await stream.Settled.WaitAsync(TestContext.Current.CancellationToken);

        // The child frames ride the parent stream through a display tap whose publishes
        // are synchronous on the child's pump: OnSubagentStartedAsync publishes the
        // child run.started before the spawn tool returns. The in-turn wait joins the
        // child pump before the parent finishes, so the parent's settlement is the strict
        // successor proving every child frame was offered. Assert synchronously on that
        // settled snapshot.
        // Subscribing after the run completed returns the whole replay as the snapshot.
        var (initialList, _) = stream.Subscribe(0);
        var initial = initialList.ToList();

        var parentRunId = accepted.RunId;
        var childRunId = handle.RunId.Value.ToString("N");

        Assert.Contains(initial, frame => frame.Type == "run.started" && frame.RunId == parentRunId);
        Assert.Contains(initial, frame => frame.Type == "tool.finished" && frame.RunId == parentRunId);
        Assert.Contains(initial, frame => frame.Type == "run.started" && frame.RunId == childRunId);
        Assert.Contains(initial, frame => frame.Type == "text.delta" && frame.RunId == childRunId);
        Assert.Contains(initial, frame => frame.Type == "run.completed" && frame.RunId == childRunId);
        Assert.Contains(initial, frame => frame.Type == "run.completed" && frame.RunId == parentRunId);

        // The child settled before the parent committed (join-before-complete), and the
        // wire order reflects it.
        Assert.True(initial.FindIndex(frame => frame.Type == "run.completed" && frame.RunId == childRunId) < initial.FindIndex(frame => frame.Type == "run.completed" && frame.RunId == parentRunId));

        // A resuming subscriber with a past-the-end cursor receives the child's frames
        // (best-effort replay) plus the parent's terminal frames, but no parent sequenced
        // frames behind its cursor.
        var (resumedList, _) = stream.Subscribe(long.MaxValue);
        var resumed = resumedList.ToList();
        Assert.Contains(resumed, frame => frame.RunId == childRunId && frame.Type == "run.started");
        Assert.Contains(resumed, frame => frame.Type == "run.completed" && frame.RunId == parentRunId);
        Assert.DoesNotContain(resumed, frame => frame.Type == "text.delta" && frame.RunId == parentRunId);
    }

    [Fact(Timeout = 30_000)]
    public async Task RunCancelResolvesALiveSubagentChild()
    {
        var childStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The parent's post-tool response hangs until the test releases it, ensuring
        // CancelRunAsync operates on a live child (the parent run is still in-flight).
        var parentReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = CreateHarness(
            postToolParentResponse: "done",
            childResponse: (_, token) => ChildHangAsync(childStarted, token),
            parentRelease: parentReleased.Task);

        var accepted = await harness.Service.StartTurnAsync(
            harness.Manager.Id.ToString(), "Spawn", TestContext.Current.CancellationToken);
        // Child display frames are observed only after the frontend has attached its stream.
        harness.ParentReady.TrySetResult();
        try
        {
            var handle = await harness.HandleSource.Task.WaitAsync(TestContext.Current.CancellationToken);
            await childStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            if (!harness.Service.TryGetRun(accepted.RunId, out var stream) || stream is null)
                throw new InvalidOperationException("The submitted run left no retained stream.");

            // Cancel the child while the parent run is still in-flight (the parent model is
            // parked on parentReleased). The child settles as cancelled; the parent tool call
            // sees the cancellation and the model finishes normally.
            await harness.Service.CancelRunAsync(handle.RunId.Value.ToString("N"), TestContext.Current.CancellationToken);

            var result = await handle.Completion.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(AgentSubagentStatus.Cancelled, result.Status);

            // Release the parent; it returns "done" and the run completes normally.
            parentReleased.TrySetResult();
            await stream.Settled.WaitAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            parentReleased.TrySetResult();
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ConcurrentSessionsReceiveOnlyTheirOwnChildFrames()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;

        var buffer = new SubagentEventBuffer();
        var client = new SessionRoutingChatClient();

        async ValueTask<JsonElement> SpawnAsync(AIFunctionArguments arguments, CancellationToken spawnToken)
        {
            var input = arguments.TryGetValue("input", out var raw) && raw is string text ? text : "child task";
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = input, Tools = [] }, spawnToken)
                .ConfigureAwait(false);
            if (input.StartsWith("child-a", StringComparison.Ordinal))
                client.ChildAStarted.TrySetResult(handle);
            else
                client.ChildBStarted.TrySetResult(handle);
            return JsonSerializer.SerializeToElement(new SpawnValue("started"),
                SubagentFrameJsonContext.Default.SpawnValue);
        }

        await using var manager = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions(),
                tools: [CreateSpawnTool("agent_spawn", SpawnAsync)])),
            familiesRoot: null,
            storeFactory: null,
            NullLogger<MaieuticsAgentSessionManager>.Instance,
            subagents: new AgentSubagentOptions { MaxDepth = 1, EventSink = buffer });
        var service = new FrontendSessionService(
            manager,
            new MaieuticsCommandExecutor(manager, null, null, null, null),
            new FrontendDenoReplPresentationRouter(),
            NullLogger<FrontendSessionService>.Instance,
            subagentEvents: buffer);
        var sessionA = manager.Id;
        var sessionB = manager.StartNew();

        var acceptedA = await service.StartTurnAsync(sessionA.ToString(), "parent-a", token);
        var streamA = RetainedStream(service, acceptedA.RunId);
        var (_, channelA) = streamA.Subscribe(0);
        // The run's model request waits for its stream, so no child frame predates the tap.
        client.SpawnA.TrySetResult();

        var handleA = await client.ChildAStarted.Task.WaitAsync(token);
        var childARunId = handleA.RunId.Value.ToString("N");
        await ReadUntilAsync(channelA.Reader,
            frame => frame.Type == "text.delta" && frame.RunId == childARunId, token);
        Assert.True(buffer.TryGetParentSession(handleA.RunId, out var childAOwner));
        Assert.Equal(sessionA, childAOwner);

        var acceptedB = await service.StartTurnAsync(sessionB.ToString(), "parent-b", token);
        var streamB = RetainedStream(service, acceptedB.RunId);
        var (_, channelB) = streamB.Subscribe(0);
        client.SpawnB.TrySetResult();

        var handleB = await client.ChildBStarted.Task.WaitAsync(token);
        var childBRunId = handleB.RunId.Value.ToString("N");
        await ReadUntilAsync(channelB.Reader,
            frame => frame.Type == "text.delta" && frame.RunId == childBRunId, token);

        // Session B attached its stream most recently; child A's remaining frames must still
        // reach session A's stream and never session B's.
        client.ChildGateA.TrySetResult();
        await ReadUntilAsync(channelA.Reader,
            frame => frame.Type == "run.completed" && frame.RunId == childARunId, token);
        Assert.False(buffer.TryGetParentSession(handleA.RunId, out _));

        var (replayA, _) = streamA.Subscribe(0);
        var (replayB, _) = streamB.Subscribe(0);
        Assert.Contains(replayA, frame => frame.RunId == childARunId);
        Assert.DoesNotContain(replayB, frame => frame.RunId == childARunId);
        Assert.Contains(replayB, frame => frame.RunId == childBRunId);
        Assert.DoesNotContain(replayA, frame => frame.RunId == childBRunId);

        client.ReleaseParentA.TrySetResult();
        client.ReleaseParentB.TrySetResult();
        await streamA.Settled.WaitAsync(token);
        await streamB.Settled.WaitAsync(token);

        // Both attachments were released by their own settlement: no cross-run routing entry
        // outlives the streams it pointed at.
        Assert.Equal(0, buffer.AttachedStreamCount);
        Assert.Equal(2, buffer.SettledNotifications);
    }

    private static FrontendRunStream RetainedStream(FrontendSessionService service, string runId)
    {
        return service.TryGetRun(runId, out var stream) && stream is not null
            ? stream
            : throw new InvalidOperationException("The submitted run left no retained stream.");
    }

    private static async Task ReadUntilAsync(
        ChannelReader<FrontendEventFrame> reader,
        Func<FrontendEventFrame, bool> terminal,
        CancellationToken cancellationToken)
    {
        while (!terminal(await reader.ReadAsync(cancellationToken).ConfigureAwait(false))) { }
    }

    private static Harness CreateHarness(
        string postToolParentResponse,
        Func<IReadOnlyList<ChatMessage>, CancellationToken, IAsyncEnumerable<ChatResponseUpdate>>? childResponse = null,
        bool useTaskWait = false,
        Task? parentRelease = null)
    {
        var buffer = new SubagentEventBuffer();
        var handleSource = new TaskCompletionSource<IAgentSubagentHandle>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var taskWaitCalls = 0;
        var parentReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async ValueTask<JsonElement> SpawnAsync(AIFunctionArguments arguments, CancellationToken token)
        {
            var handle = await AgentSubagentContext.GetRequired(arguments)
                .StartChildAsync(new AgentSubagentSpec { Input = "child task" }, token)
                .ConfigureAwait(false);
            handleSource.TrySetResult(handle);
            return JsonSerializer.SerializeToElement(
                new SpawnValue("started"),
                SubagentFrameJsonContext.Default.SpawnValue);
        }

        async ValueTask<JsonElement> ProbeWaitAsync(AIFunctionArguments arguments, CancellationToken token)
        {
            var handle = await handleSource.Task.WaitAsync(token).ConfigureAwait(false);
            var result = await AgentSubagentContext.GetRequired(arguments)
                .WaitChildAsync(handle.RunId, Timeout.InfiniteTimeSpan, token)
                .ConfigureAwait(false);
            return JsonSerializer.SerializeToElement(
                new SpawnValue(result.Status.ToString()),
                SubagentFrameJsonContext.Default.SpawnValue);
        }

        var probeWait = CreateSpawnTool("agent_probe_wait", ProbeWaitAsync);

        IAsyncEnumerable<ChatResponseUpdate> Route(IReadOnlyList<ChatMessage> messages, CancellationToken token)
        {
            if (!messages.Any(message =>
                    message.Contents.Any(content => content is FunctionResultContent)))
                return childResponse is not null
                    ? childResponse(messages, token)
                    : StreamAsync("child report");

            // The first post-tool request continues the scripted flow; with useTaskWait the
            // parent waits on the child in-turn, so the child settles before the turn ends
            // and join-before-complete never cancels a still-running child.
            if (Interlocked.Increment(ref taskWaitCalls) == 1 && useTaskWait)
                return StreamAsync(ToolCallUpdate("wait", "agent_probe_wait"));

            // When parentRelease is set, park the parent model so CancelRunAsync can run
            // while the parent run is still in-flight (the child is still alive).
            if (parentRelease is not null)
                return WaitAndStreamAsync(parentRelease, postToolParentResponse);

            return StreamAsync(postToolParentResponse);
        }

        var spawnTool = CreateSpawnTool("agent_spawn", SpawnAsync);
        var tools = useTaskWait ? new[] { spawnTool, probeWait } : new[] { spawnTool };

        var client = new ScriptedChatClient(
            (_, token) => SpawnAfterStreamAttachedAsync(parentReady.Task, token),
            Route,
            Route,
            Route);
        var manager = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions(),
                tools: tools)),
            familiesRoot: null,
            storeFactory: null,
            NullLogger<MaieuticsAgentSessionManager>.Instance,
            subagents: new AgentSubagentOptions { MaxDepth = 1, EventSink = buffer });
        var service = new FrontendSessionService(
            manager,
            new MaieuticsCommandExecutor(manager, null, null, null, null),
            new FrontendDenoReplPresentationRouter(),
            NullLogger<FrontendSessionService>.Instance,
            subagentEvents: buffer);
        return new Harness(manager, service, handleSource, parentReady);
    }

    private sealed class Harness(
        MaieuticsAgentSessionManager manager,
        FrontendSessionService service,
        TaskCompletionSource<IAgentSubagentHandle> handleSource,
        TaskCompletionSource parentReady) : IAsyncDisposable
    {
        internal MaieuticsAgentSessionManager Manager { get; } = manager;

        internal FrontendSessionService Service { get; } = service;

        internal TaskCompletionSource<IAgentSubagentHandle> HandleSource { get; } = handleSource;

        internal TaskCompletionSource ParentReady { get; } = parentReady;

        public ValueTask DisposeAsync() => Manager.DisposeAsync();
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> SpawnAfterStreamAttachedAsync(
        Task attached,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await attached.WaitAsync(cancellationToken);
        yield return ToolCallUpdate("spawn", "agent_spawn", ("input", "child task"));
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ChildHangAsync(
        TaskCompletionSource started,
        [EnumeratorCancellation]
        CancellationToken cancellationToken)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        yield break;
    }

    private static AIFunction CreateSpawnTool(
        string name,
        Func<AIFunctionArguments, CancellationToken, ValueTask<JsonElement>> body)
    {
        ValueTask<JsonElement> Invoke(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            return body(arguments, cancellationToken);
        }

        return AIFunctionFactory.Create(
            (Func<AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)Invoke,
            new AIFunctionFactoryOptions
            {
                Name = name,
                Description = $"Test spawn tool {name}.",
                SerializerOptions = SubagentFrameJsonContext.Default.Options,
                ExcludeResultSchema = true
            });
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(ChatResponseUpdate update)
    {
        await Task.Yield();
        yield return update;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> WaitAndStreamAsync(
        Task release, string text)
    {
        await release;
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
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

}

/// <summary>A deterministic model double that routes by the submitted task: each parent
/// session parks until its stream exists, each child parks between two text deltas so the test
/// can overlap the two sessions' children by signal.</summary>
internal sealed class SessionRoutingChatClient : IChatClient
{
    internal TaskCompletionSource SpawnA { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource SpawnB { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ChildGateA { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReleaseParentA { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReleaseParentB { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource<IAgentSubagentHandle> ChildAStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal TaskCompletionSource<IAgentSubagentHandle> ChildBStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        return Task.FromException<ChatResponse>(new NotSupportedException());
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = messages.ToArray();
        var task = request.LastOrDefault(message => message.Role == ChatRole.User)?.Text;
        return task switch
        {
            "parent-a" => ParentAsync("a", SpawnA.Task, ReleaseParentA.Task, request, cancellationToken),
            "parent-b" => ParentAsync("b", SpawnB.Task, ReleaseParentB.Task, request, cancellationToken),
            "child-a task" => ChildAsync("child-a-1", ChildGateA.Task, "child-a-2", cancellationToken),
            "child-b task" => ChildAsync("child-b-1", Task.CompletedTask, "child-b-2", cancellationToken),
            _ => throw new InvalidOperationException($"The routing test received an unexpected task '{task}'.")
        };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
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

    private static async IAsyncEnumerable<ChatResponseUpdate> ParentAsync(
        string id,
        Task spawnGate,
        Task release,
        IReadOnlyList<ChatMessage> request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!request.SelectMany(message => message.Contents).Any(content => content is FunctionResultContent))
        {
            await spawnGate.WaitAsync(cancellationToken);
            yield return ToolCallUpdate($"spawn-{id}", "agent_spawn", ("input", $"child-{id} task"));
            yield break;
        }

        await release.WaitAsync(cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, $"parent {id} done");
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> ChildAsync(
        string first,
        Task gate,
        string second,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, first);
        await gate.WaitAsync(cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, second);
    }
}

internal sealed record SpawnValue(string Status);

[JsonSerializable(typeof(SpawnValue))]
[JsonSerializable(typeof(JsonElement?))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class SubagentFrameJsonContext : JsonSerializerContext;
