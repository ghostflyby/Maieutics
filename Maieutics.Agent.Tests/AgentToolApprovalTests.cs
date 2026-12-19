using System.Text.Json;
using Microsoft.Extensions.AI;
using ScriptedChatClient = Maieutics.Testing.ScriptedChatClient;

namespace Maieutics.Agent.Tests;

/// <summary>
///     The tool-approval gate: a tool call suspends before any side effect, a denial is a
///     recoverable tool failure rather than a turn failure, and every non-answer path resolves
///     to a denial instead of hanging or silently executing.
/// </summary>
public sealed class AgentToolApprovalTests
{
    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LifecycleHooksObserveToolOutcomesAndNeverReceivePreInvokeEvents(bool approved)
    {
        var token = TestContext.Current.CancellationToken;
        var events = new List<AgentLifecycleEvent>();
        var invoked = false;
        var gate = new RecordingGate(_ => approved
            ? AgentToolApprovalDecision.Allow("Approved") : AgentToolApprovalDecision.Deny("Denied"));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Done."),
            (_, _) => StreamAsync("Again."));
        var session = CreateSession(client, gate, RequireAll("guarded"), CreateTool("guarded", () => invoked = true),
            hook: (item, _) =>
            {
                events.Add(item);
                if (item.Event == "tool.after") throw new InvalidOperationException();
                return Task.FromResult(true);
            });
        foreach (var input in new[] { "Run it.", "Continue." })
        {
            await using var run = await session.StartTurnAsync(AgentTurn.FromText(input), token);
            await ReadEventsAsync(run, token);
            await run.Completion.WaitAsync(token);
        }
        Assert.Equal(approved, invoked);
        var expected = new List<string> { "created", "turn.beforeSubmit" };
        if (invoked)
        {
            expected.Add("tool.after");
            var after = Assert.Single(events, item => item.Event == "tool.after");
            Assert.Equal("succeeded", after.Status);
            Assert.NotNull(after.Result);
        }
        Assert.DoesNotContain(events, item => item.Event == "tool.before");
        expected.AddRange(["turn.completed", "turn.beforeSubmit", "turn.completed"]);
        Assert.Equal(expected, events.Select(item => item.Event));
    }

    [Fact(Timeout = 30_000)]
    public async Task PreInvokeDenyPreventsApprovalAndExecution()
    {
        var token = TestContext.Current.CancellationToken;
        var invoked = false;
        var gate = new RecordingGate(_ => throw new InvalidOperationException("The gate must not run."));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Done."));
        var session = CreateSession(
            client,
            gate,
            RequireAll("guarded"),
            CreateTool("guarded", () => invoked = true),
            preInvoke: (_, _) => Task.FromResult(
                AgentToolPreInvokeDecision.Deny("Blocked by tool policy.")));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), token);
        var events = await ReadEventsAsync(run, token);
        await run.Completion.WaitAsync(token);

        Assert.False(invoked);
        Assert.Empty(gate.Requests);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("tool_denied", finished.Result.GetProperty("code").GetString());
        Assert.Contains("Blocked by tool policy.", finished.Result.GetProperty("message").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task RequireApprovalEscalatesPastRememberedScopedAllowance()
    {
        var token = TestContext.Current.CancellationToken;
        var gate = new RecordingGate(_ => new AgentToolApprovalDecision(true, "Approved", true));
        var memory = new AgentToolApprovalMemory();
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Done."),
            (_, _) => StreamAsync(ToolCallUpdate("provider-call-2", "guarded")),
            (_, _) => StreamAsync("Again."));
        var tool = new ClassifiedTool(
            CreateTool("guarded"),
            classification: null,
            scope: _ => AgentToolApprovalScope.CommandPrefix("same"));
        var session = CreateSession(
            client,
            gate,
            new AgentToolApprovalPolicy(),
            tool,
            memory,
            preInvoke: (_, _) => Task.FromResult(
                AgentToolPreInvokeDecision.RequireApproval("Policy escalation.")));

        var events = new List<AgentEvent>();
        foreach (var input in new[] { "First.", "Second." })
        {
            await using var run = await session.StartTurnAsync(AgentTurn.FromText(input), token);
            events.AddRange(await ReadEventsAsync(run, token));
            await run.Completion.WaitAsync(token);
        }

        Assert.Equal(2, gate.Requests.Count);
        Assert.All(gate.Requests, static request => Assert.True(request.Escalated));
        var resolved = events.OfType<AgentToolApprovalResolved>().ToArray();
        Assert.Equal(2, resolved.Length);
        Assert.All(resolved, static item => Assert.False(item.AlwaysAllow));
        Assert.False(memory.IsAllowed(
            session.Id, "guarded", scope: AgentToolApprovalScope.CommandPrefix("same")));
    }

    [Fact(Timeout = 30_000)]
    public async Task AllowDoesNotBypassKernelRequiredApproval()
    {
        var token = TestContext.Current.CancellationToken;
        var invoked = false;
        var gate = new RecordingGate(_ => new AgentToolApprovalDecision(false, "Needs approval.", false));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Done."));
        var session = CreateSession(
            client,
            gate,
            RequireAll("guarded"),
            CreateTool("guarded", () => invoked = true),
            preInvoke: (_, _) => Task.FromResult(AgentToolPreInvokeDecision.Allow));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), token);
        await ReadEventsAsync(run, token);
        await run.Completion.WaitAsync(token);

        Assert.Single(gate.Requests);
        Assert.False(invoked);
    }

    [Fact(Timeout = 30_000)]
    public async Task RequireApprovalWithoutAGateFailsClosed()
    {
        var token = TestContext.Current.CancellationToken;
        var invoked = false;
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Done."));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                ToolPreInvoke = (_, _) => Task.FromResult(
                    AgentToolPreInvokeDecision.RequireApproval("Review required."))
            },
            tools: [CreateTool("guarded", () => invoked = true)]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), token);
        var events = await ReadEventsAsync(run, token);
        await run.Completion.WaitAsync(token);

        Assert.False(invoked);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("tool_denied", finished.Result.GetProperty("code").GetString());
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalHooksObserveFailedAndCancelledToolCalls(bool cancel)
    {
        var token = TestContext.Current.CancellationToken;
        var events = new List<AgentLifecycleEvent>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<JsonElement> InvokeAsync(CancellationToken cancellationToken)
        {
            entered.TrySetResult();
            if (cancel) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new AgentToolException("failed", "Unable to run.");
        }

        var tool = AIFunctionFactory.Create((Func<CancellationToken, Task<JsonElement>>)InvokeAsync,
            new AIFunctionFactoryOptions { Name = "guarded", ExcludeResultSchema = true });
        var client = new ScriptedChatClient((_, _) => StreamAsync(ToolCallUpdate("call", "guarded")),
            (_, _) => StreamAsync("Done."));
        var session = CreateSession(client, new RecordingGate(_ => AgentToolApprovalDecision.Allow("Approved")),
            RequireAll("guarded"), tool, hook: (item, _) =>
            {
                events.Add(item);
                return Task.FromResult(true);
            });
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), token);
        var drain = ReadEventsAsync(run, token);
        await entered.Task.WaitAsync(token);
        if (cancel)
        {
            await run.CancelAsync(token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion.WaitAsync(token));
        }
        else await run.Completion.WaitAsync(token);
        await drain;
        var after = Assert.Single(events, item => item.Event == "tool.after");
        Assert.Equal(cancel ? "cancelled" : "failed", after.Status);
        Assert.Equal(cancel ? "cancelled" : "succeeded", Assert.Single(events, item => item.Event == "turn.completed").Status);
    }

    [Fact(Timeout = 30_000)]
    public async Task ADeniedCallReturnsToolDeniedAndTheTurnContinues()
    {
        var gate = new RecordingGate(_ => AgentToolApprovalDecision.Deny("Not allowed."));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("I did not run it."));
        var session = CreateSession(client, gate, RequireAll("guarded"));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        // The model sees a typed, recoverable failure — not a turn failure.
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("error", finished.Result.GetProperty("status").GetString());
        Assert.Equal("tool_denied", finished.Result.GetProperty("code").GetString());
        Assert.Equal("Not allowed.", finished.Result.GetProperty("message").GetString());

        Assert.Single(events.OfType<AgentToolApprovalRequested>());
        var resolved = Assert.Single(events.OfType<AgentToolApprovalResolved>());
        Assert.False(resolved.Approved);
        Assert.Equal("Not allowed.", resolved.Reason);

        // The turn committed: the denial is model input, not a rollback.
        var item = Assert.Single(result.Transcript.Turns);
        var toolResult = item.Messages
            .SelectMany(static message => message.Contents)
            .OfType<FunctionResultContent>()
            .Single();
        Assert.Equal("tool_denied", Assert.IsType<JsonElement>(toolResult.Result).GetProperty("code").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task AnApprovedCallExecutesTheTool()
    {
        var invoked = false;
        var gate = new RecordingGate(_ => AgentToolApprovalDecision.Allow("Go ahead."));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Done."));
        var session = CreateSession(
            client,
            gate,
            RequireAll("guarded"),
            CreateTool("guarded", () => invoked = true));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.True(invoked, "the approved call reached the tool");
        Assert.Equal("ok", Assert.Single(events.OfType<AgentToolFinished>()).Result.GetProperty("status").GetString());
        Assert.True(Assert.Single(events.OfType<AgentToolApprovalResolved>()).Approved);
    }

    [Fact(Timeout = 30_000)]
    public async Task AToolThePolicyDoesNotRequireNeverReachesTheGate()
    {
        var gate = new RecordingGate(_ => throw new InvalidOperationException("the gate must not run"));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Done."));
        var session = CreateSession(client, gate, new AgentToolApprovalPolicy());

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Empty(gate.Requests);
        Assert.Empty(events.OfType<AgentToolApprovalRequested>());
        Assert.Equal("ok", Assert.Single(events.OfType<AgentToolFinished>()).Result.GetProperty("status").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task UnscopedCallsCannotRememberAnAlwaysDecision()
    {
        var gate = new RecordingGate(_ => new AgentToolApprovalDecision(true, "Always.", AlwaysAllow: true));
        var memory = new AgentToolApprovalMemory();
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("first", "guarded")),
            (_, _) => StreamAsync(ToolCallUpdate("second", "guarded")),
            (_, _) => StreamAsync("Both done."));
        var session = CreateSession(client, gate, RequireAll("guarded"), memory: memory);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it twice."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, gate.Requests.Count);
        Assert.Empty(memory.Snapshot(session.Id));
        Assert.Equal(2, events.OfType<AgentToolApprovalRequested>().Count());
        Assert.Equal(2, events.OfType<AgentToolFinished>().Count());
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionApprovalRequiresTheSameResolvedTargetAfterWaiting(bool changeDuringApproval)
    {
        var token = TestContext.Current.CancellationToken;
        var target = "first";
        var invoked = 0;
        var tool = new ClassifiedTool(CreateTool("guarded", () => invoked++), null,
            scope: _ => new AgentToolApprovalScope("file", target));
        var gate = new RecordingGate(_ =>
        {
            if (changeDuringApproval) target = "second";
            return new AgentToolApprovalDecision(true, "Approved", AlwaysAllow: true);
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("first", "guarded")),
            (_, _) => StreamAsync(ToolCallUpdate("second", "guarded")),
            (_, _) => StreamAsync("Done."));
        var memory = new AgentToolApprovalMemory();
        var session = CreateSession(client, gate, RequireAll("guarded"), tool, memory);
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run twice"), token);
        await ReadEventsAsync(run, token);
        await run.Completion.WaitAsync(token);
        Assert.Equal(changeDuringApproval ? 2 : 1, gate.Requests.Count);
        Assert.Equal("first", gate.Requests[0].Scope?.Value);
        if (changeDuringApproval)
            Assert.Equal("second", gate.Requests[1].Scope?.Value);
        Assert.Equal(changeDuringApproval ? 1 : 2, invoked);
        Assert.Equal(target, Assert.Single(memory.Snapshot(session.Id)).Scope?.Value);
    }

    [Fact]
    public void AlwaysAllowIsScopedToItsSession()
    {
        var memory = new AgentToolApprovalMemory();
        var first = AgentSessionId.Create();
        var second = AgentSessionId.Create();
        memory.AllowAlways(first, "guarded");

        Assert.True(memory.IsAllowed(first, "guarded"));
        Assert.False(memory.IsAllowed(second, "guarded"));

        memory.Clear(first);
        Assert.False(memory.IsAllowed(first, "guarded"));
    }

    [Fact(Timeout = 30_000)]
    public async Task AFailingGateDeniesRatherThanExecuting()
    {
        var invoked = false;
        var gate = new RecordingGate(_ => throw new InvalidOperationException("approver offline"));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Understood."));
        var session = CreateSession(
            client,
            gate,
            RequireAll("guarded"),
            CreateTool("guarded", () => invoked = true));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.False(invoked, "a broken gate must never turn into silent execution");
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("tool_denied", finished.Result.GetProperty("code").GetString());
        Assert.Contains("approver offline", finished.Result.GetProperty("message").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task CancellingTheTurnWhileWaitingDoesNotHangOrExecute()
    {
        var invoked = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new RecordingGate(async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return AgentToolApprovalDecision.Allow("unreachable");
        });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("unreachable"));
        var session = CreateSession(
            client,
            gate,
            RequireAll("guarded"),
            CreateTool("guarded", () => invoked = true));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        await run.CancelAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.Completion.WaitAsync(TestContext.Current.CancellationToken));

        Assert.False(invoked, "a cancelled turn must not execute the pending tool");
    }

    [Fact(Timeout = 30_000)]
    public async Task ADestructiveClassificationRequiresApprovalWithoutAnyNameRule()
    {
        var gate = new RecordingGate(_ => AgentToolApprovalDecision.Allow("ok"));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "plugin_writer")),
            (_, _) => StreamAsync("Done."));
        var session = CreateSession(
            client,
            gate,
            new AgentToolApprovalPolicy(),
            CreateTool(
                "plugin_writer",
                classification: new AgentToolClassification(ReadOnly: false, Destructive: true)));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var request = Assert.Single(gate.Requests);
        Assert.Contains("destroy", request.Reason);
    }

    [Fact(Timeout = 30_000)]
    public async Task APerCallResolverEscalatesOnlyTheRiskyInvocation()
    {
        var gate = new RecordingGate(_ => AgentToolApprovalDecision.Allow("ok"));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "editor", ("remove", true))),
            (_, _) => StreamAsync("Done."));
        var session = CreateSession(
            client,
            gate,
            new AgentToolApprovalPolicy(),
            CreateTool(
                "editor",
                classification: new AgentToolClassification(ReadOnly: false, Destructive: false),
                resolver: RemoveEscalates));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var request = Assert.Single(gate.Requests);
        Assert.Equal(new AgentToolClassification(ReadOnly: false, Destructive: true), request.Classification);
    }

    [Fact(Timeout = 30_000)]
    public async Task APerCallResolverThatKeepsTheDeclarationDoesNotReachTheGate()
    {
        var gate = new RecordingGate(_ => throw new InvalidOperationException("the gate must not run"));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "editor", ("remove", false))),
            (_, _) => StreamAsync("Done."));
        var session = CreateSession(
            client,
            gate,
            new AgentToolApprovalPolicy(),
            CreateTool(
                "editor",
                classification: new AgentToolClassification(ReadOnly: false, Destructive: false),
                resolver: RemoveEscalates));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Empty(gate.Requests);
    }

    [Fact]
    public void AThrowingResolverFailsClosedAsDestructive()
    {
        var tool = CreateTool(
            "editor",
            classification: new AgentToolClassification(ReadOnly: false, Destructive: false),
            resolver: static _ => throw new InvalidOperationException("broken producer"));

        Assert.Equal(
            new AgentToolClassification(ReadOnly: false, Destructive: true),
            AgentToolClassification.Resolve(tool, JsonSerializer.SerializeToElement(new { })));
    }

    private static AgentToolClassification? RemoveEscalates(JsonElement arguments)
    {
        return arguments.ValueKind == JsonValueKind.Object &&
               arguments.TryGetProperty("remove", out var remove) &&
               remove.ValueKind == JsonValueKind.True
            ? new AgentToolClassification(ReadOnly: false, Destructive: true)
            : null;
    }

    [Fact(Timeout = 30_000)]
    public async Task AReadOnlyClassificationIsExemptEvenWhenANameRuleMatches()
    {
        var gate = new RecordingGate(_ => throw new InvalidOperationException("the gate must not run"));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded_reader")),
            (_, _) => StreamAsync("Done."));
        var session = CreateSession(
            client,
            gate,
            RequireAll("guarded_*"),
            CreateTool(
                "guarded_reader",
                classification: new AgentToolClassification(ReadOnly: true, Destructive: false)));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Read it."), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Empty(gate.Requests);
    }

    [Fact]
    public void ThePolicyMatchesGlobPatternsCaseInsensitively()
    {
        var policy = new AgentToolApprovalPolicy { Require = ["workspace_*", "shell"] };

        Assert.True(policy.RequiresApproval("workspace_write", null, out var reason));
        Assert.Contains("workspace_*", reason);
        Assert.True(policy.RequiresApproval("WORKSPACE_WRITE", null, out _));
        Assert.True(policy.RequiresApproval("shell", null, out _));
        Assert.True(policy.RequiresApproval("workspace_read", null, out _));
        Assert.False(policy.RequiresApproval("unrelated", null, out var noReason));
        Assert.Equal(string.Empty, noReason);
    }

    [Fact]
    public void AStarPatternMatchesEveryTool()
    {
        var policy = new AgentToolApprovalPolicy { Require = ["*"] };
        Assert.True(policy.RequiresApproval("anything", null, out _));
        Assert.True(policy.RequiresApproval("other_tool", null, out _));
    }

    [Fact]
    public void AMutatingDeclarationRequiresApprovalOnlyWhenPolicyAsks()
    {
        var classification = new AgentToolClassification(ReadOnly: false, Destructive: false);
        Assert.False(new AgentToolApprovalPolicy().RequiresApproval("writer", classification, out _));
        Assert.True(new AgentToolApprovalPolicy { RequireForMutating = true }
            .RequiresApproval("writer", classification, out var reason));
        Assert.Contains("changes state", reason);
    }

    [Fact]
    public void ADestructiveDeclarationOutranksAReadOnlyExemption()
    {
        // A tool that declares both read-only and destructive is contradictory; the safe
        // reading is that it needs approval.
        var policy = new AgentToolApprovalPolicy();
        Assert.True(policy.RequiresApproval(
            "contradictory",
            new AgentToolClassification(ReadOnly: true, Destructive: true),
            out _));
    }

    [Fact]
    public void TheClassificationIsReadFromTheFunctionsAdditionalProperties()
    {
        var declared = CreateTool(
            "declared",
            classification: new AgentToolClassification(ReadOnly: true, Destructive: false));
        var undeclared = CreateTool("undeclared");

        Assert.Equal(
            new AgentToolClassification(ReadOnly: true, Destructive: false),
            AgentToolClassification.From(declared));
        Assert.Null(AgentToolClassification.From(undeclared));
    }

    [Fact(Timeout = 30_000)]
    public async Task AnOversizedDenialReasonIsBoundedBeforeItEntersTheTranscript()
    {
        // The reason can carry a user's typed refusal, so it is untrusted text that must obey
        // the same bounding every other result path does.
        var reason = new string('x', 30_000);
        var gate = new RecordingGate(_ => AgentToolApprovalDecision.Deny(reason));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Understood."));
        var session = CreateSession(client, gate, RequireAll("guarded"));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        var message = finished.Result.GetProperty("message").GetString()!;
        Assert.True(message.Length < 5000, $"the committed reason is bounded (was {message.Length})");
        Assert.EndsWith("…", message);

        var committed = result.Transcript.Turns[0].Messages
            .SelectMany(static entry => entry.Contents)
            .OfType<FunctionResultContent>()
            .Single();
        var committedMessage = Assert.IsType<JsonElement>(committed.Result)
            .GetProperty("message").GetString()!;
        Assert.True(
            committedMessage.Length < 5000,
            $"the transcript copy is bounded too (was {committedMessage.Length})");
    }

    [Fact(Timeout = 30_000)]
    public async Task AnEmptyDenialReasonStillCarriesAMessage()
    {
        var gate = new RecordingGate(_ => new AgentToolApprovalDecision(false, "   ", false));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("provider-call", "guarded")),
            (_, _) => StreamAsync("Understood."));
        var session = CreateSession(client, gate, RequireAll("guarded"));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run it."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.False(string.IsNullOrWhiteSpace(finished.Result.GetProperty("message").GetString()));
    }

    [Fact]
    public void AScopedAllowanceCoversOnlyItsOwnCommandPrefix()
    {
        var memory = new AgentToolApprovalMemory();
        var session = AgentSessionId.Create();
        var status = AgentToolApprovalScope.CommandPrefix("/usr/bin/git status");

        memory.AllowAlways(session, "process_spawn", scope: status);

        Assert.True(memory.IsAllowed(session, "process_spawn", scope: status));
        Assert.True(memory.IsAllowed(
            session,
            "process_spawn",
            scope: AgentToolApprovalScope.CommandPrefix("/usr/bin/git status")));
        Assert.False(memory.IsAllowed(
            session,
            "process_spawn",
            scope: AgentToolApprovalScope.CommandPrefix("/usr/bin/git push")),
            "a different subcommand must ask again");
        Assert.False(memory.IsAllowed(session, "process_spawn"),
            "a bare request cannot claim a scoped allowance");
    }

    [Fact]
    public void ABareAllowanceCannotCoverScopedRequests()
    {
        var memory = new AgentToolApprovalMemory();
        var session = AgentSessionId.Create();
        memory.AllowAlways(session, "process_spawn");

        Assert.False(memory.IsAllowed(
            session,
            "process_spawn",
            scope: AgentToolApprovalScope.CommandPrefix("/usr/bin/git status")));
    }

    [Fact]
    public void ScopedAllowancesCanBeInspectedAndRevoked()
    {
        var memory = new AgentToolApprovalMemory();
        var session = AgentSessionId.Create();
        var scope = AgentToolApprovalScope.PathPrefix("/workspace/project");

        memory.AllowAlways(session, "write_text", scope: scope);

        var allowance = Assert.Single(memory.Snapshot(session));
        Assert.Equal("write_text", allowance.Tool);
        Assert.Equal(scope, allowance.Scope);
        Assert.True(memory.Revoke(session, "write_text", scope: scope));
        Assert.Empty(memory.Snapshot(session));
        Assert.False(memory.IsAllowed(session, "write_text", scope: scope));
    }

    [Fact]
    public void AChangedDeclarationIsAskedAgainRatherThanInheritingTheAllowance()
    {
        // A plugin reload can change what the same tool name declares. The user approved the
        // declaration they were shown, so a tool that becomes destructive must re-ask.
        var memory = new AgentToolApprovalMemory();
        var session = AgentSessionId.Create();
        var readOnly = new AgentToolClassification(ReadOnly: true, Destructive: false);
        var destructive = new AgentToolClassification(ReadOnly: false, Destructive: true);

        memory.AllowAlways(session, "remove_file", readOnly);

        Assert.True(memory.IsAllowed(session, "remove_file", readOnly));
        Assert.False(
            memory.IsAllowed(session, "remove_file", destructive),
            "a tool whose declaration changed must be approved again");
        Assert.False(memory.IsAllowed(session, "remove_file", classification: null));
    }

    [Fact]
    public void TheMemoryBoundIsTheDeclaredCapacity()
    {
        // The eviction test above only pins "some cap"; this pins the cap itself, so a change
        // to the constant is a deliberate edit rather than a silent regression.
        var memory = new AgentToolApprovalMemory();
        var oldest = AgentSessionId.Create();
        memory.AllowAlways(oldest, "oldest");

        // 1024 is the capacity: filling it exactly must keep the first entry.
        for (var index = 0; index < 1023; index++)
            memory.AllowAlways(AgentSessionId.Create(), $"tool-{index}");
        Assert.True(memory.IsAllowed(oldest, "oldest"), "the first entry survives a full table");

        // One more evicts it.
        memory.AllowAlways(AgentSessionId.Create(), "overflow");
        Assert.False(memory.IsAllowed(oldest, "oldest"), "the oldest entry is evicted at the cap");
    }

    private static AgentToolApprovalPolicy RequireAll(string pattern) =>
        new() { Require = [pattern] };

    private static AIFunction CreateTool(
        string name,
        Action? onInvoke = null,
        AgentToolClassification? classification = null,
        AgentToolClassificationResolver? resolver = null)
    {
        async ValueTask<JsonElement?> InvokeAsync(
            AIFunctionArguments arguments,
            CancellationToken cancellationToken)
        {
            _ = arguments;
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            onInvoke?.Invoke();
            return JsonSerializer.SerializeToElement(new { echoed = true });
        }

        var function = AIFunctionFactory.Create(
            (Func<AIFunctionArguments, CancellationToken, ValueTask<JsonElement?>>)InvokeAsync,
            new AIFunctionFactoryOptions
            {
                Name = name,
                Description = $"Test tool {name}.",
                ExcludeResultSchema = true
            });
        return classification is null && resolver is null
            ? function
            : new ClassifiedTool(function, classification, resolver);
    }

    /// <summary>Attaches classification hints the way a real producer does (the plugin bridge
    /// overrides <see cref="AIFunction.AdditionalProperties" /> the same way).</summary>
    private sealed class ClassifiedTool : DelegatingAIFunction
    {
        private readonly AdditionalPropertiesDictionary _properties;

        internal ClassifiedTool(
            AIFunction inner,
            AgentToolClassification? classification,
            AgentToolClassificationResolver? resolver = null,
            Func<JsonElement, AgentToolApprovalScope?>? scope = null)
            : base(inner)
        {
            _properties = new AdditionalPropertiesDictionary();
            if (scope is not null) _properties[AgentToolApprovalScope.ResolverKey] = scope;
            if (classification is not null)
                _properties[AgentToolClassification.PropertiesKey] = classification;
            if (resolver is not null)
                _properties[AgentToolClassification.ResolverPropertiesKey] = resolver;
        }

        public override IReadOnlyDictionary<string, object?> AdditionalProperties => _properties;
    }

    private static AgentSession CreateSession(
        ScriptedChatClient client,
        IAgentToolApprovalGate gate,
        AgentToolApprovalPolicy policy,
        AIFunction? tool = null,
        AgentToolApprovalMemory? memory = null, AgentLifecycleHook? hook = null,
        AgentToolPreInvokeHook? preInvoke = null)
    {
        return new AgentSession(
            client,
            new AgentSessionOptions
            {
                Lifecycle = hook,
                ToolPreInvoke = preInvoke,
                ToolApproval = new AgentToolApprovalOptions
                {
                    Gate = gate,
                    Policy = policy,
                    Memory = memory,
                },
            },
            tools: [tool ?? CreateTool("guarded")]);
    }

    private static async Task<IReadOnlyList<AgentEvent>> ReadEventsAsync(
        IAgentRun run,
        CancellationToken cancellationToken)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in run.Events.WithCancellation(cancellationToken)) events.Add(agentEvent);

        return events;
    }

    private static ChatResponseUpdate ToolCallUpdate(
        string callId,
        string name,
        params (string Name, object? Value)[] arguments) =>
        new(ChatRole.Assistant,
        [
            new FunctionCallContent(
                callId,
                name,
                arguments.ToDictionary(static argument => argument.Name, static argument => argument.Value))
        ]);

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

    /// <summary>Records every approval request and answers from the supplied function.</summary>
    private sealed class RecordingGate : IAgentToolApprovalGate
    {
        private readonly Func<AgentToolApprovalRequest, CancellationToken, ValueTask<AgentToolApprovalDecision>> _body;

        internal RecordingGate(Func<AgentToolApprovalRequest, AgentToolApprovalDecision> body)
            : this((request, _) => ValueTask.FromResult(body(request)))
        {
        }

        internal RecordingGate(
            Func<AgentToolApprovalRequest, CancellationToken, ValueTask<AgentToolApprovalDecision>> body)
        {
            _body = body;
        }

        internal List<AgentToolApprovalRequest> Requests { get; } = [];

        public ValueTask<AgentToolApprovalDecision> RequestApprovalAsync(
            AgentToolApprovalRequest request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return _body(request, cancellationToken);
        }
    }
}
