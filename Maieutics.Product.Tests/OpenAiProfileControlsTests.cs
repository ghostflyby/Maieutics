using Maieutics.Agent;
using Maieutics.Providers;
using Maieutics.Providers.OpenAI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Product.Tests;

/// <summary>Profile-level output and reasoning controls reach both OpenAI wire flavors.</summary>
public sealed class OpenAiProfileControlsTests
{
    [Fact(Timeout = 30_000)]
    public async Task ResponsesCarriesOnlyTheSelectedVectorStoreAndOneInterpreter()
    {
        await using var provider = new GatedModelProvider(ModelApiFlavor.Responses, ProviderGateMode.Scripted,
            model: "test-model", answer: "answer");
        using var client = CreateClient("Responses", provider.Endpoint);
        var token = TestContext.Current.CancellationToken;
        var tools = HostedToolCatalog.Create(["FileSearch", "CodeInterpreter", "FileSearch"],
            new ChatClientProfileSettings(EnableCodeInterpreter: true, FileSearchVectorStoreId: "vs_fixture"));
        var options = new ChatOptions
        {
            Tools = [.. tools],
            AdditionalProperties = new AdditionalPropertiesDictionary { [AgentChatOptionKeys.MaxBuiltinToolCalls] = 3 }
        };
        await foreach (var _ in client.GetStreamingResponseAsync("hello", options, token))
        {
        }

        var body = await provider.RequestBodyAsync(token);
        Assert.Equal(3, body.GetProperty("max_tool_calls").GetInt32());
        var sent = body.GetProperty("tools").EnumerateArray().ToArray();
        var search = Assert.Single(sent, tool => tool.GetProperty("type").GetString() == "file_search");
        Assert.Equal("vs_fixture", Assert.Single(search.GetProperty("vector_store_ids").EnumerateArray()).GetString());
        Assert.Single(sent, tool => tool.GetProperty("type").GetString() == "code_interpreter");
    }

    [Theory(Timeout = 30_000)]
    [InlineData("Responses")]
    [InlineData("ChatCompletions")]
    public async Task ProfileSettingsSetTheOutputCeilingAndReasoningEffort(string flavor)
    {
        await using var provider = new GatedModelProvider(
            flavor == "Responses" ? ModelApiFlavor.Responses : ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            model: "test-model",
            answer: "answer");
        using var client = CreateClient(flavor, provider.Endpoint);

        await foreach (var _ in client.GetStreamingResponseAsync(
                           "hello", cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var body = await provider.RequestBodyAsync(TestContext.Current.CancellationToken);
        if (flavor == "Responses")
        {
            Assert.Equal(2048, body.GetProperty("max_output_tokens").GetInt32());
            Assert.Equal("high", body.GetProperty("reasoning").GetProperty("effort").GetString());
        }
        else
        {
            Assert.Equal(2048, body.GetProperty("max_completion_tokens").GetInt32());
            Assert.Equal("high", body.GetProperty("reasoning_effort").GetString());
        }

        Assert.False(body.GetProperty("store").GetBoolean());
    }

    [Fact(Timeout = 30_000)]
    public async Task DisablingReasoningOnARetryOmitsTheReasoningParameter()
    {
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted,
            model: "test-model", answer: "answer");
        using var client = CreateClient("ChatCompletions", provider.Endpoint);
        var options = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [AgentChatOptionKeys.DisableReasoning] = true
            }
        };

        await foreach (var _ in client.GetStreamingResponseAsync(
                           "hello", options, TestContext.Current.CancellationToken))
        {
        }

        var body = await provider.RequestBodyAsync(TestContext.Current.CancellationToken);
        Assert.False(body.TryGetProperty("reasoning_effort", out _));
        Assert.Equal(2048, body.GetProperty("max_completion_tokens").GetInt32());
    }

    [Theory(Timeout = 30_000)]
    [InlineData("Responses")]
    [InlineData("ChatCompletions")]
    public async Task DocumentInputReachesTheWireAsAnInlinePdf(string flavor)
    {
        var responses = flavor == "Responses";
        await using var provider = new GatedModelProvider(
            responses ? ModelApiFlavor.Responses : ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted, model: "test-model", answer: "answer");
        using var client = CreateClient(flavor, provider.Endpoint);
        var token = TestContext.Current.CancellationToken;
        var bytes = "%PDF-1.7"u8.ToArray();
        var pdf = new DataContent(bytes, "application/pdf") { Name = "brief.pdf" };
        await foreach (var _ in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, [pdf])], cancellationToken: token))
        {
        }

        var body = await provider.RequestBodyAsync(token);
        var part = body.GetProperty(responses ? "input" : "messages")[0].GetProperty("content")[0];
        Assert.Equal(responses ? "input_file" : "file", part.GetProperty("type").GetString());
        var file = responses ? part : part.GetProperty("file");
        Assert.Equal("brief.pdf", file.GetProperty("filename").GetString());
        Assert.Equal("data:application/pdf;base64," + Convert.ToBase64String(bytes),
            file.GetProperty("file_data").GetString());
    }

    private static IChatClient CreateClient(string flavor, Uri endpoint)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Source:Provider"] = "OpenAI",
                ["Source:ApiFlavor"] = flavor,
                ["Source:ApiKey"] = "test-key",
                ["Source:Endpoint"] = endpoint.AbsoluteUri
            })
            .Build();
        var source = new OpenAiChatClientFactory().BindSource("test", configuration.GetSection("Source"));
        return source.Create(
            "test-model",
            new ChatClientProfileSettings(MaxOutputTokens: 2048, ReasoningEffort: "high"),
            []);
    }
}
