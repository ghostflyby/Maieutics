using Maieutics.Providers;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

public sealed class ProviderTransportOptimizationTests
{
    [Fact]
    public void CapabilityDegradationChatClient_DisposeDisposesInnerAndFallback()
    {
        var inner = new TrackingChatClient();
        var fallback = new TrackingChatClient();
        var wrapper = new CapabilityDegradationChatClient(
            inner,
            probes: null,
            endpoint: "https://example.invalid/v1",
            model: "gpt-test",
            wireFlavor: "Responses",
            applyPatchEnabled: false,
            reasoningEnabled: false,
            promptCachingEnabled: false,
            fallbackOptions: null,
            flavorFallback: fallback,
            diagnostic: null);

        wrapper.Dispose();

        Assert.Equal(1, inner.DisposeCount);
        Assert.Equal(1, fallback.DisposeCount);
    }

    private sealed class TrackingChatClient : IChatClient
    {
        public int DisposeCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() => DisposeCount++;
    }
}
