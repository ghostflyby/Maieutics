using Maieutics.Providers;
using Maieutics.Providers.OpenAI;
using Maieutics.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Product.Tests;

/// <summary>Profile-level output and reasoning controls reach both OpenAI wire flavors.</summary>
public sealed class OpenAiProfileControlsTests
{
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
                [Maieutics.Agent.AgentChatOptionKeys.DisableReasoning] = true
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
