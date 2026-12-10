using Maieutics.Agent;
using Maieutics.Providers.Anthropic;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

/// <summary>Modern Claude request semantics: configurable output ceiling, extended thinking
/// replay with signatures and redacted blocks, prompt-cache breakpoints, cache usage, and PDF
/// document blocks.</summary>
public sealed class AnthropicModernClaudeTests
{
    [Fact(Timeout = 30_000)]
    public async Task RequestCarriesTheConfiguredCeilingThinkingBudgetAndCacheBreakpoints()
    {
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.Anthropic, ProviderGateMode.Scripted,
            model: "claude-test", answer: "answer");
        var options = new AnthropicSourceOptions("test-key", provider.Endpoint)
        {
            MaxOutputTokens = 12_000,
            ThinkingBudgetTokens = 4096
        };
        var tool = AIFunctionFactory.Create(
            (string text) => text,
            new AIFunctionFactoryOptions { Name = "echo", Description = "Echo." });
        using var client = new AnthropicMessagesChatClient(
            "claude-test", "test-key", provider.Endpoint, options.ResolveSettings(null, null));

        await foreach (var _ in client.GetStreamingResponseAsync(
                           [
                               new ChatMessage(ChatRole.System, "system guidance"),
                               new ChatMessage(ChatRole.User, "hello")
                           ],
                           new ChatOptions
                           {
                               Instructions = "app instructions",
                               Tools = [tool]
                           },
                           TestContext.Current.CancellationToken))
        {
        }

