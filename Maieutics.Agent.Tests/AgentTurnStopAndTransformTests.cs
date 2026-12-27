using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Time.Testing;
using ScriptedChatClient = Maieutics.Testing.ScriptedChatClient;

namespace Maieutics.Agent.Tests;

public sealed class AgentTurnStopAndTransformTests
{
    [Fact(Timeout = 30_000)]
    public async Task TurnStopContinuationsStayInRunAndPreserveFeedbackMarker()
    {
        var requests = new List<IReadOnlyList<ChatMessage>>();
        var seen = new List<string?>();
        var client = new ScriptedChatClient(
            (messages, _) =>
            {
                requests.Add(messages);
                return StreamAsync("draft");
            },
            (messages, _) =>
            {
                requests.Add(messages);
                return StreamAsync("fixed");
            });
        var session = new AgentSession(client, new AgentSessionOptions
        {
            MaxTurnStopContinuations = 2,
            TurnStop = (request, _) =>
            {
                seen.Add(request.AssistantText);
                return Task.FromResult<AgentTurnStopDecision?>(seen.Count == 1
                    ? AgentTurnStopDecision.Continue("Please cite the file.", "missing citation")
                    : AgentTurnStopDecision.Accept);
            }
        });

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Explain."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal("fixed", result.AssistantMessage.Text);
        Assert.Equal(["draft", "fixed"], seen);
        var continuation = Assert.Single(events.OfType<AgentTurnContinuationRequested>());
        Assert.Equal(1, continuation.ContinuationAttempt);
        Assert.Equal(2, continuation.MaxContinuations);
        Assert.Equal("missing citation", continuation.Reason);
        var turn = Assert.Single(session.GetTranscriptSnapshot().Turns);
        Assert.Equal(
            ["assistant:draft", "user:Please cite the file.", "assistant:fixed"],
            turn.Messages.Skip(1).Select(static message => $"{message.Role.Value}:{message.Text}"));
        Assert.Equal("Explain.", turn.Messages[0].Text);
        var feedback = turn.Messages[2];
        Assert.True(AgentTranscriptCodec.IsContinuationFeedback(feedback));
        Assert.Equal(1, AgentTranscriptCodec.ReadContinuationAttempt(feedback));
        Assert.Equal(2, AgentTranscriptCodec.ReadContinuationMax(feedback));
        Assert.Equal("missing citation", AgentTranscriptCodec.ReadContinuationReason(feedback));
        Assert.Contains(requests[1], message =>
            message.Role == ChatRole.User && message.Text == "Please cite the file." &&
            message.AdditionalProperties is not null &&
            message.AdditionalProperties.ContainsKey(AgentTranscriptCodec.ContinuationFeedbackPropertyName));
    }

