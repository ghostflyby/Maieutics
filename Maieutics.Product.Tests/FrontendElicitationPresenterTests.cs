using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;

namespace Maieutics.Product.Tests;

public sealed class FrontendElicitationPresenterTests
{
    private static FrontendElicitationPresenter CreatePresenter(RecordingFramePublisher publisher) =>
        new(
            publisher,
            new FrontendFormModelHost(
                new FrontendCommRouter((_, _, _) => ValueTask.CompletedTask),
                publisher),
            new AgentRequestRegistry(TimeProvider.System));

    private static McpElicitationRequest BuildRequest()
    {
        using var document = JsonDocument.Parse(
            """{"type":"object","properties":{"token":{"type":"string"}}}""");
        return new McpElicitationRequest(
            "srv",
            AgentSessionId.Create().Value.ToString("N"),
            "Provide the token",
            document.RootElement.Clone(),
            Password: false);
    }

    [Fact(Timeout = 30_000)]
    public async Task McpChildElicitationUsesOnlyItsBoundParent()
    {
        var token = TestContext.Current.CancellationToken;
        var publisher = new RecordingFramePublisher();
        var registry = new AgentRequestRegistry(TimeProvider.System);
        var presenter = new FrontendElicitationPresenter(publisher,
            new FrontendFormModelHost(new FrontendCommRouter((_, _, _) => ValueTask.CompletedTask), publisher), registry);
        var parent = new AgentParentRun(AgentSessionId.Create(), AgentRunId.Create(), 262_144);
        var child = new AgentToolContext(AgentSessionId.Create(), AgentRunId.Create(), AgentToolCallId.Create(),
            static (_, _) => ValueTask.CompletedTask)
        { ParentRun = parent, MaxToolResultBytes = 262_144 };
        var coordinator = new McpElicitationCoordinator(presenter, NullLogger.Instance);
        coordinator.RegisterCall(child.CallId, child.SessionId, child);
        var request = new ElicitRequestParams
        {
            Message = "Choose a branch",
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = { ["name"] = new ElicitRequestParams.StringSchema() }
            }
        };
        var pending = coordinator.HandleElicitationAsync("catalog", request, token);
        var entry = Assert.Single(registry.List(parent.RunId, 0)).Request;
        Assert.Equal("elicitation", entry.Kind);
        Assert.Equal("catalog", entry.ServerId);
        Assert.Empty(publisher.Published);
        using var parsed = JsonDocument.Parse("""{"name":"main"}""");
        Assert.Equal("not_recipient", registry.AnswerRun(child.RunId, entry.RequestId, "accept", parsed.RootElement));
        Assert.Null(registry.AnswerRun(parent.RunId, entry.RequestId, "accept", parsed.RootElement));
        Assert.Equal("accept", (await pending).Action);

        var refused = await presenter.PresentAsync(BuildRequest() with { Caller = child, Password = true }, token);
        Assert.Equal("cancel", refused.Action);
        request.Mode = "url";
        Assert.Equal("cancel", (await coordinator.HandleElicitationAsync("catalog", request, token)).Action);
        Assert.Empty(registry.List(parent.RunId, 0));
    }

    [Fact(Timeout = 30_000)]
    public async Task PresentPublishesFrameAndAcceptCompletesWithObjectContent()
    {
        var publisher = new RecordingFramePublisher();
        var presenter = CreatePresenter(publisher);
        var session = AgentSessionId.Create();

        var wait = presenter.PresentAsync(
            new McpElicitationRequest(session.Value.ToString("N"), session.Value.ToString("N"), "msg", null, false),
            TestContext.Current.CancellationToken);

        // The frame is published synchronously before the await, and this request carries
        // no schema, so only the input.request frame is published. The signal makes the
        // observation deterministic without a settle window.
        await publisher.WaitForCountAsync(1, TestContext.Current.CancellationToken);
        var (publishedSession, type, data) = Assert.Single(publisher.Published);
        Assert.Equal(session.Value, publishedSession.Value);
        Assert.Equal("input.request", type);
        var payload = JsonSerializer.Deserialize<JsonElement>(data.GetRawText());
        Assert.Equal("msg", payload.GetProperty("prompt").GetString());
        Assert.Equal(session.Value.ToString("N"), payload.GetProperty("serverId").GetString());

        Assert.True(presenter.TryCompleteInput(
            payload.GetProperty("requestId").GetString()!,
            null,
            """{"token":"t0k"}"""));

        var answer = await wait;
        Assert.Equal("accept", answer.Action);
        Assert.Equal("""{"token":"t0k"}""", answer.ContentJson);
    }

    [Fact(Timeout = 30_000)]
    public async Task DeclineAnswersWithoutContentAndSecondCompletionFails()
    {
        var publisher = new RecordingFramePublisher();
        var presenter = CreatePresenter(publisher);

        var wait = presenter.PresentAsync(BuildRequest(), TestContext.Current.CancellationToken);
        await publisher.WaitForCountAsync(1, TestContext.Current.CancellationToken);
        var requestId = JsonSerializer
            .Deserialize<JsonElement>(publisher.Single("input.request").Data.GetRawText())
            .GetProperty("requestId").GetString()!;

        Assert.True(presenter.TryCompleteInput(requestId, "decline", ""));

        var answer = await wait;
        Assert.Equal("decline", answer.Action);
        Assert.Null(answer.ContentJson);
        Assert.False(presenter.TryCompleteInput(requestId, "accept", "{}"));
    }

    [Fact(Timeout = 30_000)]
    public async Task NonObjectAcceptValueIsDowngradedToCancel()
    {
        var publisher = new RecordingFramePublisher();
        var presenter = CreatePresenter(publisher);

        var wait = presenter.PresentAsync(BuildRequest(), TestContext.Current.CancellationToken);
        await publisher.WaitForCountAsync(1, TestContext.Current.CancellationToken);
        var requestId = JsonSerializer
            .Deserialize<JsonElement>(publisher.Single("input.request").Data.GetRawText())
            .GetProperty("requestId").GetString()!;

        Assert.True(presenter.TryCompleteInput(requestId, null, "just text"));

        var answer = await wait;
        Assert.Equal("cancel", answer.Action);
        Assert.Null(answer.ContentJson);
    }

    [Fact(Timeout = 30_000)]
    public async Task UnpublishableSessionAnswersCancelImmediately()
    {
        var presenter = CreatePresenter(new RecordingFramePublisher(publishable: false));

        var answer = await presenter.PresentAsync(BuildRequest(), TestContext.Current.CancellationToken);

        Assert.Equal("cancel", answer.Action);
    }
}
