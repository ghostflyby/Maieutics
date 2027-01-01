using System.Text.Json;
using Maieutics.Testing;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent.Tests;

public sealed class AgentRuntimeNotificationTests
{
    private sealed class Source(string name) : IAgentRuntimeStateSource
    {
        public string Name => name;
        internal int Version { get; set; }
        internal bool Failing { get; set; }
        internal List<AgentSessionId> Owners { get; } = [];

        public AgentRuntimeState Capture(AgentSessionId sessionId, string? previousRevision)
        {
            Owners.Add(sessionId);
            if (Failing) throw new JsonException("private error");
            return new AgentRuntimeState($"private-{Version}", $"State {Version}");
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task FailedSourceAfterToolDoesNotRollbackOrSilenceOtherSourcesAndReportsRecovery()
    {
        var files = new Source("files");
        var services = new Source("services");
        var tool = AIFunctionFactory.Create((AIFunctionArguments _) =>
        {
            files.Failing = true;
            return JsonSerializer.SerializeToElement(++services.Version);
        }, new AIFunctionFactoryOptions { Name = "change" });
        using var client = new ScriptedChatClient(
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("call", "change")])),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, "done")),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, "still down")),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, "recovered")));
        var session = new AgentSession(client, new AgentSessionOptions { RuntimeStateSources = [files, services] },
            tools: [tool]);
        var token = TestContext.Current.CancellationToken;
        await RunAsync(session, token);
        Assert.Single(session.GetTranscriptSnapshot().Turns);
        var request = client.Requests[1];
        Assert.Equal(ChatRole.Tool, request[^3].Role);
        Assert.Contains("unavailable", request[^2].Text);
        Assert.DoesNotContain("private error", request[^2].Text);
        Assert.EndsWith("State 1", request[^1].Text);
        Assert.Empty((await RunAsync(session, token)).OfType<AgentRuntimeNotification>());
        files.Failing = false;
        var restored = Assert.Single((await RunAsync(session, token)).OfType<AgentRuntimeNotification>());
        Assert.EndsWith("State 0", restored.Text);
    }

    [Fact(Timeout = 30_000)]
    public async Task NotificationsFollowCompleteToolBatchesAndRemainAtTheSameReplayPosition()
    {
        var files = new Source("files");
        var services = new Source("services");
        var tool = AIFunctionFactory.Create((AIFunctionArguments _) => JsonSerializer.SerializeToElement(++files.Version),
            new AIFunctionFactoryOptions { Name = "change" });
        using var client = new ScriptedChatClient(
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant,
                [new FunctionCallContent("first", "change"), new FunctionCallContent("second", "change")])),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("third", "change")])),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, "done")),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, "next")));
        var session = new AgentSession(client, new AgentSessionOptions
        {
            SystemInstructions = ["fixed"],
            RuntimeStateSources = [files, services]
        }, tools: [tool]);

        var token = TestContext.Current.CancellationToken;
        var events = await RunAsync(session, token);
        Assert.Equal(4, events.OfType<AgentRuntimeNotification>().Count());
        Assert.Equal(3, files.Owners.Count);
        Assert.All(files.Owners, owner => Assert.Equal(session.Id, owner));
        var first = client.Requests[0];
        Assert.Equal([ChatRole.System, ChatRole.User, ChatRole.User, ChatRole.User],
            first.Select(static message => message.Role));
        Assert.Equal("fixed", first[0].Text);
        Assert.Equal("question", first[1].Text);
        Assert.Contains("files", first[2].Text);
        Assert.Contains("services", first[3].Text);
        Assert.Equal(["first", "second"], client.Requests[1].SkipLast(1)
            .SelectMany(static message => message.Contents).OfType<FunctionResultContent>()
            .Select(static result => result.CallId));
        Assert.EndsWith("State 2", client.Requests[1][^1].Text);
        Assert.EndsWith("State 3", client.Requests[2][^1].Text);
        Assert.Equal(client.Requests[1].Select(static message => (message.Role, message.Text)),
            client.Requests[2].Take(client.Requests[1].Count).Select(static message => (message.Role, message.Text)));
        var turn = Assert.Single(session.GetTranscriptSnapshot().Turns);
        var notices = turn.Messages.Where(static m => AgentRuntimeNotifications.SourceOf(m) is not null).ToArray();
        Assert.Equal(4, notices.Length);
        Assert.All(notices, message => Assert.Single(Assert.IsType<AdditionalPropertiesDictionary>(message.AdditionalProperties)));
        Assert.Empty((await RunAsync(session, token)).OfType<AgentRuntimeNotification>());
        Assert.Equal(notices.Select(static message => message.Text),
            client.Requests[3].Where(static m => m.Text.StartsWith("[Runtime notification", StringComparison.Ordinal))
                .Select(static m => m.Text));
        Assert.All(client.Requests.SelectMany(static request => request).Where(static m => m.Role == ChatRole.User),
            message => Assert.Null(AgentRuntimeNotifications.SourceOf(message)));
    }

    [Fact(Timeout = 30_000)]
    public async Task RollbackAndHistoryEvictionDoNotLoseStateOrShareItBetweenSessions()
    {
        var source = new Source("files");
        using var client = new ScriptedChatClient(
            (_, _) => throw new InvalidOperationException("failed"),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, "ok")),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, "ok")),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, "ok")),
            (_, _) => Reply(new ChatResponseUpdate(ChatRole.Assistant, "ok")));
        var options = new AgentSessionOptions { MaxRetainedTurns = 1, RuntimeStateSources = [source] };
        var session = new AgentSession(client, options);
        var token = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<AgentProviderException>(() => RunAsync(session, token));
        Assert.Empty(session.GetTranscriptSnapshot().Turns);
        Assert.Single((await RunAsync(session, token)).OfType<AgentRuntimeNotification>());
        Assert.Empty((await RunAsync(session, token)).OfType<AgentRuntimeNotification>());
        Assert.Single((await RunAsync(session, token)).OfType<AgentRuntimeNotification>());
        var other = new AgentSession(client, options);
        Assert.Single((await RunAsync(other, token)).OfType<AgentRuntimeNotification>());
        Assert.Equal(other.Id, source.Owners[^1]);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> Reply(ChatResponseUpdate update)
    {
        await Task.Yield();
        yield return update;
    }

    private static async Task<List<AgentEvent>> RunAsync(AgentSession session, CancellationToken token)
    {
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("question"), token);
        var events = new List<AgentEvent>();
        await foreach (var item in run.Events.WithCancellation(token)) events.Add(item);
        await run.Completion.WaitAsync(token);
        return events;
    }
}
