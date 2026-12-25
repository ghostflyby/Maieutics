using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Permissions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

/// <summary>The model-facing subagent tools end to end: agent_spawn through a real Agent run,
/// then the task plane addressing the spawned child by its URI — wait, read, ownership, and
/// idempotent cancel (ADR 0030 phase 2a).</summary>
public sealed class AgentSubagentFunctionsTests
{
    [Fact(Timeout = 30_000)]
    public async Task SpawnHandleWaitLoopReturnsTheChildReportThroughTheTaskPlane()
    {
        var harness = CreateHarness();
        var session = harness.Session;

        var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        // The in-turn loop: agent_spawn(wait=false) returned the handle, task_wait addressed
        // the child through its task:// URI while the parent run was still live.
        var finishes = events.OfType<AgentToolFinished>().ToList();
        Assert.Equal(2, finishes.Count());
        var spawnValue = finishes[0].Result.GetProperty("value");
        var taskUri = spawnValue.GetProperty("taskUri").GetString();
        Assert.StartsWith("task://agent/", taskUri ?? throw new InvalidOperationException("the assertion subject is null"));
        Assert.False(string.IsNullOrWhiteSpace(spawnValue.GetProperty("runId").GetString()));
        Assert.Equal("ok", finishes[1].Result.GetProperty("status").GetString());
        var waitValue = finishes[1].Result.GetProperty("value");
        Assert.Equal(taskUri, waitValue.GetProperty("taskUri").GetString());
        Assert.Equal("settled", waitValue.GetProperty("outcome").GetString());
        Assert.False(waitValue.GetProperty("requestsPending").GetBoolean());
        var terminal = waitValue.GetProperty("terminal");
        Assert.Equal("complete", terminal.GetProperty("status").GetString());
        Assert.Equal("agent", terminal.GetProperty("kind").GetString());
        Assert.Equal("child report", terminal.GetProperty("report").GetString());
        // The scripted provider reports no usage, so the snapshot carries "usage": null.
        Assert.True(terminal.TryGetProperty("usage", out var usage));
        Assert.Equal(JsonValueKind.Null, usage.ValueKind);

        var item = Assert.Single(harness.Buffer.KnownChildren);
        Assert.NotEmpty(harness.Buffer.Read(item));
        Assert.Empty(session.SubagentHost.ListChildren());

        var token = TestContext.Current.CancellationToken;
        var retained = await harness.Provider.WaitTaskAsync(taskUri, TimeSpan.FromSeconds(1), token);
        Assert.True(retained.Historical);
        Assert.Equal("complete", retained.Status);
        Assert.Equal("child report", retained.Agent?.Report);
        Assert.Equal(retained, await harness.Provider.ReadSnapshotAsync(taskUri, token));
        Assert.Equal(retained, await harness.Provider.CancelTaskAsync(taskUri, session.Id, token));
        var denied = await Assert.ThrowsAsync<ResourceException>(() =>
            harness.Provider.CancelTaskAsync(taskUri, AgentSessionId.Create(), token).AsTask());
        Assert.Equal("task_forbidden", denied.Code);
    }

