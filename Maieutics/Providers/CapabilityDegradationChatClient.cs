using System.Runtime.CompilerServices;
using Maieutics.Agent;
using Maieutics.Providers.Probing;
using Microsoft.Extensions.AI;

namespace Maieutics.Providers;

/// <summary>
///     Turns deterministic capability rejections into scoped negative cache entries and, where a
///     safe fallback exists, retries the request once without the rejected feature. The retry
///     never duplicates already-emitted streamed output: it runs only before the first update.
///     A transport or authentication failure is not a capability signal and propagates unchanged.
/// </summary>
internal sealed class CapabilityDegradationChatClient(
    IChatClient inner,
    EndpointProbeStore? probes,
    string endpoint,
    string model,
    string? wireFlavor,
    bool applyPatchEnabled,
    bool reasoningEnabled,
    bool promptCachingEnabled,
    Func<ChatOptions, ChatOptions>? fallbackOptions,
    IChatClient? flavorFallback,
    Action<string>? diagnostic) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ChatMessage> materialized = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        try
        {
            return await inner.GetResponseAsync(materialized, options, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentProviderException exception) when (TryDecide(exception, out var decision))
        {
            Report(decision);
            return await RetryAsync(materialized, options, decision, cancellationToken).ConfigureAwait(false);
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ChatMessage> materialized = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        var yielded = false;
        DegradationDecision decision;
        var enumerator = inner.GetStreamingResponseAsync(materialized, options, cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                ChatResponseUpdate current;
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    current = enumerator.Current;
                }
                catch (AgentProviderException exception) when (!yielded && TryDecide(exception, out decision))
                {
                    break;
                }

                if (!hasNext) yield break;
                yielded = true;
                yield return current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }

        Report(decision);
        var fallback = (decision.FlavorFallback ?? inner)
            .GetStreamingResponseAsync(materialized, BuildFallbackOptions(options, decision), cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        var noticed = false;
        try
        {
            while (await fallback.MoveNextAsync().ConfigureAwait(false))
            {
                var update = fallback.Current;
                if (!noticed)
                {
                    update.AdditionalProperties ??= [];
                    update.AdditionalProperties[AgentProviderNotice.UpdatePropertyName] = decision.Detail;
                    noticed = true;
                }

                yield return update;
            }
        }
        finally
        {
            await fallback.DisposeAsync().ConfigureAwait(false);
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        inner.GetService(serviceType, serviceKey);

    public void Dispose() => inner.Dispose();

    private async Task<ChatResponse> RetryAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options,
        DegradationDecision decision,
        CancellationToken cancellationToken)
    {
        return await (decision.FlavorFallback ?? inner)
            .GetResponseAsync(messages, BuildFallbackOptions(options, decision), cancellationToken)
            .ConfigureAwait(false);
    }

    private ChatOptions? BuildFallbackOptions(ChatOptions? options, DegradationDecision decision)
    {
        if (fallbackOptions is null && !decision.HasOptionFlag) return options;

        var fallback = fallbackOptions?.Invoke(options?.Clone() ?? new ChatOptions()) ?? options?.Clone() ?? new ChatOptions();
        // Copy the property bag so the retry flags never mutate the caller's options instance.
        var properties = new AdditionalPropertiesDictionary();
        if (fallback.AdditionalProperties is { } existing)
            foreach (var pair in existing)
                properties[pair.Key] = pair.Value;
        fallback.AdditionalProperties = properties;
        if (decision.DisableApplyPatch)
            fallback.AdditionalProperties[AgentChatOptionKeys.DisableApplyPatch] = true;
        if (decision.DisableReasoning)
            fallback.AdditionalProperties[AgentChatOptionKeys.DisableReasoning] = true;
        if (decision.DisablePromptCaching)
            fallback.AdditionalProperties[AgentChatOptionKeys.DisablePromptCaching] = true;
        return fallback;
    }

    private bool TryDecide(AgentProviderException exception, out DegradationDecision decision)
    {
        decision = default;
        var status = exception.StatusCode;
        if (status is not (400 or 404 or 405)) return false;

        if (status is 404 or 405 && wireFlavor is not null && flavorFallback is not null)
        {
            decision = new DegradationDecision(wireFlavor, FlavorFallback: flavorFallback);
            return true;
        }

        if (applyPatchEnabled)
        {
            decision = new DegradationDecision("ApplyPatch", DisableApplyPatch: true);
            return true;
        }

        if (reasoningEnabled)
        {
            decision = new DegradationDecision("Reasoning", DisableReasoning: true);
            return true;
        }

        if (promptCachingEnabled)
        {
            decision = new DegradationDecision("PromptCaching", DisablePromptCaching: true);
            return true;
        }

        return false;
    }

    private void Report(DegradationDecision decision)
    {
        probes?.RecordNegative(endpoint, model, decision.Capability, decision.Detail);
        diagnostic?.Invoke(decision.Detail);
    }

    private readonly record struct DegradationDecision(
        string Capability,
        bool DisableApplyPatch = false,
        bool DisableReasoning = false,
        bool DisablePromptCaching = false,
        IChatClient? FlavorFallback = null)
    {
        internal bool HasOptionFlag => DisableApplyPatch || DisableReasoning || DisablePromptCaching;

        internal string Detail => Capability switch
        {
            "ApplyPatch" =>
                "The endpoint rejected the native apply_patch tool; this turn continues with the standard edit tools.",
            "Reasoning" =>
                "The endpoint rejected the reasoning parameters; this turn continues without them.",
            "PromptCaching" =>
                "The endpoint rejected prompt-cache breakpoints; this turn continues without caching.",
            _ => $"The endpoint rejected the {Capability} wire; this turn continues on the fallback path."
        };
    }
}
