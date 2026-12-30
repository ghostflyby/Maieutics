using System.ClientModel.Primitives;
using System.Text.Json;
using Maieutics.Providers;
using Maieutics.Providers.OpenAI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using OpenAI;
using OpenAI.Responses;

namespace Maieutics.Product.Tests;

// SDK-experimental opt-in (OPENAI001): the OpenAI Responses surface is experimental in
// this SDK build; the file-scoped pragma below is the SDK's sanctioned opt-in mechanism
// (there is no analyzer-recognizable guard for an external SDK's experimental API), not
// a test-defect suppression.
#pragma warning disable OPENAI001 // The OpenAI .NET Responses surface is currently marked experimental.

/// <summary>Covers the provider-neutral bridging the Responses apply_patch adapter performs: the
/// SDK supplies the structured operation, the runtime needs a function call, and the original
/// structured form has to survive a transcript round-trip for replay.</summary>
[Collection(ProductIntegrationCollection.Name)]
public sealed class ResponsesApplyPatchAdapterTests
{
    private const string CreateFileOperation =
        """{"type":"create_file","path":"docs/new.txt","diff":"+one\n+two\n"}""";

    [Theory]
    [InlineData("create_file", "docs/a.txt", "+hello\n", "*** Add File: docs/a.txt\n+hello\n")]
    [InlineData("update_file", "src/b.cs", "@@ ctx\n-old\n+new\n", "*** Update File: src/b.cs\n@@ ctx\n-old\n+new\n")]
    [InlineData("delete_file", "obsolete.txt", null, "*** Delete File: obsolete.txt\n")]
    public void RenderProducesTheV4ADocumentForEachOperation(
        string kind,
        string path,
        string? diff,
        string expectedBody)
    {
        var json = diff is null
            ? $$"""{"type":"{{kind}}","path":"{{path}}"}"""
            : $$"""{"type":"{{kind}}","path":"{{path}}","diff":{{JsonSerializer.Serialize(diff)}}}""";
        var operation = Read(json);

        var patch = ApplyPatchText.Render(operation);

        Assert.Equal($"*** Begin Patch\n{expectedBody}*** End Patch\n", patch);
    }

    [Fact]
    public void RenderCarriesAMoveTargetWhenTheOperationHasOne()
    {
        var operation = Read(
            """{"type":"update_file","path":"a.txt","move_to":"b.txt","diff":"@@ x\n-a\n+b\n"}""");

        Assert.Equal("*** Begin Patch\n*** Update File: a.txt\n*** Move to: b.txt\n@@ x\n-a\n+b\n*** End Patch\n", ApplyPatchText.Render(operation));
    }

    [Fact]
    public void RenderedPatchIsAcceptedByTheRuntimeParser()
    {
        // The adapter renders text the runtime's own parser must accept; a mismatch between the
        // two would only surface at runtime, so pin it here.
        var operation = Read(
            $$"""{"type":"create_file","path":"docs/new.txt","diff":"+one\n+two\n"}""");
        var patch = ApplyPatchText.Render(operation);

        var document = Execution.ApplyPatchParser.Parse(patch);

        var item = Assert.Single(document.Files);
        Assert.Equal("create_file", item.Kind);
        Assert.Equal("docs/new.txt", document.Files[0].Path);
        Assert.Equal("one\ntwo\n", document.Files[0].Diff);
    }