    [Fact(Timeout = 30_000)]
    public async Task SpawnRegistersTheChildScopeWithThePermissionRegistry()
    {
        var buffer = new SubagentEventBuffer();
        var reference = new SessionRef();
        var overrides = new PermissionOverrideRegistry();
        var source = new AgentTaskResourceSource(
            sessionId => reference.Session is { } live && live.Id == sessionId ? live : null,
            () => reference.Session is { } live ? [live.Id] : []);
        var provider = new TaskResourceProvider([source]);
        // The REAL agent_spawn adapter: the child-scope registration lives inside it, so the
        // session must run the adapter, not a test-local stand-in.
        var functions = CreateSubagentFunctions(provider, overrides);
        var parentLayer = new PermissionLayer
        {
            Kinds = new Dictionary<PermissionKind, PermissionKindRules>
            {
                [PermissionKind.Read] = new PermissionKindRules { Deny = ["/secret"] }
            }
        };
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("spawn", "agent_spawn", ("input", "child task"))),
            (_, _) => StreamAsync("done"),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = buffer }
            },
            functions.Functions);
        reference.Session = session;
        overrides.Set(session.Id, parentLayer);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        // The real agent_spawn adapter registered the child scope under the calling session
        // (ADR 0030 decision 3), so the child resolves through the parent's override.
        var item = Assert.Single(overrides.ChildScopes);
        Assert.Equal(session.Id, item.Parent);
        Assert.Same(parentLayer, overrides.TryGet(overrides.ChildScopes[0].Child));
    }

    [Fact(Timeout = 30_000)]
    public async Task ManagerConfigurationDecoratesLeasesWithTheSpawnContext()
    {
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("probe", "subagent_probe")),
            (_, _) => StreamAsync("done"));
        using var manager = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions(),
                tools: [CreateProbeTool()])),
            familiesRoot: null,
            storeFactory: null,
            NullLogger<MaieuticsAgentSessionManager>.Instance,
            subagents: new AgentSubagentOptions
            {
                MaxDepth = 1,
                MaxChildrenPerTurn = 2,
                EventSink = new SubagentEventBuffer()
            });

        var session = manager.Resolve(manager.Id);
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Probe"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        // The probe tool reports whether the spawn context was attached to its arguments.
        Assert.Equal("attached", events.OfType<AgentToolFinished>().Single().Result.GetProperty("value")
            .GetProperty("status").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task AgentSpawnProfileCombinesInstructionsAndNarrowsTools()
    {
        var registry = SubagentProfileTestSupport.CreateRegistry(
            new SubagentProfileOverride(
                "wide",
                Enabled: true,
                Description: "Wide role.",
                Instructions: "PROFILE INSTRUCTIONS",
                Tools: ["keep"],
                ExcludeTools: null,
                MaxTurnDurationSeconds: 60,
                MaxDepth: 1));
        var provider = new TaskResourceProvider([new AgentTaskResourceSource(_ => null, () => [])]);
        var functions = CreateSubagentFunctions(provider, profiles: registry);
        var keep = AIFunctionFactory.Create(
            (string input) => input, new AIFunctionFactoryOptions { Name = "keep" });
        var drop = AIFunctionFactory.Create(
            (string input) => input, new AIFunctionFactoryOptions { Name = "drop" });
        var buffer = new SubagentEventBuffer();
        using var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("spawn", "agent_spawn",
                ("input", "child task"), ("instructions", "CALLER INSTRUCTIONS"), ("profile", "wide"))),
            (_, _) => StreamAsync("child report"),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions { MaxDepth = 2, EventSink = buffer }
            },
            [.. functions.Functions, keep, drop]);

        await using var run = await session.StartTurnAsync(
            AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("child report",
            finished.Result.GetProperty("value").GetProperty("terminal").GetProperty("report").GetString());
        var childText = string.Join("\n", client.Requests[1]
            .SelectMany(static message => message.Contents)
            .OfType<TextContent>()
            .Select(static content => content.Text));
        Assert.Contains("PROFILE INSTRUCTIONS", childText);
        Assert.Contains("CALLER INSTRUCTIONS", childText);
        var childTools = (client.Options[1]?.Tools ?? [])
            .OfType<AIFunction>()
            .Select(static function => function.Name)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["keep"], childTools);
    }

    [Theory(Timeout = 30_000)]
    [InlineData("missing")]
    [InlineData("disabled")]
    public async Task AgentSpawnUnknownOrDisabledProfileIsRejected(string profile)
    {
        var registry = SubagentProfileTestSupport.CreateRegistry(
            new SubagentProfileOverride(
                "disabled",
                Enabled: false,
                Description: "Disabled role.",
                Instructions: "DISABLED INSTRUCTIONS",
                Tools: null,
                ExcludeTools: null,
                MaxTurnDurationSeconds: 60,
                MaxDepth: 1));
        var provider = new TaskResourceProvider([new AgentTaskResourceSource(_ => null, () => [])]);
        var functions = CreateSubagentFunctions(provider, profiles: registry);
        using var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("spawn", "agent_spawn",
                ("input", "child task"), ("profile", profile))),
            (_, _) => StreamAsync("done"));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions
                {
                    MaxDepth = 1,
                    EventSink = new SubagentEventBuffer()
                }
            },
            functions.Functions);

        await using var run = await session.StartTurnAsync(
            AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var failed = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("agent_spawn_invalid_arguments",
            failed.Result.GetProperty("code").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task AgentSpawnProfileCannotExpandTheParentDepthCeiling()
    {
        var registry = SubagentProfileTestSupport.CreateRegistry(
            new SubagentProfileOverride(
                "deep",
                Enabled: true,
                Description: "Deep role.",
                Instructions: "DEEP INSTRUCTIONS",
                Tools: ["spawner_probe"],
                ExcludeTools: null,
                MaxTurnDurationSeconds: 60,
                MaxDepth: 8));
        var provider = new TaskResourceProvider([new AgentTaskResourceSource(_ => null, () => [])]);
        var functions = CreateSubagentFunctions(provider, profiles: registry);
        ValueTask<JsonElement> Probe(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            var attached = arguments.Context?.ContainsKey(typeof(IAgentSubagentSpawner)) == true;
            return ValueTask.FromResult(JsonSerializer.SerializeToElement(attached ? "attached" : "missing"));
        }

        var probe = AIFunctionFactory.Create(
            (Func<AIFunctionArguments, CancellationToken, ValueTask<JsonElement>>)Probe,
            new AIFunctionFactoryOptions
            {
                Name = "spawner_probe",
                Description = "Reports whether a spawner is attached.",
                ExcludeResultSchema = true
            });
        using var client = new ScriptedChatClient(Route, Route, Route, Route);
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions
                {
                    MaxDepth = 1,
                    EventSink = new SubagentEventBuffer()
                }
            },
            [.. functions.Functions, probe]);

        await using var run = await session.StartTurnAsync(
            AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        var report = finished.Result.GetProperty("value").GetProperty("terminal").GetProperty("report").GetString();
        Assert.Contains("missing", report);
        Assert.Equal(4, client.Requests.Count);

        IAsyncEnumerable<ChatResponseUpdate> Route(
            IReadOnlyList<ChatMessage> messages,
            CancellationToken cancellationToken)
        {
            var user = messages.LastOrDefault(static message => message.Role == ChatRole.User)?.Text;
            var result = messages.SelectMany(static message => message.Contents)
                .OfType<FunctionResultContent>()
                .LastOrDefault();
            if (user == "Spawn")
                return result is null
                    ? StreamAsync(ToolCallUpdate("parent-spawn", "agent_spawn",
                        ("input", "child"), ("profile", "deep")))
                    : StreamAsync("done");
            return result is null
                ? StreamAsync(ToolCallUpdate("probe", "spawner_probe"))
                : StreamAsync("child report " + result.Result);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task AgentSpawnProfileCannotExpandTheHostChildDurationBudget()
    {
        var registry = SubagentProfileTestSupport.CreateRegistry(
            new SubagentProfileOverride(
                "long",
                Enabled: true,
                Description: "Long role.",
                Instructions: "LONG INSTRUCTIONS",
                Tools: null,
                ExcludeTools: null,
                MaxTurnDurationSeconds: 3_600,
                MaxDepth: 1));
        var provider = new TaskResourceProvider([new AgentTaskResourceSource(_ => null, () => [])]);
        var functions = CreateSubagentFunctions(provider, profiles: registry);
        var childEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new ScriptedChatClient(Route, Route, Route);
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions
                {
                    MaxDepth = 1,
                    MaxChildTurnDuration = TimeSpan.FromSeconds(2),
                    EventSink = new SubagentEventBuffer()
                }
            },
            functions.Functions);

        await using var run = await session.StartTurnAsync(
            AgentTurn.FromText("Spawn"), TestContext.Current.CancellationToken);
        var eventsTask = ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await childEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var events = await eventsTask;

        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("fail",
            finished.Result.GetProperty("value").GetProperty("terminal").GetProperty("status").GetString());

        IAsyncEnumerable<ChatResponseUpdate> Route(
            IReadOnlyList<ChatMessage> messages,
            CancellationToken cancellationToken)
        {
            var user = messages.LastOrDefault(static message => message.Role == ChatRole.User)?.Text;
            if (messages.Any(static message =>
                    message.Contents.Any(static content => content is FunctionResultContent)))
                return StreamAsync("done");
            if (user == "Spawn")
                return StreamAsync(ToolCallUpdate("spawn", "agent_spawn",
                    ("input", "child"), ("profile", "long")));
            childEntered.TrySetResult();
            return WaitAsync(cancellationToken);
        }

        static async IAsyncEnumerable<ChatResponseUpdate> WaitAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task BlockingSpawnReturnsToTheParentForAnAnswerAndResumesTheSameChild()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var buffer = new SubagentEventBuffer();
        var registry = new AgentRequestRegistry(TimeProvider.System);
        var source = new AgentTaskResourceSource(_ => null, () => []);
        var functions = CreateSubagentFunctions(new TaskResourceProvider([source]), requests: registry);
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"answer":{"type":"string"}},"required":["answer"]}
            """);
        using var answer = JsonDocument.Parse("""{"answer":"Ada"}""");
        var requestSchema = schema.RootElement.Clone();
        var responseValue = answer.RootElement.Clone();
        var client = new ScriptedChatClient(Route, Route, Route, Route, Route, Route, Route, Route);
        var session = new AgentSession(client, new AgentSessionOptions
        {
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = buffer },
            InteractionTools = new AgentRequestFunctions(registry, humanRequests: false).Tools
        }, [.. functions.Functions, CreateProbeTool()]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("parent"), budget.Token);
        var events = await ReadEventsAsync(run, budget.Token);
        var result = await run.Completion.WaitAsync(budget.Token);
        Assert.Equal("parent done", Assert.Single(result.AssistantMessage.Contents.OfType<TextContent>()).Text);
        var toolResults = events.OfType<AgentToolFinished>().Select(item => item.Result).ToArray();
        Assert.Equal("woken", toolResults[0].GetProperty("value").GetProperty("outcome").GetString());
        Assert.Equal("tool_deferred_for_request", toolResults[1].GetProperty("code").GetString());
        var terminal = toolResults[^1].GetProperty("value").GetProperty("terminal");
        Assert.Equal("child got Ada", terminal.GetProperty("report").GetString());
        Assert.Single(buffer.KnownChildren);

        IAsyncEnumerable<ChatResponseUpdate> Route(IReadOnlyList<ChatMessage> messages, CancellationToken _)
        {
            var user = messages.Last(message => message.Role == ChatRole.User).Text;
            var results = messages.SelectMany(message => message.Contents).OfType<FunctionResultContent>()
                .ToDictionary(item => item.CallId, item => Assert.IsType<JsonElement>(item.Result));
            JsonElement Value(string id) => results[id].GetProperty("value");

            if (user == "child")
            {
                if (results.Count == 0)
                    return StreamAsync(ToolCallUpdate("ask", "request_input",
                        ("prompt", "What name?"), ("schema", requestSchema)));
                Assert.Equal("Ada", Value("ask").GetProperty("value").GetProperty("answer").GetString());
                return StreamAsync("child got Ada");
            }

            if (results.Count == 0)
                return StreamAsync(new ChatResponseUpdate(ChatRole.Assistant,
                [
                    new FunctionCallContent("spawn", "agent_spawn", new Dictionary<string, object?> { ["input"] = "child" }),
                    new FunctionCallContent("defer", "subagent_probe")
                ]));
            if (!results.ContainsKey("list"))
                return StreamAsync(ToolCallUpdate("list", "list_requests"));
            if (!results.ContainsKey("answer"))
                return StreamAsync(ToolCallUpdate("answer", "answer_request",
                    ("requestId", Assert.Single(Value("list").GetProperty("requests").EnumerateArray())
                        .GetProperty("requestId").GetString()), ("action", "accept"), ("value", responseValue)));
            if (!results.ContainsKey("wait"))
                return StreamAsync(ToolCallUpdate("wait", "task_wait",
                    ("uri", Value("spawn").GetProperty("taskUri").GetString()),
                    ("continuation", Value("spawn").GetProperty("continuation").GetString())));
            return StreamAsync("parent done");
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task WaitPrefersSettlementAndAnOpaqueContinuationKeepsItsOriginalBudget()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var clock = new FakeTimeProvider();
        var registry = new AgentRequestRegistry(clock);
        var waits = new AgentTaskWaitCoordinator(registry);
        var parent = CreateContext();
        var other = CreateContext();
        var child = CreateContext(new AgentParentRun(parent.SessionId, parent.RunId, parent.MaxToolResultBytes));
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{}}""");
        var request = registry.RequestAsync(child, "Continue?", schema.RootElement, TimeSpan.FromSeconds(20), budget.Token);
        var item = Assert.Single(registry.List(parent.RunId, 0));
        Assert.Empty(registry.List(other.RunId, 0));
        Assert.Equal("not_recipient", registry.AnswerRun(other.RunId, item.Request.RequestId, "decline", null));

        var uri = AgentTaskResourceSource.ComposeUri(parent.SessionId, AgentRunId.Create());
        var deadline = waits.Deadline(parent, uri, 1_000, null);
        var terminal = new TaskValue(uri, "agent", "complete", "report", false, null, null);
        var settled = await waits.WaitAsync(parent, uri, deadline, _ => Task.FromResult(terminal), budget.Token);
        Assert.Equal("settled", settled.Outcome);
        Assert.True(settled.RequestsPending);

        var woken = await waits.WaitAsync(parent, uri, deadline,
            token => new TaskCompletionSource<TaskValue>(TaskCreationOptions.RunContinuationsAsynchronously)
                .Task.WaitAsync(token), budget.Token);
        var continuation = Assert.IsType<string>(woken.Continuation);
        Assert.Equal("woken", woken.Outcome);
        Assert.Equal(uri, woken.TaskUri);
        Assert.NotEqual(uri, item.Request.SourceTaskUri);
        Assert.Equal("task_invalid_arguments", Assert.Throws<AgentToolException>(() =>
            waits.Deadline(other, uri, null, continuation)).Code);

        clock.Advance(TimeSpan.FromSeconds(2));
        var originalDeadline = waits.Deadline(parent, uri, null, continuation);
        Assert.Equal(deadline, originalDeadline);
        var expired = await waits.WaitAsync(parent, uri, originalDeadline,
            _ => throw new InvalidOperationException("An expired continuation must leave the task untouched."), budget.Token);
        Assert.Equal("timed-out", expired.Outcome);
        Assert.Null(registry.AnswerRun(parent.RunId, item.Request.RequestId, "decline", null));
        Assert.Equal("decline", (await request.WaitAsync(budget.Token)).Outcome);
        Assert.Empty(registry.List(parent.RunId, 0));

        var nextDeadline = waits.Deadline(parent, uri, 1_000, null);
        var late = await waits.WaitAsync(parent, uri, nextDeadline, _ =>
        {
            clock.Advance(TimeSpan.FromSeconds(2));
            return Task.FromResult(terminal);
        }, budget.Token);
        Assert.Equal("timed-out", late.Outcome);
        Assert.Null(late.Terminal);

        static AgentToolContext CreateContext(AgentParentRun? parentRun = null) =>
            new(AgentSessionId.Create(), AgentRunId.Create(), AgentToolCallId.Create(), static (_, _) => ValueTask.CompletedTask)
            {
                ParentRun = parentRun,
                MaxToolResultBytes = 8192
            };
    }

    [Fact(Timeout = 30_000)]
    public async Task EndingTheRequesterWithdrawsItsPendingForm()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var requestOwner = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var registry = new AgentRequestRegistry(TimeProvider.System);
        var caller = new AgentToolContext(
            AgentSessionId.Create(), AgentRunId.Create(), AgentToolCallId.Create(), static (_, _) => ValueTask.CompletedTask)
        {
            MaxToolResultBytes = 8192
        };
        using var before = registry.Subscribe(caller.SessionId);
        Assert.Empty(before.Snapshot);
        using var schema = JsonDocument.Parse("""{"type":"object","properties":{}}""");
        var outcome = registry.RequestAsync(caller, "Continue?", schema.RootElement,
            TimeSpan.FromSeconds(10), requestOwner.Token);
        var announced = await before.Changes.Reader.ReadAsync(deadline.Token);
        using var after = registry.Subscribe(caller.SessionId);
        Assert.Equal(announced.RequestId, Assert.Single(after.Snapshot).RequestId);

        await requestOwner.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => outcome);
        var removed = await after.Changes.Reader.ReadAsync(deadline.Token);
        Assert.Equal(announced.RequestId, removed.RequestId);
        Assert.Null(removed.Request);
        Assert.Equal("request_not_pending",
            registry.AnswerSession(caller.SessionId, announced.RequestId, "accept", "{}"));
    }

    [Fact(Timeout = 30_000)]
    public async Task SessionRequestPreferenceIsCapturedDuringAdmission()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var composing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new RequestToolRecorder(new ScriptedChatClient((_, _) => StreamAsync("done"), (_, _) => StreamAsync("done")));
        var profile = new AgentRunProfile(client, new AgentSessionOptions
        {
            ComposeInstructions = async (request, token) =>
            {
                composing.TrySetResult();
                await release.Task.WaitAsync(token);
                return request.OutputTarget is { } target
                    ? ImmutableArray.Create(target.Instructions)
                    : ImmutableArray<string>.Empty;
            }
        });
        await using var manager = new MaieuticsAgentSessionManager(new FixedProfileProvider(profile), null, null,
            NullLogger<MaieuticsAgentSessionManager>.Instance,
            interactionTools: new AgentRequestFunctions(new AgentRequestRegistry(TimeProvider.System), humanRequests: true).Tools);

        var start = manager.StartTurnAsync(AgentTurn.FromText("first"), budget.Token);
        await composing.Task.WaitAsync(budget.Token);
        Assert.Equal((false, true), manager.ChangeInteraction(manager.Id, false, true));
        release.SetResult();
        await using (var first = await start)
        {
            await ReadEventsAsync(first, budget.Token);
            await first.Completion.WaitAsync(budget.Token);
        }

        await using var next = await manager.StartTurnAsync(AgentTurn.FromText("next"), budget.Token);
        await ReadEventsAsync(next, budget.Token);
        await next.Completion.WaitAsync(budget.Token);
        Assert.Equal([true, false], client.OffersRequests);
        Assert.Contains("Images: not supported.", client.OutputTargets[0]);
        Assert.Contains("Images: supported.", client.OutputTargets[1]);
        Assert.All(client.OutputTargets, instruction => Assert.Contains("Target: human.", instruction));
        Assert.True(manager.ChangeHumanRequests(manager.Id, null));
    }

    private sealed class RequestToolRecorder(IChatClient inner) : DelegatingChatClient(inner)
    {
        internal List<bool> OffersRequests { get; } = [];
        internal List<string> OutputTargets { get; } = [];

        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            OffersRequests.Add(options?.Tools?.Any(tool => tool.Name == "request_input") == true);
            var captured = messages.ToArray();
            OutputTargets.Add(Assert.Single(captured, message => message.Role == ChatRole.System &&
                message.Text.StartsWith("Output target capabilities for this run:", StringComparison.Ordinal)).Text);
            return base.GetStreamingResponseAsync(captured, options, cancellationToken);
        }
    }

    private static AgentSubagentFunctions CreateSubagentFunctions(
        TaskResourceProvider taskResources,
        PermissionOverrideRegistry? permissionOverrides = null,
        IAgentChildScopeRegistry? childScopes = null,
        AgentRequestRegistry? requests = null,
        SubagentProfileRegistry? profiles = null) =>
        new(
            taskResources,
            permissionOverrides ?? new PermissionOverrideRegistry(),
            childScopes ?? new AgentChildScopeRegistry(),
            requests ?? new AgentRequestRegistry(TimeProvider.System),
            profiles ?? new SubagentProfileRegistry(() => null),
            SessionWorkspaceRouter.Fixed(
                Workspace.Create(Directory.GetCurrentDirectory(), Directory.GetCurrentDirectory())));

    private static Harness CreateHarness()
    {
        var buffer = new SubagentEventBuffer();
        var reference = new SessionRef();
        var source = new AgentTaskResourceSource(
            sessionId => reference.Session is { } live && live.Id == sessionId ? live : null,
            () => reference.Session is { } live ? [live.Id] : []);
        var provider = new TaskResourceProvider([source]);
        var functions = CreateSubagentFunctions(provider);
        var postToolCalls = 0;
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("spawn", "agent_spawn", ("input", "child task"), ("wait", false))),
            // The spawn returns before the child's only request, so requests race for slots:
            // route by shape. A single-user-message request is the child; a request carrying a
            // function result is the parent, whose first post-tool call waits on the task URI
            // extracted from the spawn envelope in its own request messages.
            Route,
            Route,
            Route);
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = buffer }
            },
            functions.Functions);
        reference.Session = session;
        return new Harness(session, provider, buffer);

        IAsyncEnumerable<ChatResponseUpdate> Route(IReadOnlyList<ChatMessage> messages, CancellationToken token)
        {
            if (!messages.Any(message =>
                    message.Contents.Any(content => content is FunctionResultContent)))
                return StreamAsync("child report");

            return Interlocked.Increment(ref postToolCalls) == 1
                ? StreamAsync(ToolCallUpdate(
                    "wait",
                    "task_wait",
                    ("uri", ExtractTaskUri(messages)),
                    ("timeoutMs", 5_000)))
                : StreamAsync("done");
        }
    }

    private static string ExtractTaskUri(IReadOnlyList<ChatMessage> messages)
    {
        foreach (var content in messages.SelectMany(message => message.Contents)
                     .OfType<FunctionResultContent>())
        {
            if (content.Result is JsonElement { ValueKind: JsonValueKind.Object } envelope &&
                envelope.TryGetProperty("value", out var value) &&
                value.TryGetProperty("taskUri", out var taskUri) &&
                taskUri.GetString() is { } uri)
                return uri;
        }

        throw new InvalidOperationException("The scripted parent request carried no spawn envelope.");
    }

    private sealed class Harness(
        AgentSession session,
        TaskResourceProvider provider,
        SubagentEventBuffer buffer)
    {
        internal AgentSession Session { get; } = session;

        internal TaskResourceProvider Provider { get; } = provider;

        internal SubagentEventBuffer Buffer { get; } = buffer;
    }

    private sealed class SessionRef
    {
        public AgentSession? Session { get; set; }
    }

    private static AIFunction CreateProbeTool()
    {
        ValueTask<JsonElement> Invoke(AIFunctionArguments arguments, CancellationToken cancellationToken)
        {
            _ = AgentSubagentContext.GetRequired(arguments);
            var attached = arguments.Context is not null &&
                           arguments.Context.ContainsKey(typeof(IAgentSubagentSpawner));
            return ValueTask.FromResult(JsonSerializer.SerializeToElement(
                new ProbeValue(attached ? "attached" : "missing"),
                ProbeJsonContext.Default.ProbeValue));
        }

        return AIFunctionFactory.Create(
            Invoke,
            new AIFunctionFactoryOptions
            {
                Name = "subagent_probe",
                Description = "Reports whether the spawn context is attached.",
                SerializerOptions = ProbeJsonContext.Default.Options,
                ExcludeResultSchema = true
            });
    }

    private static async Task<List<AgentEvent>> ReadEventsAsync(IAgentRun run, CancellationToken cancellationToken)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in run.Events.WithCancellation(cancellationToken))
            events.Add(agentEvent);
        return events;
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

internal sealed record ProbeValue(string Status);

[JsonSerializable(typeof(ProbeValue))]
[JsonSerializable(typeof(JsonElement?))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class ProbeJsonContext : JsonSerializerContext;
