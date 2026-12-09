using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent.Tests;

public sealed class AgentOutputTargetTests
{
    [Theory(Timeout = 30_000)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HumanTargetReadabilityIsReportedIndependentlyOfTheGeneratingModel(bool images, bool vision)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var imageTool = AIFunctionFactory.Create((AIFunctionArguments arguments) =>
        {
            AgentToolContext.GetRequired(arguments).AttachImage(new AgentObjectDescriptor(new string('a', 64), 8, "image/png"));
            return JsonSerializer.SerializeToElement("image");
        }, new AIFunctionFactoryOptions { Name = "image" });
        using var client = new ScriptedChatClient(
            (_, _) => Update(new ChatResponseUpdate(ChatRole.Assistant,
                [new FunctionCallContent("image", "image", new Dictionary<string, object?>())])),
            (_, _) => Answer("done"));
        var options = new AgentSessionOptions { SystemPrompt = "Base", OutputTarget = AgentOutputTarget.Human(images) };
        var capabilities = AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;
        if (vision) capabilities |= AgentModelCapabilities.ImageInput;
        var session = new AgentSession(new FixedProfileProvider(new AgentRunProfile(client, options, capabilities: capabilities, tools: [imageTool])));

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("Show image"), budget.Token);
        var events = new List<AgentEvent>();
        await foreach (var item in run.Events.WithCancellation(budget.Token)) events.Add(item);
        await run.Completion.WaitAsync(budget.Token);

        var instruction = TargetInstruction(client.Requests[0]);
        Assert.Contains("Target: human.", instruction);
        Assert.Contains(images ? "Images: supported." : "Images: not supported.", instruction);
        Assert.Equal(instruction, TargetInstruction(client.Requests[1]));
        Assert.Equal(images, Assert.Single(events.OfType<AgentToolFinished>()).SupportsImageDelivery);
        Assert.All(client.Instructions, value => Assert.Equal("Base", value));
        Assert.Empty(options.SystemInstructions);
        Assert.DoesNotContain(session.GetTranscriptSnapshot().Turns.SelectMany(turn => turn.Messages), message => message.Role == ChatRole.System);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ChildReportsTheParentModelsReadabilityAndDetachedRunHasItsOwnTarget(bool vision, bool humanImages)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        var spawn = AIFunctionFactory.Create(async (AIFunctionArguments arguments, CancellationToken token) =>
        {
            var child = await AgentSubagentContext.GetRequired(arguments).StartChildAsync(
                new AgentSubagentSpec { Input = "child", Tools = [] }, token);
            await child.Completion.WaitAsync(token);
            return JsonSerializer.SerializeToElement("done");
        }, new AIFunctionFactoryOptions { Name = "spawn" });
        using var client = new ScriptedChatClient(
            (_, _) => Update(new ChatResponseUpdate(ChatRole.Assistant,
                [new FunctionCallContent("spawn", "spawn", new Dictionary<string, object?>())])),
            (_, _) => Answer("child report"),
            (_, _) => Answer("parent report"),
            (_, _) => Answer("detached report"));
        var options = new AgentSessionOptions
        {
            OutputTarget = AgentOutputTarget.Human(humanImages),
            Subagents = new AgentSubagentOptions { MaxDepth = 1, EventSink = new Sink() }
        };
        var capabilities = AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;
        if (vision) capabilities |= AgentModelCapabilities.ImageInput;
        var profile = new FixedProfileProvider(new AgentRunProfile(client, options, capabilities: capabilities, tools: [spawn]));
        var session = new AgentSession(profile);

        await DriveAsync(session, budget.Token);
        var detached = new AgentSession(profile) { IsDetachedChild = true };
        await DriveAsync(detached, budget.Token);

        Assert.Contains("Target: human.", TargetInstruction(client.Requests[0]));
        var childInstruction = TargetInstruction(client.Requests[1]);
        Assert.Contains("Target: parent agent model.", childInstruction);
        Assert.Contains(vision ? "Images: supported." : "Images: not supported.", childInstruction);
        Assert.Equal(TargetInstruction(client.Requests[0]), TargetInstruction(client.Requests[2]));
        var detachedInstruction = TargetInstruction(client.Requests[3]);
        Assert.Contains("Target: unattended consumer.", detachedInstruction);
        Assert.Contains("Images: not supported.", detachedInstruction);
        Assert.Contains("Structured data: supported.", detachedInstruction);
    }

    [Fact]
    public void DocumentReadabilityFollowsTheTargetCapability()
    {
        var documentModel = AgentOutputTarget.ParentModel(
            AgentModelCapabilities.StreamingText | AgentModelCapabilities.DocumentInput);
        var imageOnlyModel = AgentOutputTarget.ParentModel(
            AgentModelCapabilities.StreamingText | AgentModelCapabilities.ImageInput);

        Assert.Contains("Documents: supported.", documentModel.Instructions);
        Assert.Contains("Documents: not supported.", imageOnlyModel.Instructions);
        Assert.Contains("Documents: supported.", AgentOutputTarget.Human(true, documents: true).Instructions);
        Assert.Contains("Documents: not supported.", AgentOutputTarget.Human(true).Instructions);
        Assert.Contains("Documents: not supported.", AgentOutputTarget.Unattended.Instructions);
    }

    [Fact(Timeout = 30_000)]
    public async Task TargetInstructionParticipatesInTheAggregateInstructionBudget()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        using var client = new ScriptedChatClient();
        var target = AgentOutputTarget.Human(true);
        var session = new AgentSession(client, new AgentSessionOptions
        {
            OutputTarget = target, SystemPrompt = "Base", MaxInstructionCharacters = target.Instructions.Length + 3
        });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => session.StartTurnAsync(AgentTurn.FromText("probe"), budget.Token));

        Assert.Empty(client.Requests);
        Assert.Empty(session.GetTranscriptSnapshot().Turns);
    }

    private static string TargetInstruction(IReadOnlyList<ChatMessage> messages) =>
        Assert.Single(messages, message => message.Role == ChatRole.System &&
            message.Text.StartsWith("Output target capabilities for this run:", StringComparison.Ordinal)).Text;

    private static async Task DriveAsync(AgentSession session, CancellationToken token)
    {
        await using var run = await session.StartTurnAsync(AgentTurn.FromText("parent"), token);
        await foreach (var unused in run.Events.WithCancellation(token)) { }
        await run.Completion.WaitAsync(token);
    }

    private static IAsyncEnumerable<ChatResponseUpdate> Answer(string text) => Update(new ChatResponseUpdate(ChatRole.Assistant, text));

    private static async IAsyncEnumerable<ChatResponseUpdate> Update(ChatResponseUpdate update)
    {
        yield return update;
        await Task.CompletedTask;
    }

    private sealed class Sink : IAgentSubagentEventSink
    {
        public ValueTask OnSubagentEventAsync(
            AgentSessionId ownerSessionId,
            AgentRunId? ownerRunId,
            AgentSessionId childSessionId,
            AgentEvent agentEvent,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
