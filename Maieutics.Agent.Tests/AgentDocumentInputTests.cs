using System.Security.Cryptography;
using Microsoft.Extensions.AI;

namespace Maieutics.Agent.Tests;

/// <summary>PDF attachments are bounded, capability-gated inputs that project to native
/// provider content while the canonical transcript keeps only the blob reference.</summary>
public sealed class AgentDocumentInputTests
{
    private static readonly byte[] Pdf = "%PDF-1.7\nfixture document\n%%EOF\n"u8.ToArray();

    [Fact(Timeout = 30_000)]
    public async Task DocumentAttachmentReachesTheProviderRequestAsNativeContent()
    {
        var store = new InMemoryObjectStore();
        var reference = Ingest(store, Pdf);
        var client = new ScriptedChatClient((_, _) => StreamAsync("read the document"));
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions(),
                capabilities: AgentModelCapabilities.StreamingText |
                              AgentModelCapabilities.FunctionCalling |
                              AgentModelCapabilities.DocumentInput)),
            objectStore: store);

        await using var run = await session.StartTurnAsync(
            new AgentTurn([AgentBlobContent.Create(reference)]),
            TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var projected = Assert.Single(client.Requests);
        var content = Assert.Single(projected.SelectMany(static message => message.Contents)
            .OfType<DataContent>());
        Assert.Equal("application/pdf", content.MediaType);
        Assert.Equal(Pdf, content.Data.ToArray());
        Assert.DoesNotContain(session.GetTranscriptSnapshot().Turns.SelectMany(turn => turn.Messages)
            .SelectMany(message => message.Contents), static item =>
            item is DataContent data && data.MediaType == "application/pdf");
    }

    [Fact(Timeout = 30_000)]
    public async Task DocumentAttachmentRequiresTheDocumentInputCapability()
    {
        var store = new InMemoryObjectStore();
        var reference = Ingest(store, Pdf);
        var client = new ScriptedChatClient((_, _) => StreamAsync("unused"));
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions(),
                capabilities: AgentModelCapabilities.StreamingText | AgentModelCapabilities.FunctionCalling)),
            objectStore: store);

        var exception = await Assert.ThrowsAsync<AgentModelCapabilityException>(() =>
            session.StartTurnAsync(
                new AgentTurn([AgentBlobContent.Create(reference)]),
                TestContext.Current.CancellationToken));

        Assert.Equal(AgentModelCapabilities.DocumentInput, exception.RequiredCapability);
        Assert.Empty(client.Requests);
        Assert.Empty(session.GetTranscriptSnapshot().Turns);
    }

    [Fact(Timeout = 30_000)]
    public async Task DocumentAttachmentRejectsAnOversizedPayload()
    {
        var store = new InMemoryObjectStore();
        var oversized = new byte[AgentMedia.MaximumDocumentBytes + 1];
        "%PDF-1.7\n"u8.CopyTo(oversized);
        var reference = Ingest(store, oversized);
        var session = DocumentSession(store);

        var exception = await Assert.ThrowsAsync<AgentAttachmentLimitExceededException>(() =>
            session.StartTurnAsync(
                new AgentTurn([AgentBlobContent.Create(reference)]),
                TestContext.Current.CancellationToken));

        Assert.Equal(nameof(AgentMedia.MaximumDocumentBytes), exception.LimitName);
        Assert.Equal(AgentMedia.MaximumDocumentBytes + 1L, exception.Actual);
    }

    [Fact(Timeout = 30_000)]
    public async Task DocumentAttachmentRejectsMoreThanThePerRequestCount()
    {
        var store = new InMemoryObjectStore();
        var contents = new List<AIContent>();
        for (var index = 0; index < AgentMedia.MaximumDocuments + 1; index++)
        {
            var bytes = new byte[Pdf.Length + 1];
            Pdf.CopyTo(bytes, 0);
            bytes[^1] = (byte)index;
            contents.Add(AgentBlobContent.Create(Ingest(store, bytes)));
        }

        var session = DocumentSession(store);

        var exception = await Assert.ThrowsAsync<AgentAttachmentLimitExceededException>(() =>
            session.StartTurnAsync(
                new AgentTurn([.. contents]),
                TestContext.Current.CancellationToken));

        Assert.Equal(nameof(AgentMedia.MaximumDocuments), exception.LimitName);
        Assert.Equal(AgentMedia.MaximumDocuments + 1L, exception.Actual);
    }

    [Fact(Timeout = 30_000)]
    public async Task ImageProjectionIsUnchangedWhenOnlyImageInputIsDeclared()
    {
        var store = new InMemoryObjectStore();
        byte[] image = [137, 80, 78, 71, 13, 10, 26, 10, 1];
        var reference = Ingest(store, image, "image/png");
        var client = new ScriptedChatClient((_, _) => StreamAsync("seen"));
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions(),
                capabilities: AgentModelCapabilities.StreamingText |
                              AgentModelCapabilities.FunctionCalling |
                              AgentModelCapabilities.ImageInput)),
            objectStore: store);

        await using var run = await session.StartTurnAsync(
            new AgentTurn([AgentBlobContent.Create(reference)]),
            TestContext.Current.CancellationToken);
        await ReadEventsAsync(run, TestContext.Current.CancellationToken);
        await run.Completion.WaitAsync(TestContext.Current.CancellationToken);

        var content = Assert.Single(Assert.Single(client.Requests)
            .SelectMany(static message => message.Contents).OfType<DataContent>());
        Assert.Equal("image/png", content.MediaType);
        Assert.Equal(image, content.Data.ToArray());
    }

    private static AgentSession DocumentSession(IAgentObjectStore store)
    {
        var client = new ScriptedChatClient((_, _) => StreamAsync("unused"));
        return new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions(),
                capabilities: AgentModelCapabilities.StreamingText |
                              AgentModelCapabilities.FunctionCalling |
                              AgentModelCapabilities.DocumentInput)),
            objectStore: store);
    }

    private static AgentObjectDescriptor Ingest(
        InMemoryObjectStore store,
        byte[] bytes,
        string mediaType = "application/pdf")
    {
        return store.Ingest(new MemoryStream(bytes)) with { MediaType = mediaType, Name = "fixture.pdf" };
    }

    private static async Task ReadEventsAsync(IAgentRun run, CancellationToken cancellationToken)
    {
        await foreach (var _ in run.Events.WithCancellation(cancellationToken)) { }
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private sealed class InMemoryObjectStore : IAgentObjectStore
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);

        public AgentObjectDescriptor Ingest(Stream content)
        {
            using var buffer = new MemoryStream();
            content.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            lock (_gate) _objects[sha256] = bytes;
            return new AgentObjectDescriptor(sha256, bytes.Length);
        }

        public Stream Open(string sha256)
        {
            lock (_gate)
                return new MemoryStream(_objects.TryGetValue(sha256, out var bytes)
                    ? bytes
                    : throw new FileNotFoundException());
        }
    }
}