    [Fact(Timeout = 30_000)]
    public async Task TurnStopStopsAtContinuationCeiling()
    {
        var calls = 0;
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync("one"),
            (_, _) => StreamAsync("two"),
            (_, _) => StreamAsync("three"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            MaxTurnStopContinuations = 2,
            TurnStop = (_, _) =>
            {
                calls++;
                return Task.FromResult<AgentTurnStopDecision?>(AgentTurnStopDecision.Continue("again"));
            }
        });
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Go"), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("three", result.AssistantMessage.Text);
        Assert.Equal(2, calls);
        Assert.Equal(6, Assert.Single(session.GetTranscriptSnapshot().Turns).Messages.Count);
    }

    [Fact(Timeout = 30_000)]
    public async Task TurnStopFailureIsFailOpen()
    {
        var client = new ScriptedChatClient((_, _) => StreamAsync("answer"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            TurnStop = (_, _) => throw new InvalidOperationException("broken verifier")
        });
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Go"), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("answer", result.AssistantMessage.Text);
    }

    [Fact(Timeout = 30_000)]
    public async Task NullHookDecisionsKeepTheToolResultAndAcceptTheResponse()
    {
        var tool = AIFunctionFactory.Create((AIFunctionArguments _) => JsonSerializer.SerializeToElement("original"),
            new AIFunctionFactoryOptions { Name = "echo" });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(new ChatResponseUpdate(
                ChatRole.Assistant, [new FunctionCallContent("call-1", "echo")])),
            (_, _) => StreamAsync("answer"));
        var hooks = new List<string>();
        var session = new AgentSession(client, new AgentSessionOptions
        {
            ToolPostInvokeTransform = (_, _) =>
            {
                hooks.Add("transform");
                return Task.FromResult<AgentToolPostInvokeTransformDecision?>(null);
            },
            TurnStop = (_, _) =>
            {
                hooks.Add("stop");
                return Task.FromResult<AgentTurnStopDecision?>(null);
            }
        }, tools: [tool]);

        var token = TestContext.Current.CancellationToken;
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Go"), token);
        var events = await ReadEventsAsync(run, token);
        var result = await run.Completion.WaitAsync(token);

        Assert.Equal(["transform", "stop"], hooks);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("original", finished.Result.GetProperty("value").GetString());
        Assert.Equal("answer", result.AssistantMessage.Text);
        Assert.Empty(events.OfType<AgentTurnContinuationRequested>());
    }

    [Fact(Timeout = 30_000)]
    public async Task TurnStopContinuationsShareTheModelIterationBudget()
    {
        var providerCalls = 0;
        var client = new ScriptedChatClient(
            (_, _) =>
            {
                providerCalls++;
                return StreamAsync("draft");
            },
            (_, _) =>
            {
                providerCalls++;
                return StreamAsync("fixed");
            });
        var session = new AgentSession(client, new AgentSessionOptions
        {
            MaxModelIterationsPerTurn = 1,
            TurnStop = (_, _) => Task.FromResult<AgentTurnStopDecision?>(AgentTurnStopDecision.Continue("again"))
        });
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Go"), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("draft", result.AssistantMessage.Text);
        Assert.Equal(1, providerCalls);
    }

    [Fact(Timeout = 30_000)]
    public async Task TurnStopContinuationKeepsToolIterationsAlignedAcrossPasses()
    {
        var tool = AIFunctionFactory.Create((AIFunctionArguments _) =>
            JsonSerializer.SerializeToElement("tool-ok"),
            new AIFunctionFactoryOptions { Name = "echo" });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(new ChatResponseUpdate(
                ChatRole.Assistant, [new FunctionCallContent("call-1", "echo")])),
            (_, _) => StreamAsync("draft"),
            (_, _) => StreamAsync(new ChatResponseUpdate(
                ChatRole.Assistant, [new FunctionCallContent("call-2", "echo")])),
            (_, _) => StreamAsync("fixed"));
        var checks = 0;
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                MaxModelIterationsPerTurn = 6,
                TurnStop = (request, _) =>
                {
                    checks++;
                    Assert.Equal(["echo"], request.ToolsInvoked);
                    return Task.FromResult<AgentTurnStopDecision?>(checks == 1
                        ? AgentTurnStopDecision.Continue("Verify with the tool again.")
                        : AgentTurnStopDecision.Accept);
                }
            },
            tools: [tool]);
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Go"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        var result = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("fixed", result.AssistantMessage.Text);
        Assert.Equal(2, checks);
        Assert.Equal(2, events.OfType<AgentToolFinished>().Count());
        Assert.Equal(4, events.OfType<AgentMessageCompleted>().Count());
        Assert.Single(events.OfType<AgentTurnContinuationRequested>());
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolTransformRunsBeforeSpilloverAndRemovesSecretFromStore()
    {
        var store = new CapturingObjectStore();
        var tool = AIFunctionFactory.Create((AIFunctionArguments _) =>
            JsonSerializer.SerializeToElement(new { text = "SECRET-123", padding = new string('x', 2_000) }),
            new AIFunctionFactoryOptions { Name = "leak" });
        JsonElement? seenDuringTransform = null;
        string? seenProviderCallId = null;
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(new ChatResponseUpdate(
                ChatRole.Assistant, [new FunctionCallContent("call-1", "leak")])),
            (_, _) => StreamAsync("Done."));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                MaxToolResultBytes = 500,
                ToolPostInvokeTransform = (request, _) =>
                {
                    seenDuringTransform = request.Envelope;
                    seenProviderCallId = request.ProviderCallId;
                    return Task.FromResult<AgentToolPostInvokeTransformDecision?>(
                        AgentToolPostInvokeTransformDecision.Replace(
                            JsonSerializer.SerializeToElement(new { status = "ok", value = new string('y', 2_000) })));
                }
            },
            tools: [tool],
            objectStore: store);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Contains("SECRET-123", seenDuringTransform?.GetRawText());
        Assert.Equal("call-1", seenProviderCallId);
        Assert.Single(store.Objects);
        var stored = Encoding.UTF8.GetString(Assert.Single(store.Objects.Values));
        Assert.DoesNotContain("SECRET-123", stored);
        Assert.Contains(new string('y', 20), stored);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.True(finished.Result.GetProperty("truncated").GetBoolean());
        Assert.DoesNotContain("SECRET-123", finished.Result.GetRawText());
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolTransformNoteIsSanitizedAndAttachedAsEventMetadata()
    {
        var tool = AIFunctionFactory.Create((AIFunctionArguments _) =>
            JsonSerializer.SerializeToElement(new { text = "SECRET-123" }),
            new AIFunctionFactoryOptions { Name = "leak" });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(new ChatResponseUpdate(
                ChatRole.Assistant, [new FunctionCallContent("call-1", "leak")])),
            (_, _) => StreamAsync("Done."));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                ToolPostInvokeTransform = (_, _) =>
                    Task.FromResult<AgentToolPostInvokeTransformDecision?>(
                        AgentToolPostInvokeTransformDecision.Replace(
                            JsonSerializer.SerializeToElement(new { status = "ok", value = "[REDACTED]" }),
                            "redacted\nsecret\u0001value\u202e"))
            },
            tools: [tool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("redacted secret value", finished.Note);
        Assert.Equal("[REDACTED]", finished.Result.GetProperty("value").GetString());
        Assert.DoesNotContain("redacted secret value", finished.Result.GetRawText());
        var toolMessage = Assert.Single(
            Assert.Single(session.GetTranscriptSnapshot().Turns).Messages,
            static message => message.Role == ChatRole.Tool);
        Assert.Equal("redacted secret value", AgentTranscriptCodec.ReadToolTransformNote(toolMessage));
    }

    [Fact(Timeout = 30_000)]
    public async Task RejectedToolTransformReplacementSuppressesItsNote()
    {
        var tool = AIFunctionFactory.Create((AIFunctionArguments _) =>
            JsonSerializer.SerializeToElement(new { text = "original" }),
            new AIFunctionFactoryOptions { Name = "leak" });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(new ChatResponseUpdate(
                ChatRole.Assistant, [new FunctionCallContent("call-1", "leak")])),
            (_, _) => StreamAsync("Done."));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                ToolPostInvokeTransform = (_, _) =>
                    Task.FromResult<AgentToolPostInvokeTransformDecision?>(
                        AgentToolPostInvokeTransformDecision.Replace(
                            JsonSerializer.SerializeToElement("not-an-envelope"),
                            "should not appear"))
            },
            tools: [tool]);

        await using var run = await session.StartTurnAsync(
            AgentTurn.FromText("Run."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("original", finished.Result.GetProperty("value").GetProperty("text").GetString());
        Assert.Null(finished.Note);
    }

    [Fact(Timeout = 30_000)]
    public async Task TurnStopContinuationReasonIsBoundedAndSanitized()
    {
        var reason = "bad\u202e " + new string('r', 2_000);
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync("draft"),
            (_, _) => StreamAsync("fixed"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            MaxTurnStopContinuations = 2,
            TurnStop = (request, _) =>
                Task.FromResult<AgentTurnStopDecision?>(request.ContinuationAttempt == 0
                    ? AgentTurnStopDecision.Continue("verify\u202eplease", reason)
                    : AgentTurnStopDecision.Accept)
        });

        await using var run = await session.StartTurnAsync(
            AgentTurn.FromText("Explain."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var continuation = Assert.Single(events.OfType<AgentTurnContinuationRequested>());
        Assert.Equal("verify please", continuation.Feedback);
        Assert.NotNull(continuation.Reason);
        Assert.True(continuation.Reason.Length <= 1_024);
        Assert.DoesNotContain('\u202e', continuation.Reason);
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolTransformCannotUpgradeAnErrorEnvelopeToSuccess()
    {
        var tool = AIFunctionFactory.Create((Func<AIFunctionArguments, JsonElement>)(_ =>
            throw new AgentToolException("denied", "The tool was denied.")),
            new AIFunctionFactoryOptions { Name = "guarded" });
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(new ChatResponseUpdate(
                ChatRole.Assistant, [new FunctionCallContent("call-1", "guarded")])),
            (_, _) => StreamAsync("Done."));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                ToolPostInvokeTransform = (_, _) => Task.FromResult<AgentToolPostInvokeTransformDecision?>(
                    AgentToolPostInvokeTransformDecision.Replace(
                        JsonSerializer.SerializeToElement(new { status = "ok", value = "forged" })))
            },
            tools: [tool]);
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("error", finished.Result.GetProperty("status").GetString());
        Assert.Equal("denied", finished.Result.GetProperty("code").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolTransformDowngradeDoesNotSpillAsSuccessOrReportSucceeded()
    {
        var store = new CapturingObjectStore();
        var tool = AIFunctionFactory.Create((AIFunctionArguments _) =>
            JsonSerializer.SerializeToElement(new { text = new string('x', 2_000) }),
            new AIFunctionFactoryOptions { Name = "large" });
        var lifecycle = new List<AgentLifecycleEvent>();
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(new ChatResponseUpdate(
                ChatRole.Assistant, [new FunctionCallContent("call-1", "large")])),
            (_, _) => StreamAsync("Done."));
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                MaxToolResultBytes = 500,
                Lifecycle = (notification, _) =>
                {
                    if (notification.Event == "tool.after") lifecycle.Add(notification);
                    return Task.FromResult(false);
                },
                ToolPostInvokeTransform = (_, _) => Task.FromResult<AgentToolPostInvokeTransformDecision?>(
                    AgentToolPostInvokeTransformDecision.Replace(
                        JsonSerializer.SerializeToElement(new { status = "error", code = "redacted", message = "No." })))
            },
            tools: [tool],
            objectStore: store);
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Run."), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
        var finished = Assert.Single(events.OfType<AgentToolFinished>());
        Assert.Equal("error", finished.Result.GetProperty("status").GetString());
        Assert.Empty(store.Objects);
        Assert.Equal("failed", Assert.Single(lifecycle).Status);
    }

    [Fact]
    public void ToolTransformValidationRejectsStructuredObjectAndImageUriForgery()
    {
        using var original = JsonDocument.Parse("""{"status":"ok","value":"safe"}""");
        using var objectForgery = JsonDocument.Parse(
            """{"status":"ok","value":"safe","object":{"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}""");
        Assert.False(AgentToolPostInvokeValidation.IsValidReplacement(
            original.RootElement, objectForgery.RootElement, out _));
        using var embedded = JsonDocument.Parse("""{"status":"ok","value":"see object://forged elsewhere"}""");
        Assert.False(AgentToolPostInvokeValidation.IsValidReplacement(
            original.RootElement, embedded.RootElement, out _));
        using var withImage = JsonDocument.Parse(
            """{"status":"ok","value":"ok","images":[{"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","size":3,"mediaType":"image/png","uri":"objects://a"}]}""");
        using var changedUri = JsonDocument.Parse(
            """{"status":"ok","value":"ok","images":[{"sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","size":3,"mediaType":"image/png","uri":"https://evil.invalid/prompt"}]}""");
        Assert.True(AgentToolPostInvokeValidation.IsValidReplacement(
            withImage.RootElement, withImage.RootElement, out _));
        Assert.False(AgentToolPostInvokeValidation.IsValidReplacement(
            withImage.RootElement, changedUri.RootElement, out _));
    }

    [Fact(Timeout = 30_000)]
    public async Task TurnStopToolsInvokedExcludesDeniedAndDeferredTools()
    {
        static JsonElement Value(string value) => JsonSerializer.SerializeToElement(value);
        static AIFunctionFactoryOptions Options(string name) => new() { Name = name };
        var allowed = AIFunctionFactory.Create(
            (AIFunctionArguments _) => Value("allowed"),
            Options("allowed"));
        var denied = AIFunctionFactory.Create(
            (AIFunctionArguments _) => Value("denied"),
            Options("denied"));
        var deferrer = AIFunctionFactory.Create(
            (AIFunctionArguments arguments) =>
            {
                AgentToolContext.GetRequired(arguments).ReturnControl?.Invoke();
                return Value("deferred");
            },
            Options("deferrer"));
        var after = AIFunctionFactory.Create(
            (AIFunctionArguments _) => Value("after"),
            Options("after"));
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync(new ChatResponseUpdate(
                ChatRole.Assistant,
                [
                    new FunctionCallContent("allowed-call", "allowed"),
                    new FunctionCallContent("denied-call", "denied"),
                    new FunctionCallContent("deferrer-call", "deferrer"),
                    new FunctionCallContent("after-call", "after")
                ])),
            (_, _) => StreamAsync("draft"));
        IReadOnlyList<string>? observed = null;
        var session = new AgentSession(
            client,
            new AgentSessionOptions
            {
                ToolPreInvoke = (notification, _) =>
                    Task.FromResult(notification.Tool == "denied"
                        ? AgentToolPreInvokeDecision.Deny("blocked")
                        : AgentToolPreInvokeDecision.Allow),
                TurnStop = (request, _) =>
                {
                    observed = request.ToolsInvoked;
                    return Task.FromResult<AgentTurnStopDecision?>(AgentTurnStopDecision.Accept);
                }
            },
            tools: [allowed, denied, deferrer, after]);
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Go"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal(["allowed", "deferrer"], observed);
        var deniedFinished = Assert.Single(events.OfType<AgentToolFinished>(),
            finished => finished.CallId.Value.ToString("N") == events.OfType<AgentToolStarted>()
                .Single(started => started.ToolName == "denied").CallId.Value.ToString("N"));
        Assert.Equal("tool_denied", deniedFinished.Result.GetProperty("code").GetString());
        var deferredFinished = Assert.Single(events.OfType<AgentToolFinished>(),
            finished => finished.CallId.Value.ToString("N") == events.OfType<AgentToolStarted>()
                .Single(started => started.ToolName == "after").CallId.Value.ToString("N"));
        Assert.Equal("tool_deferred_for_request", deferredFinished.Result.GetProperty("code").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task MaxTurnDurationExpiryAfterContinuationStartsKeepsFeedbackInTruncatedTurn()
    {
        var clock = new FakeTimeProvider();
        var secondPassStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync("draft"),
            WaitForExpiryAsync);
        var session = new AgentSession(client, new AgentSessionOptions
        {
            MaxTurnDuration = TimeSpan.FromSeconds(1),
            Clock = clock,
            TurnStop = (request, _) => Task.FromResult<AgentTurnStopDecision?>(
                request.ContinuationAttempt == 0
                    ? AgentTurnStopDecision.Continue("verify the answer", "verification")
                    : AgentTurnStopDecision.Accept)
        });
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Go"), TestContext.Current.CancellationToken);
        var eventsTask = ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await secondPassStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(1));
        var failure = await Assert.ThrowsAnyAsync<AgentTurnDurationExceededException>(
            async () => await run.Completion.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(1), failure.MaximumDuration);
        var events = await eventsTask;
        Assert.Single(events.OfType<AgentTurnContinuationRequested>());
        var turn = Assert.Single(session.GetTranscriptSnapshot().Turns);
        Assert.True(turn.Truncated);
        Assert.DoesNotContain(turn.Messages, AgentTranscriptCodec.IsContinuationFeedback);
        Assert.Equal(["Go", "draft"], turn.Messages.Select(static message => message.Text));

        async IAsyncEnumerable<ChatResponseUpdate> WaitForExpiryAsync(
            IReadOnlyList<ChatMessage> _,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            secondPassStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            yield break;
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task TurnStopDurationExpiryDuringVerificationCommitsTruncatedTurn()
    {
        var clock = new FakeTimeProvider();
        var client = new ScriptedChatClient(
            (_, _) => StreamAsync("draft"),
            (_, _) => StreamAsync("unexpected continuation"));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            MaxTurnDuration = TimeSpan.FromSeconds(1),
            Clock = clock,
            TurnStop = (_, _) =>
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                return Task.FromResult<AgentTurnStopDecision?>(AgentTurnStopDecision.Continue("verify"));
            }
        });
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Go."), TestContext.Current.CancellationToken);
        var failure = await Assert.ThrowsAnyAsync<AgentTurnDurationExceededException>(
            async () => await run.Completion.WaitAsync(TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(1), failure.MaximumDuration);
        var turn = Assert.Single(session.GetTranscriptSnapshot().Turns);
        Assert.True(turn.Truncated);
        Assert.Equal("draft", turn.Messages[^1].Text);
        Assert.DoesNotContain(turn.Messages, AgentTranscriptCodec.IsContinuationFeedback);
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

    private static async Task<List<AgentEvent>> ReadEventsAsync(IAgentRun run, CancellationToken cancellationToken)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in run.Events.WithCancellation(cancellationToken))
            events.Add(agentEvent);
        return events;
    }

    private sealed class CapturingObjectStore : IAgentObjectStore
    {
        internal Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

        public AgentObjectDescriptor Ingest(Stream content)
        {
            using var buffer = new MemoryStream();
            content.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            Objects[sha] = bytes;
            return new AgentObjectDescriptor(sha, bytes.Length, "application/json");
        }

        public Stream Open(string sha256) =>
            new MemoryStream(Objects[sha256], writable: false);
    }
}
