using System.Runtime.CompilerServices;
using Maieutics.Agent;
using Maieutics.Providers;
using Maieutics.Providers.Probing;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

/// <summary>The degradation guard records deterministic scoped rejections, retries once on the
/// safe fallback before any output was streamed, and surfaces a non-fatal notice.</summary>
public sealed class CapabilityDegradationChatClientTests
{
    [Fact(Timeout = 30_000)]
    public async Task DeterministicReasoningRejectionRetriesOnceWithoutReasoningAndRecordsTheEntry()
    {
        using var area = TemporaryWorkspace.Create();
        var store = new EndpointProbeStore(Path.Combine(area.Path, "probes.json"));
        var notices = new List<string>();
        var attempts = new List<ChatOptions?>();
        var inner = new SequencedClient(
            attempts,
            FailingAsync(400, TestContext.Current.CancellationToken),
            YieldAsync("retried", TestContext.Current.CancellationToken));
        using var client = new CapabilityDegradationChatClient(
            inner,
            store,
            "https://gateway.example/v1",
            "model-a",
            wireFlavor: "Responses",
            applyPatchEnabled: false,
            reasoningEnabled: true,
            promptCachingEnabled: false,
            fallbackOptions: null,
            flavorFallback: null,
            notices.Add);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           "hello", cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        Assert.Equal(2, attempts.Count);
        Assert.True(attempts[1]!.AdditionalProperties!
            .ContainsKey(AgentChatOptionKeys.DisableReasoning));
        Assert.True(store.IsNegative("https://gateway.example/v1", "model-a", "Reasoning"));
        Assert.Contains("reasoning", Assert.Single(notices), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("retried", string.Concat(updates.SelectMany(static update => update.Contents)
            .OfType<TextContent>()
            .Select(static text => text.Text)));
        // The notice rides the first fallback update and never becomes transcript text.
        Assert.True(updates[0].AdditionalProperties!
            .ContainsKey(AgentProviderNotice.UpdatePropertyName));
        Assert.Equal("retried", Assert.Single(updates.SelectMany(static update => update.Contents)
            .OfType<TextContent>()).Text);
    }

    [Fact(Timeout = 30_000)]
    public async Task TransientFailuresAreNotRetried()
    {
        using var area = TemporaryWorkspace.Create();
        var store = new EndpointProbeStore(Path.Combine(area.Path, "probes.json"));
        var attempts = new List<ChatOptions?>();
        var inner = new SequencedClient(attempts, FailingAsync(500, TestContext.Current.CancellationToken), YieldAsync("unused", TestContext.Current.CancellationToken));
        using var client = new CapabilityDegradationChatClient(
            inner, store, "https://gateway.example", "model-a",
            wireFlavor: null, applyPatchEnabled: false, reasoningEnabled: true, promptCachingEnabled: true,
            fallbackOptions: null, flavorFallback: null, diagnostic: null);

        await Assert.ThrowsAsync<AgentProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                               "hello", cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });
        Assert.Single(attempts);
        Assert.Null(store.TryGet("https://gateway.example", "model-a"));
    }

    [Fact(Timeout = 30_000)]
    public async Task AFailureAfterStreamingStartedIsNotRetried()
    {
        using var area = TemporaryWorkspace.Create();
        var store = new EndpointProbeStore(Path.Combine(area.Path, "probes.json"));
        var attempts = new List<ChatOptions?>();
        var inner = new SequencedClient(attempts, YieldThenFailAsync(TestContext.Current.CancellationToken), YieldAsync("unused", TestContext.Current.CancellationToken));
        using var client = new CapabilityDegradationChatClient(
            inner, store, "https://gateway.example", "model-a",
            wireFlavor: null, applyPatchEnabled: false, reasoningEnabled: true, promptCachingEnabled: false,
            fallbackOptions: null, flavorFallback: null, diagnostic: null);

        await Assert.ThrowsAsync<AgentProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                               "hello", cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });
        Assert.Single(attempts);
        Assert.Null(store.TryGet("https://gateway.example", "model-a"));
    }

    [Fact(Timeout = 30_000)]
    public async Task RouteRejectionUsesTheFlavorFallbackAndRecordsThePrimaryFlavor()
    {
        using var area = TemporaryWorkspace.Create();
        var store = new EndpointProbeStore(Path.Combine(area.Path, "probes.json"));
        var attempts = new List<ChatOptions?>();
        var primary = new SequencedClient(attempts, FailingAsync(404, TestContext.Current.CancellationToken));
        var fallbackAttempts = new List<ChatOptions?>();
        var fallback = new SequencedClient(fallbackAttempts, YieldAsync("fallback answer", TestContext.Current.CancellationToken));
        using var client = new CapabilityDegradationChatClient(
            primary, store, "https://gateway.example", "model-a",
            wireFlavor: "Responses", applyPatchEnabled: false, reasoningEnabled: false,
            promptCachingEnabled: false, fallbackOptions: null, flavorFallback: fallback,
            diagnostic: null);

        var text = "";
        await foreach (var update in client.GetStreamingResponseAsync(
                           "hello", cancellationToken: TestContext.Current.CancellationToken))
            text += update.Text;

        Assert.Equal("fallback answer", text);
        Assert.True(store.IsNegative("https://gateway.example", "model-a", "Responses"));
        Assert.Single(fallbackAttempts);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> FailingAsync(
        int status,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        // The faulted task keeps the iterator's terminal yield reachable to the compiler
        // while still failing the first MoveNext with the typed provider error.
        await Task.FromException(new AgentProviderException(
            AgentProviderFailureKind.InvalidRequest,
            new InvalidOperationException("rejected"),
            status,
            "invalid_request_error")).ConfigureAwait(false);
        yield break;
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> YieldAsync(
        string text,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> YieldThenFailAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return new ChatResponseUpdate(ChatRole.Assistant, "partial");
        throw new AgentProviderException(
            AgentProviderFailureKind.InvalidRequest,
            new InvalidOperationException("rejected"),
            400,
            "invalid_request_error");
    }

    private sealed class SequencedClient(
        List<ChatOptions?> attempts,
        params IAsyncEnumerable<ChatResponseUpdate>[] responses) : IChatClient
    {
        private int _index;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            throw new NotSupportedException();
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            attempts.Add(options);
            var response = responses[Math.Min(_index++, responses.Length - 1)];
            await foreach (var update in response.WithCancellation(cancellationToken).ConfigureAwait(false))
                yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        void IDisposable.Dispose()
        {
        }
    }
}