        var body = await provider.RequestBodyAsync(TestContext.Current.CancellationToken);
        Assert.Equal(12_000, body.GetProperty("max_tokens").GetInt32());
        Assert.Equal("enabled", body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal(4096, body.GetProperty("thinking").GetProperty("budget_tokens").GetInt32());

        // The last system block, the last tool, and the most recent user turn are the cache
        // breakpoints; the earlier system block stays unmarked.
        var system = body.GetProperty("system");
        Assert.False(system[0].TryGetProperty("cache_control", out _));
        Assert.Equal("ephemeral",
            system.EnumerateArray().Last().GetProperty("cache_control").GetProperty("type").GetString());
        var tools = body.GetProperty("tools");
        Assert.Equal("ephemeral",
            tools.EnumerateArray().Last().GetProperty("cache_control").GetProperty("type").GetString());
        var content = body.GetProperty("messages").EnumerateArray().Last().GetProperty("content");
        Assert.Equal("ephemeral",
            content.EnumerateArray().Last().GetProperty("cache_control").GetProperty("type").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task ThinkingAndRedactedBlocksStreamAsPrivateReasoningAndReplayVerbatim()
    {
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.Anthropic, ProviderGateMode.Scripted,
            model: "claude-test", answer: "unused", thinkingFlow: true);
        var options = new AnthropicSourceOptions("test-key", provider.Endpoint)
        {
            ThinkingBudgetTokens = 2048
        };
        using var client = new AnthropicMessagesChatClient(
            "claude-test", "test-key", provider.Endpoint, options.ResolveSettings(null, null));

        var turn = new List<AIContent>();
        var usage = new List<UsageDetails>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, "think")],
                           cancellationToken: TestContext.Current.CancellationToken))
        {
            turn.AddRange(update.Contents);
            foreach (var usageContent in update.Contents.OfType<UsageContent>()) usage.Add(usageContent.Details);
        }

        var reasoning = turn.OfType<TextReasoningContent>().ToArray();
        Assert.Equal(2, reasoning.Length);
        Assert.Equal("Let me reason.", reasoning[0].Text);
        Assert.Equal("SIGNATURE-OPAQUE", reasoning[0].ProtectedData);
        Assert.True(string.IsNullOrEmpty(reasoning[1].Text));
        Assert.Equal("REDACTED-OPAQUE", reasoning[1].ProtectedData);
        Assert.Contains("Modern answer.",
            string.Concat(turn.OfType<TextContent>().Select(static text => text.Text)));

        // Anthropic's uncached input count plus cache creation and cache read is the
        // provider-neutral input total; the read subset stays separately visible.
        var reported = Assert.Single(usage);
        Assert.Equal(20L, reported.InputTokenCount);
        Assert.Equal(4L, reported.OutputTokenCount);
        Assert.Equal(3L, reported.CachedInputTokenCount);
        Assert.Equal(7L, reported.AdditionalCounts!["cache_creation_input_tokens"]);

        // Replay: the next turn must carry the thinking and redacted blocks exactly as received.
        await foreach (var _ in client.GetStreamingResponseAsync(
                           [
                               new ChatMessage(ChatRole.User, "think"),
                               new ChatMessage(ChatRole.Assistant, turn),
                               new ChatMessage(ChatRole.User, "again")
                           ],
                           cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var bodies = await provider.RequestBodiesAsync(2, TestContext.Current.CancellationToken);
        var replay = bodies[1].GetRawText();
        Assert.Contains("\"type\":\"thinking\"", replay);
        Assert.Contains("SIGNATURE-OPAQUE", replay);
        Assert.Contains("\"type\":\"redacted_thinking\"", replay);
        Assert.Contains("REDACTED-OPAQUE", replay);
    }

    [Fact(Timeout = 30_000)]
    public async Task PdfDocumentsAreSentAsDocumentBlocks()
    {
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.Anthropic, ProviderGateMode.Scripted,
            model: "claude-test", answer: "answer");
        using var client = new AnthropicMessagesChatClient("claude-test", "test-key", provider.Endpoint);
        var pdf = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37 };

        await foreach (var _ in client.GetStreamingResponseAsync(
                           [new ChatMessage(ChatRole.User, [new DataContent(pdf, "application/pdf")])],
                           cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var body = await provider.RequestBodyAsync(TestContext.Current.CancellationToken);
        var document = body.GetProperty("messages")[0].GetProperty("content")[0];
        Assert.Equal("document", document.GetProperty("type").GetString());
        Assert.Equal("application/pdf",
            document.GetProperty("source").GetProperty("media_type").GetString());
        Assert.Equal(Convert.ToBase64String(pdf),
            document.GetProperty("source").GetProperty("data").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task EffortUsesTheAdaptiveThinkingMode()
    {
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.Anthropic, ProviderGateMode.Scripted,
            model: "claude-test", answer: "answer");
        var options = new AnthropicSourceOptions("test-key", provider.Endpoint) { ThinkingEffort = "high" };
        using var client = new AnthropicMessagesChatClient(
            "claude-test", "test-key", provider.Endpoint, options.ResolveSettings(null, null));

        await foreach (var _ in client.GetStreamingResponseAsync(
                           "hello", cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var body = await provider.RequestBodyAsync(TestContext.Current.CancellationToken);
        Assert.Equal("adaptive", body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("high", body.GetProperty("output_config").GetProperty("effort").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task ProfileEffortReplacesTheSourceThinkingBudget()
    {
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.Anthropic, ProviderGateMode.Scripted,
            model: "claude-test", answer: "answer");
        var options = new AnthropicSourceOptions("test-key", provider.Endpoint)
        {
            MaxOutputTokens = 12_000,
            ThinkingBudgetTokens = 4096
        };
        var settings = options.ResolveSettings(null, "high");
        Assert.Null(settings.ThinkingBudgetTokens);
        Assert.Equal("high", settings.ThinkingEffort);
        using var client = new AnthropicMessagesChatClient(
            "claude-test", "test-key", provider.Endpoint, settings);

        await foreach (var _ in client.GetStreamingResponseAsync(
                           "hello", cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var body = await provider.RequestBodyAsync(TestContext.Current.CancellationToken);
        Assert.Equal("adaptive", body.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("high", body.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.False(body.GetProperty("thinking").TryGetProperty("budget_tokens", out _));
    }

    [Theory(Timeout = 30_000)]
    [InlineData("none")]
    [InlineData("off")]
    public async Task ProfileNoneDisablesTheSourceThinkingBudget(string profileEffort)
    {
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.Anthropic, ProviderGateMode.Scripted,
            model: "claude-test", answer: "answer");
        var options = new AnthropicSourceOptions("test-key", provider.Endpoint)
        {
            MaxOutputTokens = 12_000,
            ThinkingBudgetTokens = 4096
        };
        var settings = options.ResolveSettings(null, profileEffort);
        Assert.Null(settings.ThinkingBudgetTokens);
        Assert.Null(settings.ThinkingEffort);
        using var client = new AnthropicMessagesChatClient(
            "claude-test", "test-key", provider.Endpoint, settings);

        await foreach (var _ in client.GetStreamingResponseAsync(
                           "hello", cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var body = await provider.RequestBodyAsync(TestContext.Current.CancellationToken);
        Assert.False(body.TryGetProperty("thinking", out _));
        Assert.False(body.TryGetProperty("output_config", out _));
    }

    [Fact(Timeout = 30_000)]
    public async Task DisablingReasoningOmitsThinkingAndBudget()
    {
        await using var provider = new GatedModelProvider(
            ModelApiFlavor.Anthropic, ProviderGateMode.Scripted,
            model: "claude-test", answer: "answer");
        var options = new AnthropicSourceOptions("test-key", provider.Endpoint) { ThinkingBudgetTokens = 2048 };
        using var client = new AnthropicMessagesChatClient(
            "claude-test", "test-key", provider.Endpoint, options.ResolveSettings(null, null));
        var chatOptions = new ChatOptions
        {
            AdditionalProperties = new AdditionalPropertiesDictionary
            {
                [AgentChatOptionKeys.DisableReasoning] = true
            }
        };

        await foreach (var _ in client.GetStreamingResponseAsync(
                           "hello", chatOptions, TestContext.Current.CancellationToken))
        {
        }

        var body = await provider.RequestBodyAsync(TestContext.Current.CancellationToken);
        Assert.False(body.TryGetProperty("thinking", out _));
        Assert.False(body.TryGetProperty("output_config", out _));
    }

    [Fact]
    public void SourceValidationRejectsAMaximumThatCannotCarryTheBudget()
    {
        var options = new AnthropicSourceOptions("key") { MaxOutputTokens = 1024, ThinkingBudgetTokens = 2048 };
        Assert.Throws<ArgumentException>(options.Validate);
    }
}