    [Fact]
    public void TheStructuredOperationSurvivesTheTranscriptJsonRoundTrip()
    {
        // Replay depends on this: the operation is preserved as JSON on the function call, and a
        // serialized SDK model would lose the extensible diff during the transcript's own
        // serialization. This pins the property that makes the JSON form necessary.
        var call = new FunctionCallContent("call_1", ApplyPatchFunctions.ToolName,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["patch"] = "*** Begin Patch\n*** Add File: docs/new.txt\n+one\n*** End Patch\n"
            })
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [ResponsesApplyPatchChatClient.OperationProperty] =
                    JsonDocument.Parse(CreateFileOperation).RootElement.Clone()
            }
        };

        var options = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions);
        var json = JsonSerializer.Serialize(new[] { new ChatMessage(ChatRole.Assistant, [call]) }, options);
        var restored = JsonSerializer.Deserialize<ChatMessage[]>(json, options)!;
        var restoredCall = restored[0].Contents.OfType<FunctionCallContent>().Single();

        Assert.Equal(ApplyPatchFunctions.ToolName, restoredCall.Name);
        Assert.True((restoredCall.AdditionalProperties ?? throw new InvalidOperationException("the assertion subject is null")).ContainsKey(ResponsesApplyPatchChatClient.OperationProperty));
        var operationJson = (JsonElement)restoredCall.AdditionalProperties![
            ResponsesApplyPatchChatClient.OperationProperty]!;
        Assert.Equal("create_file", operationJson.GetProperty("type").GetString());
        Assert.Equal("+one\n+two\n", operationJson.GetProperty("diff").GetString());

        // And it still rebuilds the SDK operation, which is what the outbound rewrite needs.
        var rebuilt = Read(operationJson.GetRawText());
        Assert.IsType<ApplyPatchCreateFileOperation>(rebuilt);
    }

    [Fact]
    public void TheVisibilitySetsNeverHideTheRuntimeFunctionOnResponses()
    {
        // The Responses adapter needs the local apply_patch function declared so the runtime
        // executes the projected call; only the general edit tools are hidden there.
        Assert.Equal(["write_text", "edit_text"], ApplyPatchFunctions.ResponsesHiddenToolNames);
        Assert.DoesNotContain(ApplyPatchFunctions.ToolName, ApplyPatchFunctions.ResponsesHiddenToolNames);
        Assert.Equal([ApplyPatchFunctions.ToolName], ApplyPatchFunctions.NonResponsesHiddenToolNames);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResponsesAdapterAndVisibilityFollowResolvedApplyPatchCapability(bool applyPatch)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.Responses,
            ProviderGateMode.Scripted,
            answer: "ok");
        var source = CreateResponsesSource(provider.Endpoint);
        string[] resolvedCapabilities = applyPatch ? ["ApplyPatch"] : [];
        using var client = source.Create("test-model", resolvedCapabilities);
        var options = new ChatOptions
        {
            Tools =
            [
                AIFunctionFactory.Create((string value) => value, new AIFunctionFactoryOptions { Name = "write_text" }),
                AIFunctionFactory.Create((string value) => value, new AIFunctionFactoryOptions { Name = "edit_text" })
            ]
        };

        await foreach (var unused in client.GetStreamingResponseAsync("apply", options, budget.Token)) { }
        await provider.Completion.WaitAsync(budget.Token);

        var request = Assert.Single(provider.RequestBodies);
        var tools = request.GetProperty("tools").EnumerateArray().ToArray();
        var functionNames = tools
            .Where(tool => tool.TryGetProperty("type", out var type) && type.GetString() == "function")
            .Select(tool => tool.GetProperty("name").GetString())
            .ToArray();
        if (applyPatch)
        {
            Assert.Contains(tools, tool => tool.TryGetProperty("type", out var type) && type.GetString() == "apply_patch");
            Assert.DoesNotContain("write_text", functionNames);
            Assert.DoesNotContain("edit_text", functionNames);
        }
        else
        {
            Assert.DoesNotContain(tools, tool => tool.TryGetProperty("type", out var type) && type.GetString() == "apply_patch");
            Assert.Contains("write_text", functionNames);
            Assert.Contains("edit_text", functionNames);
        }
    }

    private static IConfiguredChatClientSource CreateResponsesSource(Uri endpoint)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Source:ApiKey"] = "test-key",
            ["Source:ApiFlavor"] = "Responses",
            ["Source:Endpoint"] = endpoint.AbsoluteUri
        }).Build();
        return new OpenAiChatClientFactory().BindSource("source", configuration.GetSection("Source"));
    }

    private static ApplyPatchOperation Read(string json)
    {
        return ModelReaderWriter.Read<ApplyPatchOperation>(
                   BinaryData.FromString(json),
                   new ModelReaderWriterOptions("J"),
                   OpenAIContext.Default)
               ?? throw new InvalidOperationException("The operation JSON did not deserialize.");
    }
}
#pragma warning restore OPENAI001
