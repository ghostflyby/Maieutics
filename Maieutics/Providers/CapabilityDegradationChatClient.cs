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
        options = ApplyCachedSchemaPolicy(options);
        var materialized = messages as IReadOnlyList<ChatMessage> ?? messages.ToArray();
        try
        {
            return await inner.GetResponseAsync(materialized, options, cancellationToken).ConfigureAwait(false);
        }
        catch (AgentProviderException exception) when (TryDecide(exception, options, out var decision))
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
        var yielded = false;
        DegradationDecision decision;
        options = ApplyCachedSchemaPolicy(options);
        var materialized = messages as IReadOnlyList<ChatMessage> ?? messages.ToArray();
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
                catch (AgentProviderException exception) when (!yielded && TryDecide(exception, options, out decision))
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

    public void Dispose()
    {
        try { inner.Dispose(); }
        finally
        {
            if (!ReferenceEquals(inner, flavorFallback)) flavorFallback?.Dispose();
        }
    }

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
        if (decision.Capability == "StrictSchema") return WithoutStrictFunctions(options);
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

    private bool TryDecide(AgentProviderException exception, ChatOptions? options, out DegradationDecision decision)
    {
        decision = default;
        var status = exception.StatusCode;
        if (exception.Kind is not (AgentProviderFailureKind.InvalidRequest or AgentProviderFailureKind.NotFound))
            return false;

        if ((status is 400 or 404 or 405 && exception.ProviderCode == "unsupported_route" ||
             status == 405 && exception.ProviderCode is null) && wireFlavor is not null && flavorFallback is not null)
        {
            decision = new DegradationDecision(wireFlavor, FlavorFallback: flavorFallback);
            return true;
        }

        if (status is not (400 or 422) || exception.Kind != AgentProviderFailureKind.InvalidRequest) return false;

        if (exception.ProviderCode == "unsupported_strict_schema" && options?.Tools?.Any(IsStrictFunction) == true)
        {
            decision = new DegradationDecision("StrictSchema");
            return true;
        }

        if (applyPatchEnabled && exception.ProviderCode == "unsupported_apply_patch")
        {
            decision = new DegradationDecision("ApplyPatch", DisableApplyPatch: true);
            return true;
        }

        if (reasoningEnabled && exception.ProviderCode == "unsupported_reasoning")
        {
            decision = new DegradationDecision("Reasoning", DisableReasoning: true);
            return true;
        }

        if (promptCachingEnabled && exception.ProviderCode == "unsupported_prompt_caching")
        {
            decision = new DegradationDecision("PromptCaching", DisablePromptCaching: true);
            return true;
        }

        return false;
    }

    private ChatOptions? ApplyCachedSchemaPolicy(ChatOptions? options)
    {
        if (wireFlavor is null || options?.Tools is not { Count: > 0 } tools ||
            probes?.TryGet(endpoint, model) is not { } entry) return options;
        if (entry.IsNegative("StrictSchema")) return WithoutStrictFunctions(options);
        if (!entry.Capabilities.StrictSchema) return options;
        var clone = options.Clone();
        clone.Tools = tools.Select(static tool => tool is AIFunction function &&
            !function.AdditionalProperties.ContainsKey("strict") ? new SchemaFunction(function, true) : tool).ToList();
        return clone;
    }

    private static bool IsStrictFunction(AITool tool) =>
        tool is AIFunction && tool.AdditionalProperties.TryGetValue("strict", out var value) && value is true;

    private static ChatOptions? WithoutStrictFunctions(ChatOptions? options)
    {
        if (options?.Tools is not { } tools) return options;
        var clone = options.Clone();
        clone.Tools = tools.Select(static tool =>
            tool is AIFunction function ? new SchemaFunction(function, false) : tool).ToList();
        return clone;
    }

    private sealed class SchemaFunction(AIFunction inner, bool strict) : DelegatingAIFunction(inner)
    {
        public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } =
            new Dictionary<string, object?>(inner.AdditionalProperties) { ["strict"] = strict };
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
            "StrictSchema" => "The endpoint rejected strict tool schemas. Retrying with regular function schemas.",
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
