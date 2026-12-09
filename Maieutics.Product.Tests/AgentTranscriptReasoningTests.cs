using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

/// <summary>Provider reasoning survives the canonical transcript with its opaque protected data
/// while the public projection keeps it private.</summary>
public sealed class AgentTranscriptReasoningTests
{
    [Fact]
    public void CanonicalTurnPersistsReasoningAndProtectedData()
    {
        var message = new ChatMessage(
            ChatRole.Assistant,
            [
                new TextReasoningContent("private chain") { ProtectedData = "encrypted-reasoning" },
                new TextContent("public answer")
            ]);

        var turn = AgentTranscriptCodec.DetachPrivateTurn(
            AgentRunId.Create(), null, [message]);

        var canonical = Assert.Single(turn.Messages).Contents;
        var reasoning = Assert.IsType<TextReasoningContent>(canonical[0]);
        Assert.Equal("private chain", reasoning.Text);
        Assert.Equal("encrypted-reasoning", reasoning.ProtectedData);
        Assert.Equal("public answer", Assert.IsType<TextContent>(canonical[1]).Text);

        var publicMessage = AgentTranscriptCodec.CreatePublicMessage(message);
        Assert.DoesNotContain(publicMessage.Contents, static content => content is TextReasoningContent);
        Assert.Equal("public answer", Assert.Single(publicMessage.Contents.OfType<TextContent>()).Text);
    }
}
