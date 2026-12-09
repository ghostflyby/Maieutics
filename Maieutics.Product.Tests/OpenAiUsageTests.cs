using Maieutics.Providers.OpenAI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Product.Tests;

/// <summary>Both OpenAI wire flavors preserve the provider's cached-input and reasoning token
/// counts in the provider-neutral usage the runtime records.</summary>
public sealed class OpenAiUsageTests
{
    [Theory(Timeout = 30_000)]
    [InlineData("Responses")]
    [InlineData("ChatCompletions")]
    public async Task CachedAndReasoningTokenCountsReachUsageDetails(string flavor)
    {
        await using var provider = new GatedModelProvider(
            flavor == "Responses" ? ModelApiFlavor.Responses : ModelApiFlavor.ChatCompletions,
            ProviderGateMode.Scripted,
            model: "test-model",
            answer: "answer",
            cachedInputTokens: 7,
            reasoningTokens: 3);
        using var client = CreateClient(flavor, provider.Endpoint);
        var reported = new List<UsageDetails>();

        await foreach (var update in client.GetStreamingResponseAsync(
                           "hello", cancellationToken: TestContext.Current.CancellationToken))
            reported.AddRange(update.Contents.OfType<UsageContent>().Select(static content => content.Details));

        var usage = Assert.Single(reported);
        Assert.Equal(7L, usage.CachedInputTokenCount);
        Assert.Equal(3L, usage.ReasoningTokenCount);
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
        return source.Create("test-model", []);
    }
}
