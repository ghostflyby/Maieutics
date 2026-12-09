using System.Text;
using Maieutics.Agent;
using Maieutics.Persistence;
using Maieutics.Providers.Anthropic;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

/// <summary>A PDF attachment entering a turn reaches a document-capable provider as a native
/// document block while the canonical transcript keeps only the object reference.</summary>
public sealed class NativeDocumentProjectionTests
{
    [Fact(Timeout = 30_000)]
    public async Task AgentPdfAttachmentReachesAnthropicAsADocumentBlock()
    {
        var token = TestContext.Current.CancellationToken;
        using var objects = TemporaryWorkspace.Create();
        var store = new ObjectStore(objects.Path);
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.7\nfixture document\n%%EOF\n");
        var ingested = store.Ingest(new MemoryStream(pdf));
        var descriptor = new AgentObjectDescriptor(
            ingested.Sha256, ingested.Size, "application/pdf", "fixture.pdf");
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.Anthropic, ProviderGateMode.Scripted,
            model: "claude-test", answer: "read the document");
        using var client = AnthropicChatClientFactory.Create(
            "claude-test", new AnthropicSourceOptions("test-key", provider.Endpoint));
        var session = new AgentSession(
            new FixedProfileProvider(new AgentRunProfile(
                client,
                new AgentSessionOptions(),
                capabilities: AgentModelCapabilities.StreamingText |
                              AgentModelCapabilities.FunctionCalling |
                              AgentModelCapabilities.DocumentInput)),
            objectStore: store);

        await using var run = await session.StartTurnAsync(
            new AgentTurn([AgentBlobContent.Create(descriptor)]), token);
        await foreach (var _ in run.Events.WithCancellation(token)) { }
        await run.Completion.WaitAsync(token);

        var body = await provider.RequestBodyAsync(token);
        var block = body.GetProperty("messages")[0].GetProperty("content")[0];
        Assert.Equal("document", block.GetProperty("type").GetString());
        Assert.Equal("application/pdf", block.GetProperty("source").GetProperty("media_type").GetString());
        Assert.Equal(Convert.ToBase64String(pdf),
            block.GetProperty("source").GetProperty("data").GetString());
        Assert.DoesNotContain(session.GetTranscriptSnapshot().Turns.SelectMany(turn => turn.Messages)
            .SelectMany(message => message.Contents), static content =>
            content is DataContent data && data.MediaType == "application/pdf");
    }
}
