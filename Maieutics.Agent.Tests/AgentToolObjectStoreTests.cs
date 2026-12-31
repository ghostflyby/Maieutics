using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ScriptedChatClient = Maieutics.Testing.ScriptedChatClient;

namespace Maieutics.Agent.Tests;

/// <summary>Tool results exceeding the inline envelope limit are stored whole in the object
/// store and replaced by a truncated preview envelope; without an object store the original
/// typed limit failure applies.</summary>
public sealed class AgentToolObjectStoreTests
{
    [Fact(Timeout = 30_000)]
    public async Task OversizedSuccessResultIsStoredWholeAndReplacedByATruncatedEnvelope()
    {
        var store = new InMemoryObjectStore();
        var tool = CreateTool("big", static () =>
            JsonSerializer.SerializeToElement(new string('x', 4_096)));
        var session = new AgentSession(
            new ScriptedChatClient(
                (_, _) => StreamAsync(ToolCallUpdate("call-1", "big")),
                (_, _) => StreamAsync(Text("The oversized result was stored."))),
            options: new AgentSessionOptions { MaxToolResultBytes = 512 },
            tools: [tool],
            objectStore: store);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("call big"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Single(store.Objects);
        var finished = events.OfType<AgentToolFinished>().Single();
        Assert.True(finished.Result.GetProperty("truncated").GetBoolean());
        var sha = finished.Result.GetProperty("object").GetProperty("sha256").GetString();
        Assert.NotNull(sha);
        Assert.True(store.Objects.ContainsKey(sha));
        Assert.True(store.Objects[sha].Count() > 512);
        Assert.Contains(new string('x', 4_096), Encoding.UTF8.GetString(store.Objects[sha]));
        Assert.Contains("truncated", finished.Result.GetProperty("value").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task OversizedResultWithoutObjectStoreFailsWithTheTypedLimit()
    {
        var tool = CreateTool("big", static () =>
            JsonSerializer.SerializeToElement(new string('x', 4_096)));
        var session = new AgentSession(
            new ScriptedChatClient((_, _) => StreamAsync(ToolCallUpdate("call-1", "big"))),
            options: new AgentSessionOptions { MaxToolResultBytes = 512 },
            tools: [tool]);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("call big"), TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);

        await Assert.ThrowsAnyAsync<AgentToolLimitExceededException>(async () => { await run.Completion.WaitAsync(TestContext.Current.CancellationToken); });
    }

    [Fact(Timeout = 30_000)]
    public async Task SmallResultsStayInline()
    {
        var store = new InMemoryObjectStore();
        var tool = CreateTool("echo", static () => JsonSerializer.SerializeToElement("small"));
        var session = new AgentSession(
            new ScriptedChatClient(
                (_, _) => StreamAsync(ToolCallUpdate("call-1", "echo")),
                (_, _) => StreamAsync(Text("Done."))),
            options: new AgentSessionOptions { MaxToolResultBytes = 512 },
            tools: [tool],
            objectStore: store);

        await using var run = await session.StartTurnAsync(AgentTurn.FromText("call echo"), TestContext.Current.CancellationToken);
        var events = await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Empty(store.Objects);
        var finished = events.OfType<AgentToolFinished>().Single();
        Assert.Equal("small", finished.Result.GetProperty("value").GetString());
        Assert.False(finished.Result.TryGetProperty("truncated", out _));
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImageToolResultsReplayReferencesAndProjectOnlyForVision(bool vision)
    {
        var token = TestContext.Current.CancellationToken;
        var store = new InMemoryObjectStore();
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3];
        using var stream = new MemoryStream(bytes);
        var image = store.Ingest(stream) with { MediaType = "image/png", Name = "workspace://local/probe.png" };
        var tool = AIFunctionFactory.Create((AIFunctionArguments arguments) =>
        {
            AgentToolContext.GetRequired(arguments).AttachImage(image);
            return JsonSerializer.SerializeToElement("image");
        }, new AIFunctionFactoryOptions { Name = "read_image" });
        using var client = new ScriptedChatClient(
            (_, _) => StreamAsync(ToolCallUpdate("image-1", "read_image")),
            (_, _) => StreamAsync(Text("Seen.")),
            (_, _) => StreamAsync(Text("Replayed.")));
        var capabilities = AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling;
        if (vision) capabilities |= AgentModelCapabilities.ImageInput;
        var session = new AgentSession(new FixedProfileProvider(
            new AgentRunProfile(client, new AgentSessionOptions(), capabilities: capabilities, tools: [tool])),
            objectStore: store);
        for (var index = 0; index < 2; index++)
        {
            await using var run = await session.StartTurnAsync(AgentTurn.FromText("Read image"), token);
            await ReadEventsAsync(run, token);
            await run.Completion.WaitAsync(token);
        }

        Assert.Equal(image.Sha256, Assert.Single(
            AgentTranscriptCodec.CollectObjectReferences(session.GetTranscriptSnapshot().Turns[0].Messages)));
        Assert.All(client.Requests.Skip(1), request =>
        {
            var content = request.SelectMany(message => message.Contents).OfType<DataContent>().ToArray();
            if (vision) Assert.Equal(bytes, Assert.Single(content).Data.ToArray());
            else Assert.Empty(content);
        });
        Assert.DoesNotContain(session.GetTranscriptSnapshot().Turns.SelectMany(turn => turn.Messages)
            .SelectMany(message => message.Contents), item => item is DataContent);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(9, 4)]
    [InlineData(4 * 1024 * 1024, 3)]
    public async Task ImageBudgetPrioritizesRecentReferencesAndRetainsToolOrder(int size, int count)
    {
        var store = new InMemoryObjectStore();
        using var envelope = JsonDocument.Parse("""{"status":"ok"}""");
        var messages = new List<ChatMessage>();
        var digests = new List<string>();
        for (var index = 0; index < 5; index++)
        {
            var bytes = new byte[size];
            new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(bytes, 0);
            bytes[^1] = (byte)index;
            using var stream = new MemoryStream(bytes);
            var image = store.Ingest(stream) with { MediaType = "image/png" };
            digests.Add(image.Sha256);
            messages.Add(new ChatMessage(ChatRole.Tool,
                [new FunctionResultContent($"call-{index}", AgentMedia.AddReferences(envelope.RootElement, [image]))]));
        }

        var cache = new AgentMedia.MediaCache();
        var text = new[] { new ChatMessage(ChatRole.User, "text") };
        Assert.Same(text, await AgentMedia.ProjectAsync(text, store, true, false,
            TestContext.Current.CancellationToken, cache));
        await AgentMedia.ProjectAsync(messages, store, true, false, TestContext.Current.CancellationToken, cache);
        store.Objects.Clear();
        var projected = await AgentMedia.ProjectAsync(
            messages, store, supportsImages: true, supportsDocuments: false,
            TestContext.Current.CancellationToken, cache);

        Assert.Equal(digests, projected.Take(5).SelectMany(AgentMedia.References).Select(image => image.Sha256));
        var attachmentMessage = Assert.Single(projected.Skip(5));
        Assert.Equal(ChatRole.User, attachmentMessage.Role);
        Assert.Equal(Enumerable.Range(5 - count, count).Select(index => (byte)index),
            attachmentMessage.Contents.OfType<DataContent>().Select(content => content.Data.Span[^1]));
        Assert.All(messages, message => Assert.Single(message.Contents));
    }

    private static async Task<List<AgentEvent>> ReadEventsAsync(
        IAgentRun run,
        CancellationToken cancellationToken)
    {
        var events = new List<AgentEvent>();
        await foreach (var agentEvent in run.Events.WithCancellation(cancellationToken))
            events.Add(agentEvent);

        return events;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(params ChatResponseUpdate[] updates)
    {
        foreach (var update in updates)
        {
            await Task.Yield();
            yield return update;
        }
    }

    private static ChatResponseUpdate Text(string text) => new(ChatRole.Assistant, text);

    private static ChatResponseUpdate ToolCallUpdate(string callId, string name)
    {
        return new ChatResponseUpdate(
            ChatRole.Assistant,
            [new FunctionCallContent(callId, name, new Dictionary<string, object?>())]);
    }

    private static AIFunction CreateTool(string name, Func<JsonElement?> invoke)
    {
        return AIFunctionFactory.Create(
            (CancellationToken cancellationToken) =>
            {
                _ = cancellationToken;
                return new ValueTask<JsonElement?>(invoke());
            },
            new AIFunctionFactoryOptions { Name = name });
    }

    private sealed class InMemoryObjectStore : IAgentObjectStore
    {
        private readonly Lock _gate = new();

        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

        public AgentObjectDescriptor Ingest(Stream content)
        {
            using var buffer = new MemoryStream();
            content.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            lock (_gate) Objects[sha256] = bytes;
            return new AgentObjectDescriptor(sha256, bytes.Length);
        }

        public Stream Open(string sha256)
        {
            lock (_gate)
            {
                if (!Objects.TryGetValue(sha256, out var bytes))
                    throw new FileNotFoundException($"Object '{sha256}' is not present.", sha256);

                return new MemoryStream(bytes, writable: false);
            }
        }
    }
}
