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
            FailingAsync(400, TestContext.Current.CancellationToken, "unsupported_reasoning"),
            YieldAsync("retried", TestContext.Current.CancellationToken));
        using var client = new CapabilityDegradationChatClient(
            inner,
            store,
            "https://gateway.example/v1",
            "model-a",
            wireFlavor: "Responses",
            applyPatchEnabled: true,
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
        var retry = Assert.IsType<ChatOptions>(attempts[1]);
        Assert.True(retry.AdditionalProperties?.ContainsKey(AgentChatOptionKeys.DisableReasoning));
        Assert.False(store.IsNegative("https://gateway.example/v1", "model-a", "ApplyPatch"));
        Assert.True(store.IsNegative("https://gateway.example/v1", "model-a", "Reasoning"));
        Assert.Contains("reasoning", Assert.Single(notices), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("retried", string.Concat(updates.SelectMany(static update => update.Contents)
            .OfType<TextContent>()
            .Select(static text => text.Text)));
        // The notice rides the first fallback update and never becomes transcript text.
        Assert.True(updates[0].AdditionalProperties?.ContainsKey(AgentProviderNotice.UpdatePropertyName));
        Assert.Equal("retried", Assert.Single(updates.SelectMany(static update => update.Contents)
            .OfType<TextContent>()).Text);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(400, "invalid_request_error")]
    [InlineData(400, "context_length_exceeded")]
    [InlineData(404, "model_not_found")]
    [InlineData(404, "invalid_request_error")]
    [InlineData(401, "unsupported_reasoning")]
    [InlineData(429, "unsupported_reasoning")]
    [InlineData(500, "invalid_request_error")]
    public async Task UnrelatedErrorsDoNotRetryOrPoisonTheCache(int status, string code)
    {
        using var area = TemporaryWorkspace.Create();
        var store = new EndpointProbeStore(Path.Combine(area.Path, "probes.json"));
        var attempts = new List<ChatOptions?>();
        var inner = new SequencedClient(attempts, FailingAsync(status, TestContext.Current.CancellationToken, code), YieldAsync("unused", TestContext.Current.CancellationToken));
        using var client = new CapabilityDegradationChatClient(
            inner, store, "https://gateway.example", "model-a",
            wireFlavor: "Responses", applyPatchEnabled: true, reasoningEnabled: true, promptCachingEnabled: true,
            fallbackOptions: null, flavorFallback: inner, diagnostic: null);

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
        var primary = new SequencedClient(attempts, FailingAsync(404, TestContext.Current.CancellationToken, "unsupported_route"));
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

    [Fact(Timeout = 30_000)]
    public async Task StrictRejectionRelaxesOnlyTheWireCopyAndAppliesToTheNextRequest()
    {
        using var area = TemporaryWorkspace.Create();
        var store = new EndpointProbeStore(Path.Combine(area.Path, "probes.json"));
        var attempts = new List<ChatOptions?>();
        var token = TestContext.Current.CancellationToken;
        var inner = new SequencedClient(attempts, FailingAsync(400, token, "unsupported_strict_schema"),
            YieldAsync("fallback", token), YieldAsync("cached", token));
        using var client = new CapabilityDegradationChatClient(
            inner, store, "https://gateway.example", "model-a", "Responses", true, true, false, null, null, null);
        store.Save("https://GATEWAY.example:443/", "model-a",
            new EndpointProbeReport(EndpointProbeCapabilities.None with { StrictSchema = true }));
        var function = AIFunctionFactory.Create(static () => "ok", "lookup");
        var options = new ChatOptions { Tools = [function] };
        for (var call = 0; call < 2; call++)
            await foreach (var _ in client.GetStreamingResponseAsync("hello", options, token))
            {
            }
        Assert.Equal(3, attempts.Count);
        Assert.False(function.AdditionalProperties.ContainsKey("strict"));
        Assert.True(Assert.IsType<bool>(Assert.Single(Assert.IsAssignableFrom<IList<AITool>>(
            attempts[0]?.Tools)).AdditionalProperties["strict"]));
        Assert.All(attempts.Skip(1), attempt =>
        {
            Assert.NotNull(attempt);
            Assert.NotNull(attempt.Tools);
            var tool = Assert.Single(attempt.Tools);
            Assert.Equal("lookup", tool.Name);
            Assert.False(Assert.IsType<bool>(tool.AdditionalProperties["strict"]));
        });
        Assert.Equal("StrictSchema", Assert.Single(Assert.Single(store.Snapshot()).Negative));
    }

    [Theory]
    [InlineData("""{"error":{"type":"invalid_request_error","message":"thinking: Extra inputs are not permitted"}}""", "unsupported_reasoning")]
    [InlineData("""{"error":{"type":"invalid_request_error","message":"cache_control: Extra inputs are not permitted"}}""", "unsupported_prompt_caching")]
    [InlineData("""{"error":{"status":"INVALID_ARGUMENT","message":"Thinking is not supported for this model."}}""", "unsupported_reasoning")]
    [InlineData("""{"error":{"status":"INVALID_ARGUMENT","message":"Invalid thinking budget"}}""", null)]
    [InlineData("""{"error":{"code":"route_not_found"}}""", "unsupported_route")]
    public void NativeProviderRejectionsRequireSpecificEvidence(string json, string? expected)
    {
        Assert.Equal(expected, ProviderErrors.ReadCode(System.Text.Encoding.UTF8.GetBytes(json)));
    }

    [Theory]
    [InlineData("tools[2].function.strict", "unsupported_strict_schema")]
    [InlineData("tools[bad].strict", null)]
    [InlineData("response_format.json_schema.strict", null)]
    [InlineData("reasoning.effort", "unsupported_reasoning")]
    [InlineData("apply_patch", "unsupported_apply_patch")]
    [InlineData("cache_control", "unsupported_prompt_caching")]
    [InlineData("strict", "unsupported_strict_schema")]
    [InlineData("user.reasoning", null)]
    public void OnlyRecognizedUnsupportedParametersBecomeSafeCodes(string parameter, string? expected)
    {
        var body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            error = new { code = "unsupported_parameter", param = parameter, message = "private" }
        });
        var failure = ProviderErrors.FromResponse(400, ProviderErrors.ReadCode(body), new InvalidOperationException());
        Assert.Equal(expected, failure.ProviderCode);
        Assert.DoesNotContain("private", failure.Message);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> FailingAsync(
        int status,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        string code = "invalid_request_error")
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        // The faulted task keeps the iterator's terminal yield reachable to the compiler
        // while still failing the first MoveNext with the typed provider error.
        await Task.FromException(new AgentProviderException(
            AgentProviderFailureKind.InvalidRequest,
            new InvalidOperationException("rejected"),
            status,
            code)).ConfigureAwait(false);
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
            "unsupported_reasoning");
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
