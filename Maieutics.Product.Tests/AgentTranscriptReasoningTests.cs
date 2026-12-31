using System.Text.Json;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

/// <summary>Provider reasoning survives the canonical transcript with its opaque protected data
/// and preserved wire block while the public projection keeps it private.</summary>
public sealed class AgentTranscriptReasoningTests
{
    [Fact]
    public void CanonicalTurnPersistsReasoningAndProtectedData()
    {
        using var rawDocument = JsonDocument.Parse(
            "{\"type\":\"redacted_thinking\",\"data\":\"opaque-payload\"}");
        var message = new ChatMessage(
            ChatRole.Assistant,
            [
                new TextReasoningContent("private chain")
                {
                    ProtectedData = "encrypted-reasoning",
                    AdditionalProperties = new AdditionalPropertiesDictionary
                    {
                        ["anthropicRawBlock"] = rawDocument.RootElement.Clone()
                    }
                },
                new TextContent("public answer")
            ]);

        var turn = AgentTranscriptCodec.DetachPrivateTurn(
            AgentRunId.Create(), null, [message]);

        var canonical = Assert.Single(AgentTranscriptCodec.DeserializeMessages(turn.CanonicalBytes)).Contents;
        var reasoning = Assert.IsType<TextReasoningContent>(canonical[0]);
        Assert.Equal("private chain", reasoning.Text);
        Assert.Equal("encrypted-reasoning", reasoning.ProtectedData);
        var rawBlock = Assert.IsType<JsonElement>(
            (reasoning.AdditionalProperties ??
             throw new InvalidOperationException("the reasoning content lost its additional properties"))["anthropicRawBlock"]);
        Assert.Equal("opaque-payload", rawBlock.GetProperty("data").GetString());
        Assert.Equal("public answer", Assert.IsType<TextContent>(canonical[1]).Text);

        var publicMessage = AgentTranscriptCodec.CreatePublicMessage(message);
        Assert.DoesNotContain(publicMessage.Contents, static content => content is TextReasoningContent);
        Assert.Equal("public answer", Assert.Single(publicMessage.Contents.OfType<TextContent>()).Text);
    }
}
